using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Numerics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace STools.Features.Search
{
    public sealed class NtfsCheckpoint
    {
        public string Root;
        public string VolumeId;
        public ulong JournalId;
        public long NextUsn;
    }

    // Lock-free ultra-low-memory NTFS graph backed by zero-heap-commit read-only MemoryMappedFile (.wsm) SoA views.
    // All 5M+ filenames and tree indices live in an OS-mapped read-only file section -> ~0 MB private heap commit!
    public sealed partial class CompactNtfsIndex : IDisposable
    {
        private const uint SnapshotMagic = 0x494e5357;
        private const uint MmapMagic = 0x4D534E57;
        private const uint DeltaMagic = 0x444e5357;
        private const uint EndMagic = 0x454e5357;

        private const ushort FlagDirectory  = 1 << 0;
        private const ushort FlagReparse    = 1 << 1;
        private const ushort FlagRoot       = 1 << 2;
        private const ushort FlagAscii      = 1 << 3;
        private const ushort FlagHasChinese = 1 << 4;
        private const ushort FlagNoiseExt   = 1 << 5;
        private const ushort FlagDotName    = 1 << 6;

        private readonly string _storageDirectory;
        private readonly string _protectedDirectory;
        private readonly SemaphoreSlim _writes = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
        private readonly ConcurrentDictionary<string, bool> _compactions = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _journalRepairRequired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private volatile Dictionary<string, VolumeState> _volumes = new Dictionary<string, VolumeState>(StringComparer.OrdinalIgnoreCase);
        private volatile string _lastWarning;
        private volatile bool _disposed;

        public string LastWarning => _lastWarning;
        public List<string> Roots => _volumes.Keys.OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList();
        public long Count => _volumes.Values.Sum(v => v.Count);

        internal long CountForRoots(IEnumerable<string> roots)
        {
            var volumes = _volumes;
            return roots.Sum(root => volumes.TryGetValue(root, out var volume) ? (long)volume.Count : 0L);
        }

        public CompactNtfsIndex(string indexDirectory)
        {
            _storageDirectory = Path.GetFullPath(indexDirectory).TrimEnd('\\', '/');
            _protectedDirectory = Path.GetFileName(_storageDirectory).Equals("ntfs", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(_storageDirectory)
                : _storageDirectory;
        }

        public List<NtfsCheckpoint> GetCheckpoints() =>
            _volumes.Values.Select(v => new NtfsCheckpoint
            {
                Root = v.Root,
                VolumeId = v.VolumeId,
                JournalId = v.JournalId,
                NextUsn = v.NextUsn
            }).ToList();

        public Task LoadAsync()
        {
            return Task.Run(async delegate
            {
                await _writes.WaitAsync(_lifetime.Token).ConfigureAwait(false);
                try
                {
                    ThrowIfDisposed();
                    Directory.CreateDirectory(_storageDirectory);
                    var loaded = new Dictionary<string, VolumeState>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        foreach (string stem in SnapshotStems())
                        {
                            _lifetime.Token.ThrowIfCancellationRequested();
                            VolumeState basis = null;
                            try
                            {
                                basis = LoadVolume(stem, _lifetime.Token);
                                var current = ReplayJournal(basis);
                                loaded.Add(current.Root, current);
                                _journalRepairRequired.Remove(current.Root);
                                basis = null;
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception error) { _lastWarning = "一个 NTFS 索引需要重新建立：" + error.Message; }
                            finally { basis?.Basis.Release(); }
                        }
                        var previous = _volumes;
                        _volumes = loaded;
                        loaded = null;
                        ReleaseVolumes(previous);
                    }
                    finally { ReleaseVolumes(loaded); }
                }
                finally { _writes.Release(); }
            });
        }

        public Task ApplySnapshotAsync(NtfsVolumeSnapshot snapshot, CancellationToken token)
        {
            if (snapshot == null) throw new ArgumentNullException("snapshot");
            return Task.Run(async delegate
            {
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token))
                {
                    await _writes.WaitAsync(linked.Token).ConfigureAwait(false);
                    try
                    {
                        ThrowIfDisposed();
                        string root = NormalizeRoot(snapshot.Root);
                        if (String.IsNullOrEmpty(snapshot.VolumeId)) throw new ArgumentException("卷标识为空。");

                        int srcCount = snapshot.Entries == null ? 0 : snapshot.Entries.Count;
                        var arena = new Utf8NameArenaBuilder(Math.Min(Math.Max(srcCount * 16, 4096), 64 * 1024 * 1024));
                        var temp = new TempNode[srcCount];
                        int actual = 0;
                        byte[] scratch = new byte[1024];

                        if (snapshot.Entries != null)
                        {
                            for (int i = 0; i < srcCount; i++)
                            {
                                if ((i & 4095) == 0) linked.Token.ThrowIfCancellationRequested();
                                NtfsEntry entry = snapshot.Entries[i];
                                if (entry == null) continue;
                                string name = entry.Name;
                                if (name == null) throw new InvalidDataException("无效的 NTFS 文件名。");
                                int maxBytes = Encoding.UTF8.GetMaxByteCount(name.Length);
                                if (maxBytes > scratch.Length) scratch = new byte[Math.Max(maxBytes, scratch.Length * 2)];
                                int utf8Len = Encoding.UTF8.GetBytes(name, 0, name.Length, scratch, 0);
                                ReadOnlySpan<byte> utf8 = scratch.AsSpan(0, utf8Len);
                                ValidateUtf8Name(utf8);
                                arena.Intern(utf8, out int nameOff, out ushort nameLen, out ushort nameFlags);
                                ushort flags = BuildNodeFlags(entry.Id, entry.Attributes, nameFlags);
                                temp[actual] = new TempNode(entry.Id, entry.ParentId, actual, new NodeScan(nameOff, nameLen, flags));
                                actual++;
                            }
                        }

                        VolumeState state = BuildVolumeFromTemp(
                            root, snapshot.VolumeId, snapshot.JournalId, snapshot.NextUsn,
                            temp, actual, arena.Build(), linked.Token);
                        temp = null;
                        arena = null;

                        state = CommitMappedVolume(state, linked.Token);
                        _lastWarning = snapshot.Warning;
                        PublishSnapshot(state);
                        if (state.Count >= 20000)
                            CompactManagedHeap();
                    }
                    finally { _writes.Release(); }
                }
            });
        }

        /// <summary>直接从命名管道字节流零字符串构造紧凑卷索引，消除接收端数百万 NtfsEntry/string 临时对象。</summary>
        internal Task ApplySnapshotFromPipeAsync(
            string rawRoot,
            string volumeId,
            ulong journalId,
            long nextUsn,
            string warning,
            int count,
            BinaryReader reader,
            CancellationToken token)
        {
            return Task.Run(async delegate
            {
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token))
                {
                    await _writes.WaitAsync(linked.Token).ConfigureAwait(false);
                    try
                    {
                        ThrowIfDisposed();
                        string root = NormalizeRoot(rawRoot);
                        if (String.IsNullOrEmpty(volumeId)) throw new ArgumentException("卷标识为空。");

                        var arena = new Utf8NameArenaBuilder(Math.Min(Math.Max(count * 16, 4096), 64 * 1024 * 1024));
                        var temp = new TempNode[count];
                        byte[] scratch = new byte[1024];

                        for (int i = 0; i < count; i++)
                        {
                            if ((i & 4095) == 0) linked.Token.ThrowIfCancellationRequested();
                            ulong id = reader.ReadUInt64();
                            ulong parentId = reader.ReadUInt64();
                            uint attrs = reader.ReadUInt32();
                            int utf8Len = reader.ReadUInt16();
                            if (utf8Len > scratch.Length) scratch = new byte[Math.Max(utf8Len, scratch.Length * 2)];
                            ReadExact(reader, scratch, utf8Len);
                            ReadOnlySpan<byte> utf8 = scratch.AsSpan(0, utf8Len);
                            ValidateUtf8Name(utf8);
                            arena.Intern(utf8, out int nameOff, out ushort nameLen, out ushort nameFlags);
                            ushort flags = BuildNodeFlags(id, attrs, nameFlags);
                            temp[i] = new TempNode(id, parentId, i, new NodeScan(nameOff, nameLen, flags));
                        }

                        VolumeState state = BuildVolumeFromTemp(
                            root, volumeId, journalId, nextUsn,
                            temp, count, arena.Build(), linked.Token);
                        temp = null;
                        arena = null;

                        state = CommitMappedVolume(state, linked.Token);
                        _lastWarning = warning;
                        PublishSnapshot(state);
                        if (state.Count >= 20000)
                            CompactManagedHeap();
                    }
                    finally { _writes.Release(); }
                }
            });
        }

        public Task ApplyChangesAsync(string root, string volumeId, ulong journalId, long nextUsn, List<NtfsEntryChange> changes, CancellationToken token)
        {
            return Task.Run(async delegate
            {
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token))
                {
                    await _writes.WaitAsync(linked.Token).ConfigureAwait(false);
                    try
                    {
                        ThrowIfDisposed();
                        root = NormalizeRoot(root);
                        VolumeState previous;
                        if (!_volumes.TryGetValue(root, out previous) ||
                            !String.Equals(previous.VolumeId, volumeId, StringComparison.OrdinalIgnoreCase) ||
                            previous.JournalId != journalId)
                            throw new InvalidOperationException("卷或 USN 日志已变化，需要完整 NTFS 快照。");
                        if (nextUsn < previous.NextUsn) throw new InvalidOperationException("USN 检查点倒退，需要重新同步。");
                        if (_journalRepairRequired.Contains(root)) throw new IOException("上次 NTFS 增量写入未完成，需要重新载入或重建快照。");
                        if (nextUsn == previous.NextUsn) return;
                        if (changes == null || changes.Count == 0) return;
                        linked.Token.ThrowIfCancellationRequested();

                        var overlay = new Dictionary<ulong, RawNode>(previous.Overlay);
                        var safeChanges = new List<Change>(changes.Count);
                        int n = 0;
                        foreach (NtfsEntryChange change in changes)
                        {
                            if ((n++ & 1023) == 0) linked.Token.ThrowIfCancellationRequested();
                            if (change == null || change.Entry == null) continue;
                            RawNode node = change.Deleted ? null : new RawNode(change.Entry.Id, change.Entry.ParentId, change.Entry.Attributes, change.Entry.Name);
                            overlay[change.Entry.Id] = node;
                            safeChanges.Add(new Change { Id = change.Entry.Id, Value = node });
                        }
                        if (safeChanges.Count == 0) return;

                        previous.Basis.AddRef();
                        VolumeState state = new VolumeState(
                            root,
                            volumeId,
                            journalId,
                            nextUsn,
                            previous.Basis,
                            overlay);
                        try
                        {
                            linked.Token.ThrowIfCancellationRequested();
                            AppendJournal(state, safeChanges);
                            Publish(state);
                        }
                        catch
                        {
                            state.Basis.Release();
                            throw;
                        }
                        if (overlay.Count >= 80000 || (IndexMaintenance.CanMaintain && overlay.Count >= 30000) ||
                            new FileInfo(JournalPath(root)).Length >= 8 * 1024 * 1024)
                        {
                            ScheduleCompaction(root);
                        }
                    }
                    finally { _writes.Release(); }
                }
            });
        }

        public Task<List<SearchResult>> SearchAsync(string query, string filter, int limit, CancellationToken token, bool includeSystemItems, IEnumerable<string> exclusions) =>
            SearchAsync(query, filter, limit, token, includeSystemItems, exclusions, null);

        public Task<List<SearchResult>> SearchAsync(
            string query,
            string filter,
            int limit,
            CancellationToken token,
            bool includeSystemItems,
            IEnumerable<string> exclusions,
            IEnumerable<string> includedRoots,
            IDictionary<string, UsageStats> usage = null,
            IEnumerable<HiddenResult> hiddenResults = null,
            bool allowFilePinyin = false, bool prefixOnly = false, FileDateFilter dateFilter = default)
        {
            var usageSnapshot = usage ?? new Dictionary<string, UsageStats>();
            var usedNames = new HashSet<string>(
                usageSnapshot.Keys
                    .Where(id => id.StartsWith("1:") || id.StartsWith("2:"))
                    .Select(id => id.Substring(id.LastIndexOf('\\') + 1)),
                StringComparer.OrdinalIgnoreCase);
            var usedByteLengths = usedNames.Count > 0
                ? new HashSet<int>(usedNames.Select(n => Encoding.UTF8.GetByteCount(n)))
                : null;
            var hidden = hiddenResults == null ? new List<HiddenResult>() : hiddenResults.Select(x => x.Clone()).ToList();
            var hiddenIds = new HashSet<string>(hidden.Select(x => x.Id), StringComparer.OrdinalIgnoreCase);
            string input = SearchPolicy.NormalizeQuery(query);
            if (input.IndexOf('/') >= 0 && input.IndexOf("://", StringComparison.Ordinal) < 0)
                input = input.Replace('/', '\\');
            string[] terms = input.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            var fileQuery = new SearchPolicy.FileQuery(input, terms);
            var prefixBytes = prefixOnly ? Encoding.UTF8.GetBytes(input) : null;
            bool canTryPinyin = !prefixOnly && allowFilePinyin && AppNameMatcher.IsPinyinCandidateQuery(input, terms);
            string kind = (filter ?? "all").ToLowerInvariant();
            bool everyday = !includeSystemItems && !SearchPolicy.HasExplicitAbsolutePath(input);
            var excluded = new List<string> { _protectedDirectory };
            if (exclusions != null)
            {
                foreach (string path in exclusions)
                    if (!String.IsNullOrWhiteSpace(path))
                        excluded.Add(Path.GetFullPath(path).TrimEnd('\\', '/'));
            }
            excluded.AddRange(hidden.Where(x => x.IncludeChildren).Select(x => x.Path.TrimEnd('\\')));
            int maximum = Math.Max(1, Math.Min(limit, 200));
            HashSet<string> scope = includedRoots == null
                ? null
                : new HashSet<string>(includedRoots.Select(NormalizeRoot), StringComparer.OrdinalIgnoreCase);

            bool allTermsAscii = IsAsciiString(input);
            byte[] lowerAsciiInput = allTermsAscii ? ToLowerAsciiBytes(input) : null;
            byte[][] lowerAsciiTerms = null;
            if (allTermsAscii && terms.Length > 0)
            {
                lowerAsciiTerms = new byte[terms.Length][];
                for (int t = 0; t < terms.Length; t++)
                    lowerAsciiTerms[t] = ToLowerAsciiBytes(terms[t]);
            }

            bool useFastPathFilter = fileQuery.PathTerms && terms.Length > 0 && terms.Length <= 64;
            string explicitDriveRoot = null;
            ulong slashTermMask = 0UL;
            ulong nonSlashTermMask = 0UL;
            string[] slashDirPrefix = null;
            string[] slashLeafPrefix = null;
            byte[][] slashLeafAscii = null;
            if (useFastPathFilter)
            {
                slashDirPrefix = new string[terms.Length];
                slashLeafPrefix = new string[terms.Length];
                slashLeafAscii = new byte[terms.Length][];
                for (int t = 0; t < terms.Length; t++)
                {
                    string term = terms[t];
                    if (explicitDriveRoot == null && term.Length >= 3 && Char.IsLetter(term[0]) && term[1] == ':' && term[2] == '\\')
                        explicitDriveRoot = Char.ToUpperInvariant(term[0]) + ":\\";
                    int lastSlash = term.LastIndexOf('\\');
                    if (lastSlash >= 0)
                    {
                        slashTermMask |= 1UL << t;
                        slashDirPrefix[t] = term.Substring(0, lastSlash + 1);
                        string leaf = term.Substring(lastSlash + 1);
                        slashLeafPrefix[t] = leaf;
                        if (leaf.Length > 0 && IsAsciiString(leaf))
                            slashLeafAscii[t] = ToLowerAsciiBytes(leaf);
                    }
                    else
                    {
                        nonSlashTermMask |= 1UL << t;
                    }
                }
            }

            // Completely lock-free search over immutable SoA VolumeState snapshots!
            return Task.Run(delegate
            {
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token))
                {
                    ThrowIfDisposed();
                    linked.Token.ThrowIfCancellationRequested();
                    if (kind == "apps" || kind == "app" || kind == "应用")
                        return new List<SearchResult>();

                    VolumeState[] states = _volumes.Values
                        .Where(volume => scope == null || scope.Contains(volume.Root))
                        .ToArray();
                    bool filesOnly = kind == "files" || kind == "file" || kind == "文件";
                    bool foldersOnly = kind == "folders" || kind == "folder" || kind == "文件夹";
                    bool hasUsage = usedNames.Count > 0;
                    if (input.Length == 0)
                        return SearchEmpty(states, maximum, linked.Token, everyday, excluded, filesOnly, foldersOnly, usageSnapshot, usedNames, usedByteLengths, hiddenIds);

                    var best = new List<Ranked>(maximum + 1);
                    int visited = 0;
                    bool noAsciiTerms = terms.All(t => t.Any(c => c > 127));
                    char[] charScratch = new char[256];

                    foreach (var snapshot in states)
                    {
                        if (explicitDriveRoot != null && !snapshot.Root.Equals(explicitDriveRoot, StringComparison.OrdinalIgnoreCase))
                            continue;
                        using var lease = AcquireForQuery(snapshot, linked.Token, out var volume);
                        if (!lease.Valid) continue;

                        var dirCache = new Dictionary<ulong, PathInfo>();
                        var parents = new Dictionary<ulong, ParentQuery>();
                        ReadOnlySpan<NodeScan> scans = lease.Scan;
                        ReadOnlySpan<ulong> ids = lease.Ids;
                        ReadOnlySpan<int> parentIndices = lease.ParentIndices;
                        ReadOnlySpan<byte> arena = lease.NameArena;
                        Dictionary<ulong, RawNode> overlay = volume.Overlay;
                        bool hasOverlay = overlay.Count > 0;

                        bool ordered = prefixOnly && !lease.NameOrder.IsEmpty;
                        int start = ordered ? PrefixBoundary(in lease, prefixBytes, false) : 0;
                        int end = ordered ? PrefixBoundary(in lease, prefixBytes, true) : scans.Length;
                        int previousParentIndex = -1;
                        ParentQuery previousParent = default;
                        // 1. Hot zero-allocation scan over memory-mapped SoA Basis arrays
                        for (int cursor = start; cursor < end; cursor++)
                        {
                            int i = ordered ? lease.NameOrder[cursor] : cursor;
                            if ((visited++ & 511) == 0) linked.Token.ThrowIfCancellationRequested();
                            NodeScan sc = scans[i];
                            ushort fl = sc.Flags;
                            if ((fl & (FlagReparse | FlagRoot | FlagDotName)) != 0) continue;
                            bool directory = (fl & FlagDirectory) != 0;
                            if ((filesOnly && directory) || (foldersOnly && !directory)) continue;
                            if (everyday && !fileQuery.CanRequestNoise && !directory && (fl & FlagNoiseExt) != 0) continue;

                            bool isAsciiName = (fl & FlagAscii) != 0;
                            if (isAsciiName && noAsciiTerms && !fileQuery.PathTerms) continue;
                            ReadOnlySpan<byte> nameBytes = arena.Slice(sc.NameOffset, sc.NameByteLen);

                            ParentQuery preParent = default;
                            bool hasPreParent = false;
                            int parentIdx = -1;
                            ulong parentId = 0;
                            if (useFastPathFilter)
                            {
                                if (hasOverlay && overlay.ContainsKey(ids[i])) continue;
                                parentIdx = parentIndices[i];
                                parentId = lease.GetParentId(i, parentIdx);
                                if (parentIdx >= 0 && parentIdx == previousParentIndex)
                                    preParent = previousParent;
                                else
                                {
                                    preParent = ResolveParentQuery(
                                        volume, in lease, parentId, parentIdx, dirCache, parents,
                                        everyday, fileQuery, excluded, terms, slashTermMask, slashDirPrefix);
                                    if (parentIdx >= 0)
                                    {
                                        previousParentIndex = parentIdx;
                                        previousParent = preParent;
                                    }
                                }
                                if (preParent.Impossible) continue;
                                hasPreParent = true;

                                ulong needLeaf = preParent.BoundaryTerms & ~preParent.Terms;
                                if (needLeaf != 0 && isAsciiName)
                                {
                                    bool leafMismatch = false;
                                    ulong m = needLeaf;
                                    while (m != 0)
                                    {
                                        int t = BitOperations.TrailingZeroCount(m);
                                        m &= m - 1;
                                        byte[] reqAscii = slashLeafAscii[t];
                                        if (reqAscii == null)
                                        {
                                            if (slashLeafPrefix[t].Length > 0) { leafMismatch = true; break; }
                                        }
                                        else if (!StartsWithAsciiIgnoreCase(nameBytes, reqAscii))
                                        {
                                            leafMismatch = true;
                                            break;
                                        }
                                    }
                                    if (leafMismatch) continue;
                                }

                                ulong needPlain = nonSlashTermMask & ~preParent.Terms;
                                if (needPlain != 0 && isAsciiName && allTermsAscii)
                                {
                                    bool plainMismatch = false;
                                    ulong m = needPlain;
                                    while (m != 0)
                                    {
                                        int t = BitOperations.TrailingZeroCount(m);
                                        m &= m - 1;
                                        if (IndexOfAsciiIgnoreCase(nameBytes, lowerAsciiTerms[t]) < 0)
                                        {
                                            plainMismatch = true;
                                            break;
                                        }
                                    }
                                    if (plainMismatch) continue;
                                }
                            }

                            bool allNameTerms = true;
                            int nameRank;
                            bool pinyinMatch = false;
                            string materializedName = null;

                            if (allTermsAscii && isAsciiName)
                            {
                                for (int t = 0; t < lowerAsciiTerms.Length; t++)
                                {
                                    if (IndexOfAsciiIgnoreCase(nameBytes, lowerAsciiTerms[t]) < 0)
                                    {
                                        allNameTerms = false;
                                        break;
                                    }
                                }
                                nameRank = !allNameTerms ? 6
                                    : EqualsAsciiIgnoreCase(nameBytes, lowerAsciiInput) ? 0
                                    : StartsWithAsciiIgnoreCase(nameBytes, lowerAsciiInput) ? 1 : 2;

                                if (nameRank == 1 && !directory && nameBytes.LastIndexOf((byte)'.') == lowerAsciiInput.Length)
                                    nameRank = 0;
                                if (!allNameTerms && !fileQuery.PathTerms &&
                                    (terms.Length == 1 || !AnyAsciiTerm(nameBytes, lowerAsciiTerms))) continue;

                                // Fast byte-level pruning before ever touching Ids[], Overlay, or string allocation!
                                if (best.Count == maximum)
                                {
                                    Ranked worst = best[best.Count - 1];
                                    if (nameRank > worst.Rank) continue;
                                    if (nameRank == worst.Rank && fileQuery.CanPruneByName(worst.Result) &&
                                        (!hasUsage || !usedByteLengths.Contains(sc.NameByteLen)))
                                    {
                                        int lenCmp = ((int)sc.NameByteLen).CompareTo(worst.Result.Name.Length);
                                        if (lenCmp > 0) continue;
                                        if (lenCmp == 0 && (!hasUsage || (worst.Result.UsageCount == 0 && worst.Result.LastOpen == 0)))
                                        {
                                            materializedName = Encoding.UTF8.GetString(nameBytes);
                                            if (StringComparer.OrdinalIgnoreCase.Compare(materializedName, worst.Result.Name) > 0)
                                                continue;
                                        }
                                    }
                                }
                            }
                            else
                            {
                                ReadOnlySpan<char> nameSpan;
                                if (sc.NameByteLen <= charScratch.Length)
                                {
                                    int chLen = Encoding.UTF8.GetChars(nameBytes, charScratch);
                                    nameSpan = charScratch.AsSpan(0, chLen);
                                }
                                else
                                {
                                    materializedName = Encoding.UTF8.GetString(nameBytes);
                                    nameSpan = materializedName.AsSpan();
                                }

                                for (int t = 0; t < terms.Length; t++)
                                {
                                    if (nameSpan.IndexOf(terms[t].AsSpan(), StringComparison.OrdinalIgnoreCase) < 0)
                                    {
                                        allNameTerms = false;
                                        break;
                                    }
                                }
                                nameRank = !allNameTerms ? 6
                                    : nameSpan.Equals(input.AsSpan(), StringComparison.OrdinalIgnoreCase) ? 0
                                    : nameSpan.StartsWith(input.AsSpan(), StringComparison.OrdinalIgnoreCase) ? 1 : 2;

                                if (nameRank == 1 && !directory && SearchPolicy.ExactStem(nameSpan, input)) nameRank = 0;
                                if (!allNameTerms && canTryPinyin && (fl & FlagHasChinese) != 0 &&
                                    AppNameMatcher.TryRankFilePinyin(nameSpan, directory, input, terms, out int pyRank))
                                {
                                    pinyinMatch = true;
                                    nameRank = pyRank;
                                }
                                if (!allNameTerms && !pinyinMatch && !fileQuery.PathTerms &&
                                    (terms.Length == 1 || !AnyTextTerm(nameSpan, terms))) continue;

                                if (hasPreParent && !allNameTerms && !pinyinMatch)
                                {
                                    bool spanMismatch = false;
                                    ulong needLeaf = preParent.BoundaryTerms & ~preParent.Terms;
                                    while (needLeaf != 0)
                                    {
                                        int t = BitOperations.TrailingZeroCount(needLeaf);
                                        needLeaf &= needLeaf - 1;
                                        if (slashLeafPrefix[t].Length > 0 &&
                                            !nameSpan.StartsWith(slashLeafPrefix[t].AsSpan(), StringComparison.OrdinalIgnoreCase))
                                        {
                                            spanMismatch = true;
                                            break;
                                        }
                                    }
                                    if (spanMismatch) continue;

                                    ulong needPlain = nonSlashTermMask & ~preParent.Terms;
                                    while (needPlain != 0)
                                    {
                                        int t = BitOperations.TrailingZeroCount(needPlain);
                                        needPlain &= needPlain - 1;
                                        if (nameSpan.IndexOf(terms[t].AsSpan(), StringComparison.OrdinalIgnoreCase) < 0)
                                        {
                                            spanMismatch = true;
                                            break;
                                        }
                                    }
                                    if (spanMismatch) continue;
                                }

                                if (!pinyinMatch && best.Count == maximum)
                                {
                                    Ranked worst = best[best.Count - 1];
                                    if (nameRank > worst.Rank) continue;
                                    if (nameRank == worst.Rank && fileQuery.CanPruneByName(worst.Result) &&
                                        (!hasUsage || !usedByteLengths.Contains(sc.NameByteLen)))
                                    {
                                        int lenCmp = nameSpan.Length.CompareTo(worst.Result.Name.Length);
                                        if (lenCmp > 0) continue;
                                    }
                                }
                            }

                            if (prefixOnly && nameRank > 1) continue;
                            if (!hasPreParent && hasOverlay && overlay.ContainsKey(ids[i])) continue;

                            if (materializedName == null)
                                materializedName = Encoding.UTF8.GetString(nameBytes);

                            if (!pinyinMatch && best.Count == maximum && fileQuery.CanPruneByName(best[^1].Result) &&
                                (!hasUsage || !usedNames.Contains(materializedName)) &&
                                (hasUsage
                                    ? CompareName(nameRank, materializedName, null, false, best[best.Count - 1])
                                    : CompareNameOnly(nameRank, materializedName, best[best.Count - 1])) > 0)
                            {
                                continue;
                            }

                            if (!hasPreParent)
                            {
                                parentIdx = parentIndices[i];
                                parentId = lease.GetParentId(i, parentIdx);
                            }
                            EvaluateMatchedNode(
                                volume, in lease, dirCache, parents, best, maximum,
                                directory, materializedName, parentId, parentIdx,
                                hasPreParent, preParent, slashTermMask, slashDirPrefix,
                                allNameTerms, pinyinMatch, nameRank,
                                input, terms, everyday, fileQuery, dateFilter, excluded,
                                hasUsage, usedNames, usageSnapshot, hiddenIds);
                        }

                        // 2. Tiny Overlay scan (only recently changed USN entries)
                        if (hasOverlay)
                        {
                            foreach (var kv in overlay)
                            {
                                if ((visited++ & 511) == 0) linked.Token.ThrowIfCancellationRequested();
                                RawNode ov = kv.Value;
                                if (ov == null) continue;
                                bool directory = (ov.Attributes & 0x10) != 0;
                                if ((ov.Attributes & 0x400) != 0 || IsRootId(ov.Id) || ov.Name == ".") continue;
                                if ((filesOnly && directory) || (foldersOnly && !directory)) continue;
                                if (everyday && !fileQuery.CanRequestNoise && !directory && SearchPolicy.IsNoiseExtension(ov.Name)) continue;

                                ReadOnlySpan<char> nameSpan = ov.Name.AsSpan();
                                bool allNameTerms = true;
                                for (int t = 0; t < terms.Length; t++)
                                {
                                    if (nameSpan.IndexOf(terms[t].AsSpan(), StringComparison.OrdinalIgnoreCase) < 0)
                                    {
                                        allNameTerms = false;
                                        break;
                                    }
                                }
                                bool pinyinMatch = false;
                                int nameRank = !allNameTerms ? 6
                                    : nameSpan.Equals(input.AsSpan(), StringComparison.OrdinalIgnoreCase) ? 0
                                    : nameSpan.StartsWith(input.AsSpan(), StringComparison.OrdinalIgnoreCase) ? 1 : 2;

                                if (nameRank == 1 && !directory && SearchPolicy.ExactStem(nameSpan, input)) nameRank = 0;
                                if (!allNameTerms && canTryPinyin && AppNameMatcher.TryRankFilePinyin(nameSpan, directory, input, terms, out int pyRank))
                                {
                                    pinyinMatch = true;
                                    nameRank = pyRank;
                                }
                                if (prefixOnly && nameRank > 1) continue;
                                if (!allNameTerms && !pinyinMatch && !fileQuery.PathTerms &&
                                    (terms.Length == 1 || !AnyTextTerm(nameSpan, terms))) continue;
                                if (!pinyinMatch && best.Count == maximum)
                                {
                                    if (nameRank > best[best.Count - 1].Rank) continue;
                                    if (fileQuery.CanPruneByName(best[^1].Result) && (!hasUsage || !usedNames.Contains(ov.Name)) &&
                                        (hasUsage
                                            ? CompareName(nameRank, ov.Name, null, false, best[best.Count - 1])
                                            : CompareNameOnly(nameRank, ov.Name, best[best.Count - 1])) > 0)
                                        continue;
                                }

                                EvaluateMatchedNode(
                                    volume, in lease, dirCache, parents, best, maximum,
                                    directory, ov.Name, ov.ParentId, -1,
                                    false, default, slashTermMask, slashDirPrefix,
                                    allNameTerms, pinyinMatch, nameRank,
                                    input, terms, everyday, fileQuery, dateFilter, excluded,
                                    hasUsage, usedNames, usageSnapshot, hiddenIds);
                            }
                        }
                    }

                    linked.Token.ThrowIfCancellationRequested();
                    return best.Select(item => item.Result)
                        .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
                        .Select(group => group.First())
                        .ToList();
                }
            }, token);
        }

        private static bool AnyTextTerm(ReadOnlySpan<char> name, string[] terms)
        {
            foreach (var term in terms)
                if (name.Contains(term.AsSpan(), StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool AnyAsciiTerm(ReadOnlySpan<byte> name, byte[][] terms)
        {
            foreach (var term in terms)
                if (IndexOfAsciiIgnoreCase(name, term) >= 0) return true;
            return false;
        }

        private static ParentQuery ResolveParentQuery(
            VolumeState volume,
            in BasisLease lease,
            ulong parentId,
            int parentIdx,
            Dictionary<ulong, PathInfo> dirCache,
            Dictionary<ulong, ParentQuery> parents,
            bool everyday,
            SearchPolicy.FileQuery fileQuery,
            List<string> excluded,
            string[] terms,
            ulong slashTermMask,
            string[] slashDirPrefix)
        {
            if (parents.TryGetValue(parentId, out ParentQuery parentQuery))
                return parentQuery;

            int cacheLimit = fileQuery.PathTerms ? 65536 : 2048;
            if (dirCache.Count >= cacheLimit) dirCache.Clear();
            if (parents.Count >= cacheLimit) parents.Clear();

            PathInfo path = volume.ResolveDirectoryPath(in lease, parentId, parentIdx, dirCache);
            bool isExcluded = !path.Valid || (everyday && path.Noise && !fileQuery.CanRequestNoise) || IsExcludedPath(path.Path, excluded);
            ulong termsMask = 0UL;
            ulong boundaryMask = 0UL;
            bool impossible = isExcluded;

            if (!isExcluded)
            {
                int count = Math.Min(64, terms.Length);
                string parentWithSlash = null;
                for (int t = 0; t < count; t++)
                {
                    if (path.Path.IndexOf(terms[t], StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        termsMask |= 1UL << t;
                    }
                    else if (slashDirPrefix != null && ((slashTermMask >> t) & 1UL) != 0)
                    {
                        parentWithSlash ??= path.Path.EndsWith("\\", StringComparison.Ordinal) ? path.Path : path.Path + "\\";
                        if (SearchPolicy.EndsAtPathBoundary(parentWithSlash, slashDirPrefix[t]))
                        {
                            boundaryMask |= 1UL << t;
                        }
                        else
                        {
                            impossible = true;
                            break;
                        }
                    }
                }
            }

            parentQuery = new ParentQuery
            {
                Path = path,
                Terms = termsMask,
                BoundaryTerms = boundaryMask,
                Excluded = isExcluded,
                Impossible = impossible
            };
            parents[parentId] = parentQuery;
            return parentQuery;
        }

        private static void EvaluateMatchedNode(
            VolumeState volume,
            in BasisLease lease,
            Dictionary<ulong, PathInfo> dirCache,
            Dictionary<ulong, ParentQuery> parents,
            List<Ranked> best,
            int maximum,
            bool directory,
            string nodeName,
            ulong parentId,
            int parentIdx,
            bool hasResolvedParent,
            ParentQuery resolvedParent,
            ulong slashTermMask,
            string[] slashDirPrefix,
            bool allNameTerms,
            bool pinyinMatch,
            int nameRank,
            string input,
            string[] terms,
            bool everyday,
            SearchPolicy.FileQuery fileQuery,
            FileDateFilter dateFilter,
            List<string> excluded,
            bool hasUsage,
            HashSet<string> usedNames,
            IDictionary<string, UsageStats> usageSnapshot,
            HashSet<string> hiddenIds)
        {
            ParentQuery parentQuery = hasResolvedParent
                ? resolvedParent
                : ResolveParentQuery(
                    volume, in lease, parentId, parentIdx, dirCache, parents,
                    everyday, fileQuery, excluded, terms, slashTermMask, slashDirPrefix);
            if (parentQuery.Excluded || parentQuery.Impossible) return;

            PathInfo parent = parentQuery.Path;
            string fullPath = null;
            if (!allNameTerms && !pinyinMatch)
            {
                var nameSpan = nodeName.AsSpan();
                if (!fileQuery.PathTerms && !AnyTextTerm(nameSpan, terms)) return;
                for (int t = 0; t < terms.Length; t++)
                {
                    string term = terms[t];
                    if (nameSpan.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
                    if (t < 64 ? (parentQuery.Terms & (1UL << t)) != 0 : parent.Path.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
                    if (term.Contains('\\'))
                    {
                        fullPath ??= Join(parent.Path, nodeName);
                        if (fullPath.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    return;
                }
            }

            UsageStats stats = null;
            ResultKind resultKind = directory ? ResultKind.Folder : ResultKind.File;
            string id = null;
            if (hasUsage && usedNames.Contains(nodeName))
            {
                if (fullPath == null) fullPath = Join(parent.Path, nodeName);
                id = SearchResult.CreateId(resultKind, fullPath);
                usageSnapshot.TryGetValue(id, out stats);
            }
            if (best.Count == maximum && fileQuery.CanPruneByName(best[^1].Result) && CompareName(nameRank, nodeName, stats, false, best[best.Count - 1]) > 0)
                return;
            if (fullPath == null) fullPath = Join(parent.Path, nodeName);
            bool noise = parent.Noise || (directory ? SearchPolicy.IsNoiseDirectoryPath(fullPath) : SearchPolicy.IsNoiseExtension(nodeName));
            if (IsExcludedPath(fullPath, excluded) || (everyday && noise && !fileQuery.AllowsNoise(nodeName, fullPath))) return;
            bool demoted = !noise && SearchPolicy.IsDemotedPath(fullPath, resultKind);
            if (!dateFilter.Includes(fullPath, stats?.LastOpen ?? 0)) return;
            if (id == null) id = SearchResult.CreateId(resultKind, fullPath);
            if (hiddenIds.Contains(id)) return;

            var candidate = new Ranked
            {
                Rank = nameRank,
                RecentFirst = false,
                Result = new SearchResult
                {
                    Id = id,
                    Name = nodeName,
                    IsNoise = noise,
                    IsDemoted = demoted,
                    ExactStem = nameRank == 0 && nodeName.Length != input.Length,
                    Path = fullPath,
                    Kind = resultKind,
                    UsageCount = stats == null ? 0 : stats.Count,
                    LastOpen = stats == null ? 0 : stats.LastOpen
                }
            };
            int position = best.BinarySearch(candidate, RankedComparer.Instance);
            if (position < 0) position = ~position;
            if (position < maximum)
            {
                best.Insert(position, candidate);
                if (best.Count > maximum) best.RemoveAt(maximum);
            }
        }

        private BasisLease AcquireForQuery(VolumeState snapshot, CancellationToken token, out VolumeState current)
        {
            current = snapshot;
            while (true)
            {
                var lease = current.Basis.AcquireLease();
                if (lease.Valid) return lease;
                token.ThrowIfCancellationRequested();
                if (!_volumes.TryGetValue(snapshot.Root, out var next) || ReferenceEquals(next, current)) return default;
                current = next;
            }
        }

        private List<SearchResult> SearchEmpty(
            VolumeState[] states,
            int maximum,
            CancellationToken token,
            bool everyday,
            List<string> excluded,
            bool filesOnly,
            bool foldersOnly,
            IDictionary<string, UsageStats> usage,
            HashSet<string> usedNames,
            HashSet<int> usedByteLengths,
            HashSet<string> hiddenIds)
        {
            var best = new List<Ranked>(maximum + 1);
            int visited = 0;
            bool hasUsage = usedNames.Count > 0;

            foreach (var snapshot in states)
            {
                using var lease = AcquireForQuery(snapshot, token, out var volume);
                if (!lease.Valid) continue;

                var dirCache = new Dictionary<ulong, PathInfo>();
                ReadOnlySpan<NodeScan> scans = lease.Scan;
                ReadOnlySpan<ulong> ids = lease.Ids;
                ReadOnlySpan<int> parentIndices = lease.ParentIndices;
                ReadOnlySpan<byte> arena = lease.NameArena;
                Dictionary<ulong, RawNode> overlay = volume.Overlay;
                bool hasOverlay = overlay.Count > 0;

                for (int i = 0; i < scans.Length; i++)
                {
                    if ((visited++ & 511) == 0) token.ThrowIfCancellationRequested();
                    NodeScan sc = scans[i];
                    ushort fl = sc.Flags;
                    if ((fl & (FlagReparse | FlagRoot | FlagDotName)) != 0) continue;
                    bool directory = (fl & FlagDirectory) != 0;
                    if ((filesOnly && directory) || (foldersOnly && !directory)) continue;
                    if (everyday && !directory && (fl & FlagNoiseExt) != 0) continue;

                    bool maybeUsed = hasUsage && usedByteLengths.Contains(sc.NameByteLen);
                    if (!maybeUsed && best.Count == maximum)
                    {
                        Ranked worst = best[best.Count - 1];
                        if (worst.Result.LastOpen > 0 || worst.Result.UsageCount > 0) continue;
                        if ((fl & FlagAscii) != 0 && sc.NameByteLen > worst.Result.Name.Length) continue;
                    }

                    if (hasOverlay && overlay.ContainsKey(ids[i])) continue;

                    string name = Encoding.UTF8.GetString(arena.Slice(sc.NameOffset, sc.NameByteLen));
                    bool used = maybeUsed && usedNames.Contains(name);
                    if (!used && best.Count == maximum &&
                        (hasUsage ? CompareName(2, name, null, true, best[best.Count - 1]) : CompareNameOnly(2, name, best[best.Count - 1])) > 0)
                        continue;

                    int parentIdx = parentIndices[i];
                    ulong parentId = lease.GetParentId(i, parentIdx);
                    if (dirCache.Count >= 2048) dirCache.Clear();
                    var parent = volume.ResolveDirectoryPath(in lease, parentId, parentIdx, dirCache);
                    if (!parent.Valid || (everyday && parent.Noise)) continue;
                    string path = Join(parent.Path, name);
                    ResultKind kind = directory ? ResultKind.Folder : ResultKind.File;
                    string id = SearchResult.CreateId(kind, path);
                    UsageStats stats = null;
                    if (used) usage.TryGetValue(id, out stats);
                    if (IsExcludedPath(path, excluded) || hiddenIds.Contains(id) || (everyday && directory && SearchPolicy.IsNoiseDirectoryPath(path)))
                        continue;
                    InsertEmptyCandidate(best, maximum, id, name, path, kind, stats);
                }

                if (hasOverlay)
                {
                    foreach (var kv in overlay)
                    {
                        if ((visited++ & 511) == 0) token.ThrowIfCancellationRequested();
                        RawNode ov = kv.Value;
                        if (ov == null) continue;
                        bool directory = (ov.Attributes & 0x10) != 0;
                        if ((ov.Attributes & 0x400) != 0 || IsRootId(ov.Id) || ov.Name == "." || (filesOnly && directory) || (foldersOnly && !directory))
                            continue;
                        if (everyday && !directory && SearchPolicy.IsNoiseExtension(ov.Name)) continue;
                        bool used = hasUsage && usedNames.Contains(ov.Name);
                        if (!used && best.Count == maximum &&
                            (hasUsage ? CompareName(2, ov.Name, null, true, best[best.Count - 1]) : CompareNameOnly(2, ov.Name, best[best.Count - 1])) > 0)
                            continue;
                        if (dirCache.Count >= 2048) dirCache.Clear();
                        var parent = volume.ResolveDirectoryPath(in lease, ov.ParentId, -1, dirCache);
                        if (!parent.Valid || (everyday && parent.Noise)) continue;
                        string path = Join(parent.Path, ov.Name);
                        ResultKind kind = directory ? ResultKind.Folder : ResultKind.File;
                        string id = SearchResult.CreateId(kind, path);
                        UsageStats stats = null;
                        if (used) usage.TryGetValue(id, out stats);
                        if (IsExcludedPath(path, excluded) || hiddenIds.Contains(id) || (everyday && directory && SearchPolicy.IsNoiseDirectoryPath(path)))
                            continue;
                        InsertEmptyCandidate(best, maximum, id, ov.Name, path, kind, stats);
                    }
                }
            }
            token.ThrowIfCancellationRequested();
            return best.Select(x => x.Result)
                .GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
        }

        private static void InsertEmptyCandidate(List<Ranked> best, int maximum, string id, string name, string path, ResultKind kind, UsageStats stats)
        {
            var candidate = new Ranked
            {
                Rank = 2,
                RecentFirst = true,
                Result = new SearchResult
                {
                    Id = id,
                    Name = name,
                    Path = path,
                    Kind = kind,
                    UsageCount = stats == null ? 0 : stats.Count,
                    LastOpen = stats == null ? 0 : stats.LastOpen
                }
            };
            int position = best.BinarySearch(candidate, RankedComparer.Instance);
            if (position < 0) position = ~position;
            if (position < maximum)
            {
                best.Insert(position, candidate);
                if (best.Count > maximum) best.RemoveAt(maximum);
            }
        }

        private void Publish(VolumeState state)
        {
            var prevDict = _volumes;
            prevDict.TryGetValue(state.Root, out var previous);
            var next = new Dictionary<string, VolumeState>(prevDict, StringComparer.OrdinalIgnoreCase);
            next[state.Root] = state;
            _volumes = next;
            if (previous != null)
            {
                if (!ReferenceEquals(previous.Basis, state.Basis))
                    previous.Basis.MarkObsolete();
                previous.Basis.Release();
            }
        }

        private static void ReleaseVolumes(Dictionary<string, VolumeState> map)
        {
            if (map == null) return;
            foreach (var v in map.Values)
                v.Basis.Release();
        }

        private void ScheduleCompaction(string root)
        {
            if (!_compactions.TryAdd(root, true)) return;
            Task.Run(async delegate
            {
                bool acquired = false;
                try
                {
                    await _writes.WaitAsync(_lifetime.Token).ConfigureAwait(false);
                    acquired = true;
                    VolumeState state;
                    if (!_volumes.TryGetValue(root, out state) || state.Overlay.Count == 0) return;

                    int estCount = (int)Math.Min(Int32.MaxValue, state.Count + 16);
                    var arena = new Utf8NameArenaBuilder(Math.Min(Math.Max(state.Basis.ArenaLength, 4096), 64 * 1024 * 1024));
                    var temp = new List<TempNode>(estCount);
                    byte[] scratch = new byte[1024];
                    Dictionary<ulong, RawNode> overlay = state.Overlay;

                    using (var lease = state.Basis.AcquireLease())
                    {
                        if (!lease.Valid) return;
                        ReadOnlySpan<NodeScan> oldScans = lease.Scan;
                        ReadOnlySpan<ulong> oldIds = lease.Ids;
                        ReadOnlySpan<int> oldParentIdx = lease.ParentIndices;
                        ReadOnlySpan<byte> oldArena = lease.NameArena;

                        for (int i = 0; i < oldScans.Length; i++)
                        {
                            if ((i & 4095) == 0) _lifetime.Token.ThrowIfCancellationRequested();
                            ulong id = oldIds[i];
                            if (overlay.ContainsKey(id)) continue;
                            NodeScan sc = oldScans[i];
                            ReadOnlySpan<byte> utf8 = oldArena.Slice(sc.NameOffset, sc.NameByteLen);
                            arena.Intern(utf8, out int nameOff, out ushort nameLen, out ushort nameFlags);
                            ulong parentId = lease.GetParentId(i, oldParentIdx[i]);
                            ushort flags = (ushort)((sc.Flags & (FlagDirectory | FlagReparse | FlagRoot)) | nameFlags);
                            temp.Add(new TempNode(id, parentId, temp.Count, new NodeScan(nameOff, nameLen, flags)));
                        }
                    }

                    foreach (var kv in overlay)
                    {
                        RawNode ov = kv.Value;
                        if (ov == null) continue;
                        int maxBytes = Encoding.UTF8.GetMaxByteCount(ov.Name.Length);
                        if (maxBytes > scratch.Length) scratch = new byte[Math.Max(maxBytes, scratch.Length * 2)];
                        int utf8Len = Encoding.UTF8.GetBytes(ov.Name, 0, ov.Name.Length, scratch, 0);
                        ReadOnlySpan<byte> utf8 = scratch.AsSpan(0, utf8Len);
                        arena.Intern(utf8, out int nameOff, out ushort nameLen, out ushort nameFlags);
                        ushort flags = BuildNodeFlags(ov.Id, ov.Attributes, nameFlags);
                        temp.Add(new TempNode(ov.Id, ov.ParentId, temp.Count, new NodeScan(nameOff, nameLen, flags)));
                    }

                    TempNode[] arr = temp.ToArray();
                    temp = null;
                    VolumeState compacted = BuildVolumeFromTemp(
                        state.Root, state.VolumeId, state.JournalId, state.NextUsn,
                        arr, arr.Length, arena.Build(), _lifetime.Token);
                    arr = null;
                    arena = null;

                    compacted = CommitMappedVolume(compacted, _lifetime.Token);
                    PublishSnapshot(compacted);
                    if (compacted.Count >= 20000)
                        CompactManagedHeap();
                }
                catch (OperationCanceledException) { }
                catch (Exception error) { _lastWarning = "NTFS 索引压缩将在后续重试：" + error.Message; }
                finally
                {
                    if (acquired) _writes.Release();
                    bool ignored;
                    _compactions.TryRemove(root, out ignored);
                }
            });
        }

        private static VolumeState BuildVolumeFromTemp(
            string root,
            string volumeId,
            ulong journalId,
            long nextUsn,
            TempNode[] temp,
            int count,
            byte[] arenaBytes,
            CancellationToken token)
        {
            if (count == 0)
            {
                return new VolumeState(
                    root, volumeId, journalId, nextUsn,
                    VolumeBasis.FromManaged(Array.Empty<ulong>(), Array.Empty<int>(), Array.Empty<NodeScan>(), arenaBytes, null),
                    new Dictionary<ulong, RawNode>());
            }

            Array.Sort(temp, 0, count, TempNodeComparer.Instance);

            // Deduplicate consecutive identical Ids (last sequence wins, matching Dictionary<ulong, RawNode>)
            int unique = 0;
            for (int i = 0; i < count; i++)
            {
                if (i + 1 < count && temp[i].Id == temp[i + 1].Id) continue;
                temp[unique++] = temp[i];
            }

            var ids = new ulong[unique];
            var scans = new NodeScan[unique];
            for (int i = 0; i < unique; i++)
            {
                ids[i] = temp[i].Id;
                scans[i] = temp[i].Scan;
            }

            var parentIndices = new int[unique];
            List<OrphanParent> orphans = null;
            for (int i = 0; i < unique; i++)
            {
                if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                ulong id = ids[i];
                ulong pid = temp[i].ParentId;
                if (pid == id)
                {
                    parentIndices[i] = -1;
                }
                else
                {
                    int pi = Array.BinarySearch(ids, pid);
                    if (pi >= 0)
                    {
                        parentIndices[i] = pi;
                    }
                    else
                    {
                        parentIndices[i] = -1;
                        orphans ??= new List<OrphanParent>();
                        orphans.Add(new OrphanParent(i, pid));
                    }
                }
            }

            return new VolumeState(
                root, volumeId, journalId, nextUsn,
                VolumeBasis.FromManaged(ids, parentIndices, scans, arenaBytes, orphans?.ToArray()),
                new Dictionary<ulong, RawNode>());
        }

        private static unsafe void WriteMappedFile(string path, VolumeState state, CancellationToken token)
        {
            using var lease = state.Basis.AcquireLease();
            ReadOnlySpan<ulong> ids = lease.Ids;
            ReadOnlySpan<int> parents = lease.ParentIndices;
            ReadOnlySpan<NodeScan> scans = lease.Scan;
            ReadOnlySpan<byte> arena = lease.NameArena;
            var orphans = state.Basis.OrphanParents;
            int orphanCount = orphans.Length;

            byte[] rootBytes = Encoding.UTF8.GetBytes(state.Root);
            byte[] volBytes = Encoding.UTF8.GetBytes(state.VolumeId);

            long headerEnd = 88L + 4 + rootBytes.Length + 4 + volBytes.Length + (long)orphanCount * 12L;
            long idsOffset = (headerEnd + 7L) & ~7L;
            long parentsOffset = idsOffset + (long)ids.Length * 8L;
            long scansOffset = (parentsOffset + (long)parents.Length * 4L + 7L) & ~7L;
            long arenaOffset = scansOffset + (long)scans.Length * 8L;

            int[] order = BuildNameOrder(state.Basis, token);
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536);
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);

            writer.Write(MmapMagic);
            writer.Write(2);
            writer.Write((arenaOffset + arena.Length + 3L) & ~3L);
            writer.Write(0L);
            writer.Write(state.JournalId);
            writer.Write(state.NextUsn);
            writer.Write(ids.Length);
            writer.Write(arena.Length);
            writer.Write(orphanCount);
            writer.Write(0); // reserved
            writer.Write(idsOffset);
            writer.Write(parentsOffset);
            writer.Write(scansOffset);
            writer.Write(arenaOffset);

            writer.Write(rootBytes.Length);
            writer.Write(rootBytes);
            writer.Write(volBytes.Length);
            writer.Write(volBytes);
            writer.Write(MemoryMarshal.AsBytes(orphans));

            while (stream.Position < idsOffset) writer.Write((byte)0);
            token.ThrowIfCancellationRequested();
            writer.Write(MemoryMarshal.AsBytes(ids));
            token.ThrowIfCancellationRequested();
            writer.Write(MemoryMarshal.AsBytes(parents));
            while (stream.Position < scansOffset) writer.Write((byte)0);
            token.ThrowIfCancellationRequested();
            writer.Write(MemoryMarshal.AsBytes(scans));
            token.ThrowIfCancellationRequested();
            writer.Write(arena);
            while ((stream.Position & 3) != 0) writer.Write((byte)0);
            writer.Write(MemoryMarshal.AsBytes(order.AsSpan()));
            writer.Flush();
            writer.Write(HashPrefix(stream, stream.Length, token));
            writer.Write(EndMagic);
            writer.Flush();
            stream.Flush(true);
        }

        private VolumeState ReadSnapshot(string filename)
        {
            using (var stream = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
            using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
            {
                if (reader.ReadUInt32() != SnapshotMagic || reader.ReadInt32() != 1)
                    throw new InvalidDataException("NTFS 索引格式不支持。");
                string root = NormalizeRoot(ReadText(reader));
                string volume = ReadText(reader);
                ulong journal = reader.ReadUInt64();
                long cursor = reader.ReadInt64();
                long countLong = reader.ReadInt64();
                if (countLong < 0 || countLong > 50000000 || countLong > stream.Length / 24)
                    throw new InvalidDataException("NTFS 索引条目数无效。");

                int count = (int)countLong;
                var arena = new Utf8NameArenaBuilder(Math.Min(Math.Max(count * 16, 4096), 64 * 1024 * 1024));
                var ids = new ulong[count];
                var parentIds = new ulong[count];
                var scans = new NodeScan[count];
                byte[] scratch = new byte[1024];
                bool strictlySorted = true;

                for (int i = 0; i < count; i++)
                {
                    if ((i & 4095) == 0) _lifetime.Token.ThrowIfCancellationRequested();
                    ulong id = reader.ReadUInt64();
                    ulong parentId = reader.ReadUInt64();
                    uint attrs = reader.ReadUInt32();
                    int utf8Len = reader.ReadInt32();
                    if (utf8Len < 0 || utf8Len > 32768) throw new InvalidDataException("NTFS 索引字符串长度无效。");
                    if (utf8Len > scratch.Length) scratch = new byte[Math.Max(utf8Len, scratch.Length * 2)];
                    ReadExact(reader, scratch, utf8Len);
                    ReadOnlySpan<byte> utf8 = scratch.AsSpan(0, utf8Len);
                    ValidateUtf8Name(utf8);
                    arena.Intern(utf8, out int nameOff, out ushort nameLen, out ushort nameFlags);

                    if (i > 0 && id <= ids[i - 1]) strictlySorted = false;
                    ids[i] = id;
                    parentIds[i] = parentId;
                    scans[i] = new NodeScan(nameOff, nameLen, BuildNodeFlags(id, attrs, nameFlags));
                }

                if (reader.ReadUInt32() != EndMagic || stream.Position != stream.Length)
                    throw new InvalidDataException("NTFS 索引不完整。");

                byte[] arenaBytes = arena.Build();
                arena = null;

                if (strictlySorted)
                {
                    // Fast zero-sort path: WriteSnapshot always emits sorted Ids!
                    var parentIndices = new int[count];
                    List<OrphanParent> orphans = null;
                    for (int i = 0; i < count; i++)
                    {
                        if ((i & 8191) == 0) _lifetime.Token.ThrowIfCancellationRequested();
                        ulong id = ids[i];
                        ulong pid = parentIds[i];
                        if (pid == id)
                        {
                            parentIndices[i] = -1;
                        }
                        else
                        {
                            int pi = Array.BinarySearch(ids, pid);
                            if (pi >= 0) parentIndices[i] = pi;
                            else
                            {
                                parentIndices[i] = -1;
                                orphans ??= new List<OrphanParent>();
                                orphans.Add(new OrphanParent(i, pid));
                            }
                        }
                    }
                    return new VolumeState(root, volume, journal, cursor, VolumeBasis.FromManaged(ids, parentIndices, scans, arenaBytes, orphans?.ToArray()), new Dictionary<ulong, RawNode>());
                }

                var temp = new TempNode[count];
                for (int i = 0; i < count; i++)
                    temp[i] = new TempNode(ids[i], parentIds[i], i, scans[i]);
                ids = null;
                parentIds = null;
                scans = null;
                return BuildVolumeFromTemp(root, volume, journal, cursor, temp, count, arenaBytes, _lifetime.Token);
            }
        }

        private void AppendJournal(VolumeState state, List<Change> changes)
        {
            byte[] payload;
            using (var buffer = new MemoryStream())
            using (var writer = new BinaryWriter(buffer, Encoding.UTF8, true))
            {
                WriteText(writer, state.VolumeId);
                writer.Write(state.JournalId);
                writer.Write(state.NextUsn);
                writer.Write(changes.Count);
                foreach (Change change in changes)
                {
                    writer.Write(change.Id);
                    writer.Write(change.Value != null);
                    if (change.Value != null)
                        WriteNode(writer, change.Value.Id, change.Value.ParentId, change.Value.Attributes, change.Value.Name);
                }
                writer.Flush();
                payload = buffer.ToArray();
            }
            if (payload.Length > 256 * 1024 * 1024)
                throw new InvalidDataException("单个 NTFS 更新批次过大。");
            byte[] checksum = SHA256.HashData(payload);
            try
            {
                using (var stream = new FileStream(JournalPath(state.Root), FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, 32768))
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    long originalLength = stream.Length;
                    stream.Position = originalLength;
                    try
                    {
                        writer.Write(DeltaMagic);
                        writer.Write(payload.Length);
                        writer.Write(payload);
                        writer.Write(checksum);
                        writer.Flush();
                        stream.Flush(true);
                    }
                    catch
                    {
                        try { stream.SetLength(originalLength); } catch { }
                        throw;
                    }
                }
            }
            catch
            {
                _journalRepairRequired.Add(state.Root);
                throw;
            }
        }

        private VolumeState ReplayJournal(VolumeState state)
        {
            string filename = JournalPath(state.Root);
            if (!File.Exists(filename)) return state;
            var overlay = new Dictionary<ulong, RawNode>();
            long cursor = state.NextUsn;
            using (var stream = new FileStream(filename, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
            {
                long validLength = 0;
                while (stream.Position < stream.Length)
                {
                    _lifetime.Token.ThrowIfCancellationRequested();
                    try
                    {
                        if (stream.Length - stream.Position < 8 || reader.ReadUInt32() != DeltaMagic) break;
                        int length = reader.ReadInt32();
                        if (length < 0 || length > 256 * 1024 * 1024 || stream.Length - stream.Position < length + 32L) break;
                        byte[] payload = reader.ReadBytes(length);
                        byte[] checksum = reader.ReadBytes(32);
                        byte[] actual = SHA256.HashData(payload);
                        if (!checksum.SequenceEqual(actual)) break;

                        using (var data = new BinaryReader(new MemoryStream(payload), Encoding.UTF8))
                        {
                            string volume = ReadText(data);
                            ulong journal = data.ReadUInt64();
                            long next = data.ReadInt64();
                            int count = data.ReadInt32();
                            if (count < 0 || count > payload.Length / 9) break;
                            var frame = new List<Change>(count);
                            for (int i = 0; i < count; i++)
                            {
                                ulong id = data.ReadUInt64();
                                bool present = data.ReadBoolean();
                                RawNode node = present ? ReadRawNode(data) : null;
                                if (node != null && node.Id != id)
                                    throw new InvalidDataException("增量记录标识不一致。");
                                frame.Add(new Change { Id = id, Value = node });
                            }
                            if (data.BaseStream.Position != data.BaseStream.Length) break;
                            if (volume.Equals(state.VolumeId, StringComparison.OrdinalIgnoreCase) && journal == state.JournalId && next > cursor)
                            {
                                foreach (Change change in frame) overlay[change.Id] = change.Value;
                                cursor = next;
                            }
                        }
                        validLength = stream.Position;
                    }
                    catch (IOException) { break; }
                    catch (ArgumentException) { break; }
                }
                if (validLength != stream.Length)
                {
                    stream.SetLength(validLength);
                    _lastWarning = "已恢复完整的 NTFS 增量记录；中断的尾部记录会从上次检查点重新同步。";
                }
            }
            // Transfer basis ownership from incoming state to returned state with replayed overlay
            return new VolumeState(
                state.Root, state.VolumeId, state.JournalId, cursor,
                state.Basis, overlay);
        }

        private void PublishSnapshot(VolumeState state)
        {
            Publish(state);
            try
            {
                using var stream = new FileStream(JournalPath(state.Root), FileMode.Create, FileAccess.Write, FileShare.Read);
                stream.Flush(true);
                _journalRepairRequired.Remove(state.Root);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _journalRepairRequired.Add(state.Root);
                _lastWarning = "新快照已保存，增量日志等待重新同步。";
            }
        }

        internal static void CompactManagedHeap()
        {
            try
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }
            catch { }
        }

        private string JournalPath(string root) => Path.Combine(_storageDirectory, RootKey(root) + ".wal");

        private static string RootKey(string root) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant()))).Substring(0, 24);

        private static void ReadExact(BinaryReader reader, byte[] buffer, int length)
        {
            int offset = 0;
            while (offset < length)
            {
                int n = reader.Read(buffer, offset, length - offset);
                if (n <= 0) throw new EndOfStreamException();
                offset += n;
            }
        }

        private static void WriteText(BinaryWriter writer, string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text ?? String.Empty);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }

        private static string ReadText(BinaryReader reader)
        {
            int length = reader.ReadInt32();
            if (length < 0 || length > 32768) throw new InvalidDataException("NTFS 索引字符串长度无效。");
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new EndOfStreamException();
            return Encoding.UTF8.GetString(bytes);
        }

        private static void WriteNode(BinaryWriter writer, ulong id, ulong parentId, uint attributes, string name)
        {
            writer.Write(id);
            writer.Write(parentId);
            writer.Write(attributes);
            WriteText(writer, name);
        }

        private static RawNode ReadRawNode(BinaryReader reader) =>
            new RawNode(reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadUInt32(), ReadText(reader));

        private static void ValidateUtf8Name(ReadOnlySpan<byte> utf8)
        {
            if (utf8.Length == 2 && utf8[0] == (byte)'.' && utf8[1] == (byte)'.')
                throw new InvalidDataException("无效的 NTFS 文件名。");
            for (int i = 0; i < utf8.Length; i++)
            {
                byte b = utf8[i];
                if (b == 0 || b == (byte)'\\' || b == (byte)'/')
                    throw new InvalidDataException("无效的 NTFS 文件名。");
            }
        }

        private static ushort BuildNodeFlags(ulong id, uint attributes, ushort nameFlags)
        {
            ushort flags = nameFlags;
            if ((attributes & 0x10) != 0) flags |= FlagDirectory;
            if ((attributes & 0x400) != 0) flags |= FlagReparse;
            if (IsRootId(id)) flags |= FlagRoot;
            return flags;
        }

        private static uint FlagsToAttributes(ushort flags) =>
            ((flags & FlagDirectory) != 0 ? 0x10u : 0x20u) | ((flags & FlagReparse) != 0 ? 0x400u : 0u);

        private static bool IsAsciiString(string s)
        {
            for (int i = 0; i < s.Length; i++)
                if (s[i] >= 0x80) return false;
            return true;
        }

        private static byte[] ToLowerAsciiBytes(string s)
        {
            var buf = new byte[s.Length];
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                buf[i] = (byte)(c >= 'A' && c <= 'Z' ? (c + 32) : c);
            }
            return buf;
        }

        private static byte ToLowerAsciiByte(byte b) =>
            (byte)(b >= (byte)'A' && b <= (byte)'Z' ? (b + 32) : b);

        private static bool EqualsAsciiIgnoreCase(ReadOnlySpan<byte> a, ReadOnlySpan<byte> lowerB) =>
            Ascii.EqualsIgnoreCase(a, lowerB);

        private static bool StartsWithAsciiIgnoreCase(ReadOnlySpan<byte> a, ReadOnlySpan<byte> lowerB)
        {
            if (a.Length < lowerB.Length) return false;
            if (!lowerB.IsEmpty && ToLowerAsciiByte(a[lowerB.Length - 1]) != lowerB[^1]) return false;
            for (int i = 0; i < lowerB.Length; i++)
                if (ToLowerAsciiByte(a[i]) != lowerB[i]) return false;
            return true;
        }

        private static int IndexOfAsciiIgnoreCase(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> lowerNeedle)
        {
            int nLen = lowerNeedle.Length;
            if (nLen == 0) return 0;
            int hLen = haystack.Length;
            if (nLen > hLen) return -1;

            byte firstLo = lowerNeedle[0];
            byte firstHi = (byte)(firstLo >= (byte)'a' && firstLo <= (byte)'z' ? firstLo - 32 : firstLo);
            int limit = hLen - nLen;

            int pos = 0;
            while (pos <= limit)
            {
                int found = firstLo == firstHi
                    ? haystack.Slice(pos, limit - pos + 1).IndexOf(firstLo)
                    : haystack.Slice(pos, limit - pos + 1).IndexOfAny(firstLo, firstHi);
                if (found < 0) return -1;
                pos += found;
                if (ToLowerAsciiByte(haystack[pos + nLen - 1]) == lowerNeedle[^1] &&
                    Ascii.EqualsIgnoreCase(haystack.Slice(pos, nLen), lowerNeedle))
                    return pos;
                pos++;
            }
            return -1;
        }

        private static bool IsNoiseExtensionUtf8(ReadOnlySpan<byte> utf8)
        {
            int len = utf8.Length;
            if (len < 4) return false;
            if (len >= 6 && utf8[len - 6] == (byte)'.' &&
                ToLowerAsciiByte(utf8[len - 5]) == (byte)'c' &&
                ToLowerAsciiByte(utf8[len - 4]) == (byte)'a' &&
                ToLowerAsciiByte(utf8[len - 3]) == (byte)'c' &&
                ToLowerAsciiByte(utf8[len - 2]) == (byte)'h' &&
                ToLowerAsciiByte(utf8[len - 1]) == (byte)'e')
                return true;

            if (utf8[len - 4] != (byte)'.') return false;
            byte a = ToLowerAsciiByte(utf8[len - 3]);
            byte b = ToLowerAsciiByte(utf8[len - 2]);
            byte c = ToLowerAsciiByte(utf8[len - 1]);
            return (a == (byte)'d' && b == (byte)'l' && c == (byte)'l') ||
                   (a == (byte)'s' && b == (byte)'y' && c == (byte)'s') ||
                   (a == (byte)'m' && b == (byte)'u' && c == (byte)'i') ||
                   (a == (byte)'p' && b == (byte)'d' && c == (byte)'b') ||
                   (a == (byte)'t' && b == (byte)'m' && c == (byte)'p') ||
                   (a == (byte)'l' && b == (byte)'o' && c == (byte)'g');
        }

        private static bool IsRootId(ulong id) => (id & 0x0000ffffffffffffUL) == 5;

        private static string NormalizeRoot(string root)
        {
            string value = Path.GetFullPath(root);
            if (!String.Equals(value.TrimEnd('\\', '/'), Path.GetPathRoot(value).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("NTFS 索引范围必须是磁盘根目录。");
            return value.TrimEnd('\\', '/') + "\\";
        }

        private static string Join(string parent, string name) =>
            parent.EndsWith("\\", StringComparison.Ordinal) ? parent + name : parent + "\\" + name;

        private static bool Within(string path, string parent) =>
            path.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(parent.TrimEnd('\\', '/') + "\\", StringComparison.OrdinalIgnoreCase);

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException("CompactNtfsIndex");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _lifetime.Cancel();
            // A reload used to unmap while ApplySnapshot/AppendJournal still held the WAL
            // (FileShare.Read). The replacement index then failed to open and dropped the volume.
            bool acquired = false;
            try { acquired = _writes.Wait(TimeSpan.FromSeconds(8)); }
            catch (ObjectDisposedException) { }
            try
            {
                var prev = Interlocked.Exchange(ref _volumes, new Dictionary<string, VolumeState>(StringComparer.OrdinalIgnoreCase));
                ReleaseVolumes(prev);
            }
            finally
            {
                if (acquired) _writes.Release();
            }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        private readonly struct NodeScan
        {
            internal readonly int NameOffset;
            internal readonly ushort NameByteLen;
            internal readonly ushort Flags;

            internal NodeScan(int nameOffset, ushort nameByteLen, ushort flags)
            {
                NameOffset = nameOffset;
                NameByteLen = nameByteLen;
                Flags = flags;
            }
        }

        private readonly struct TempNode
        {
            internal readonly ulong Id;
            internal readonly ulong ParentId;
            internal readonly int Seq;
            internal readonly NodeScan Scan;

            internal TempNode(ulong id, ulong parentId, int seq, NodeScan scan)
            {
                Id = id;
                ParentId = parentId;
                Seq = seq;
                Scan = scan;
            }
        }

        private sealed class TempNodeComparer : IComparer<TempNode>
        {
            internal static readonly TempNodeComparer Instance = new TempNodeComparer();
            public int Compare(TempNode a, TempNode b)
            {
                int c = a.Id.CompareTo(b.Id);
                return c != 0 ? c : a.Seq.CompareTo(b.Seq);
            }
        }

        /// <summary>零 string 对象分配的 UTF-8 文件名去重池构建器（构建结束后哈希表整体丢弃，仅保留紧凑 byte[]）。</summary>
        private sealed class Utf8NameArenaBuilder
        {
            private byte[] _data;
            private int _dataLen;
            private int[] _buckets;
            private int[] _offsets;
            private ushort[] _lengths;
            private ushort[] _flags;
            private int[] _next;
            private int _count;

            internal Utf8NameArenaBuilder(int initialBytes)
            {
                _data = new byte[Math.Max(4096, initialBytes)];
                int initialSlots = 4096;
                _buckets = new int[initialSlots];
                Array.Fill(_buckets, -1);
                _offsets = new int[initialSlots];
                _lengths = new ushort[initialSlots];
                _flags = new ushort[initialSlots];
                _next = new int[initialSlots];
            }

            internal void Intern(ReadOnlySpan<byte> utf8, out int offset, out ushort length, out ushort nameFlags)
            {
                uint hash = HashUtf8(utf8);
                int bucket = (int)(hash & (uint)(_buckets.Length - 1));
                for (int idx = _buckets[bucket]; idx >= 0; idx = _next[idx])
                {
                    if (_lengths[idx] == utf8.Length &&
                        _data.AsSpan(_offsets[idx], utf8.Length).SequenceEqual(utf8))
                    {
                        offset = _offsets[idx];
                        length = _lengths[idx];
                        nameFlags = _flags[idx];
                        return;
                    }
                }

                if (_count >= _offsets.Length)
                    GrowTable();
                if ((long)_dataLen + utf8.Length > Int32.MaxValue)
                    throw new InvalidDataException("单卷去重文件名池超过 2 GB 上限。");
                if (_dataLen + utf8.Length > _data.Length)
                {
                    long nextCap = Math.Min((long)Int32.MaxValue, Math.Max((long)_data.Length * 2, (long)_dataLen + utf8.Length));
                    Array.Resize(ref _data, (int)nextCap);
                }

                offset = _dataLen;
                length = (ushort)utf8.Length;
                utf8.CopyTo(_data.AsSpan(offset));
                _dataLen += utf8.Length;
                nameFlags = AnalyzeNameFlags(utf8);

                int slot = _count++;
                bucket = (int)(hash & (uint)(_buckets.Length - 1));
                _offsets[slot] = offset;
                _lengths[slot] = length;
                _flags[slot] = nameFlags;
                _next[slot] = _buckets[bucket];
                _buckets[bucket] = slot;
            }

            internal byte[] Build()
            {
                if (_dataLen == 0) return Array.Empty<byte>();
                if (_dataLen != _data.Length)
                    Array.Resize(ref _data, _dataLen);
                byte[] result = _data;
                _data = null;
                _buckets = null;
                _offsets = null;
                _lengths = null;
                _flags = null;
                _next = null;
                return result;
            }

            private void GrowTable()
            {
                int newCap = _offsets.Length * 2;
                Array.Resize(ref _offsets, newCap);
                Array.Resize(ref _lengths, newCap);
                Array.Resize(ref _flags, newCap);
                Array.Resize(ref _next, newCap);

                int newBucketsLen = _buckets.Length * 2;
                var newBuckets = new int[newBucketsLen];
                Array.Fill(newBuckets, -1);
                uint mask = (uint)(newBucketsLen - 1);
                for (int i = 0; i < _count; i++)
                {
                    uint h = HashUtf8(_data.AsSpan(_offsets[i], _lengths[i]));
                    int b = (int)(h & mask);
                    _next[i] = newBuckets[b];
                    newBuckets[b] = i;
                }
                _buckets = newBuckets;
            }

            private static uint HashUtf8(ReadOnlySpan<byte> utf8)
            {
                uint h = 2166136261u;
                for (int i = 0; i < utf8.Length; i++)
                    h = (h ^ utf8[i]) * 16777619u;
                return h;
            }

            private static ushort AnalyzeNameFlags(ReadOnlySpan<byte> utf8)
            {
                ushort flags = 0;
                bool ascii = true;
                for (int i = 0; i < utf8.Length; i++)
                {
                    if (utf8[i] >= 0x80) { ascii = false; break; }
                }
                if (ascii)
                {
                    flags |= FlagAscii;
                }
                else
                {
                    Span<char> chars = utf8.Length <= 256 ? stackalloc char[256] : new char[utf8.Length];
                    int chLen = Encoding.UTF8.GetChars(utf8, chars);
                    if (AppNameMatcher.ContainsChinese(chars.Slice(0, chLen)))
                        flags |= FlagHasChinese;
                }
                if (utf8.Length == 1 && utf8[0] == (byte)'.')
                    flags |= FlagDotName;
                else if (IsNoiseExtensionUtf8(utf8))
                    flags |= FlagNoiseExt;
                return flags;
            }
        }

        private sealed class RawNode
        {
            internal readonly ulong Id, ParentId;
            internal readonly uint Attributes;
            internal readonly string Name;

            internal RawNode(ulong id, ulong parentId, uint attributes, string name)
            {
                if (name == null || name.IndexOfAny(new[] { '\\', '/', '\0' }) >= 0 || name == "..")
                    throw new InvalidDataException("无效的 NTFS 文件名。");
                Id = id;
                ParentId = parentId;
                Attributes = attributes;
                Name = name;
            }
        }

        private sealed class Change { internal ulong Id; internal RawNode Value; }

        private sealed class PathInfo
        {
            internal string Path;
            internal bool Noise;
            internal bool Valid;
            internal static readonly PathInfo Invalid = new PathInfo();
        }

        // The v1/v2 mapped format stores an unaligned Int32 followed by a UInt64.
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private readonly struct OrphanParent(int index, ulong parentId)
        {
            internal readonly int Index = index;
            internal readonly ulong ParentId = parentId;
        }

        private readonly unsafe struct BasisLease : IDisposable
        {
            private readonly VolumeBasis _basis;
            internal readonly bool Valid;

            internal BasisLease(VolumeBasis basis, bool valid)
            {
                _basis = basis;
                Valid = valid;
            }

            internal ReadOnlySpan<ulong> Ids => _basis.IdsSpan;
            internal ReadOnlySpan<int> ParentIndices => _basis.ParentsSpan;
            internal ReadOnlySpan<NodeScan> Scan => _basis.ScanSpan;
            internal ReadOnlySpan<byte> NameArena => _basis.ArenaSpan;
            internal ReadOnlySpan<int> NameOrder => _basis.NameOrderSpan;

            internal int FindInBasis(ulong id) => MemoryExtensions.BinarySearch(Ids, id);

            internal ulong GetParentId(int index, int parentIdx)
            {
                var ids = Ids;
                return parentIdx >= 0
                    ? ids[parentIdx]
                    : _basis.OrphanParentOrSelf(index, ids[index]);
            }

            public void Dispose()
            {
                if (Valid) _basis.Release();
            }
        }

        /// <summary>Ref-counted SoA basis backed by either a read-only OS MemoryMappedFile (.wsm) or managed arrays.</summary>
        private sealed unsafe class VolumeBasis
        {
            private int _refs = 1;
            private readonly ulong[] _mIds;
            private readonly int[] _mParents;
            private readonly NodeScan[] _mScan;
            private readonly byte[] _mArena;

            private FileStream _stream;
            private MemoryMappedFile _mmf;
            private MemoryMappedViewAccessor _view;
            private byte* _basePtr;
            private readonly string _mappedPath;
            private volatile bool _deleteOnRelease;
            private readonly long _idsOff, _parentsOff, _scansOff, _arenaOff;
            private long _orderOff;
            internal bool HasNameOrder => _orderOff > 0;
            internal ReadOnlySpan<int> NameOrderSpan => _orderOff > 0 ? new ReadOnlySpan<int>(_basePtr + _orderOff, NodeCount) : default;
            internal ReadOnlySpan<byte> NameAt(int index)
            {
                var scan = ScanSpan[index];
                return ArenaSpan.Slice(scan.NameOffset, scan.NameByteLen);
            }
            internal readonly int NodeCount;
            internal readonly int ArenaLength;
            private readonly OrphanParent[] _managedOrphans;
            private long _orphansOff;
            private int _orphanCount;
            internal ReadOnlySpan<OrphanParent> OrphanParents => _managedOrphans != null
                ? _managedOrphans : new ReadOnlySpan<OrphanParent>(_basePtr + _orphansOff, _orphanCount);

            internal ulong OrphanParentOrSelf(int index, ulong self)
            {
                var orphans = OrphanParents;
                int lo = 0, hi = orphans.Length - 1;
                while (lo <= hi)
                {
                    int mid = lo + ((hi - lo) >> 1);
                    ref readonly var record = ref orphans[mid];
                    if (record.Index == index) return record.ParentId;
                    if (record.Index < index) lo = mid + 1;
                    else hi = mid - 1;
                }
                return self;
            }
            internal bool IsMapped => _mmf != null;
            internal void MarkObsolete() => _deleteOnRelease = true;

            private VolumeBasis(ulong[] ids, int[] parents, NodeScan[] scan, byte[] arena, OrphanParent[] orphans)
            {
                _mIds = ids ?? Array.Empty<ulong>();
                _mParents = parents ?? Array.Empty<int>();
                _mScan = scan ?? Array.Empty<NodeScan>();
                _mArena = arena ?? Array.Empty<byte>();
                NodeCount = _mIds.Length;
                ArenaLength = _mArena.Length;
                _managedOrphans = orphans;
            }

            private VolumeBasis(
                string mappedPath,
                FileStream stream,
                MemoryMappedFile mmf,
                MemoryMappedViewAccessor view,
                byte* basePtr,
                int nodeCount,
                int arenaLen,
                long idsOff,
                long parentsOff,
                long scansOff,
                long arenaOff,
                OrphanParent[] orphans)
            {
                _mappedPath = mappedPath;
                _stream = stream;
                _mmf = mmf;
                _view = view;
                _basePtr = basePtr;
                NodeCount = nodeCount;
                ArenaLength = arenaLen;
                _idsOff = idsOff;
                _parentsOff = parentsOff;
                _scansOff = scansOff;
                _arenaOff = arenaOff;
                _managedOrphans = orphans;
            }

            internal static VolumeBasis FromManaged(ulong[] ids, int[] parents, NodeScan[] scan, byte[] arena, OrphanParent[] orphans) =>
                new VolumeBasis(ids, parents, scan, arena, orphans);

            internal static VolumeBasis OpenMapped(
                string path,
                out string root,
                out string volumeId,
                out ulong journalId,
                out long nextUsn,
                out long sourceWsiLen,
                out long sourceWsiTicks, CancellationToken token)
            {
                FileStream stream = null;
                MemoryMappedFile mmf = null;
                MemoryMappedViewAccessor view = null;
                byte* ptr = null;
                bool ptrAcquired = false;
                try
                {
                    stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    long fileLen = stream.Length;
                    if (fileLen < 92) throw new InvalidDataException("Mapped NTFS cache truncated.");

                    using (var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true))
                    {
                        uint magic = reader.ReadUInt32();
                        int version = reader.ReadInt32();
                        if (magic != MmapMagic || version is not (1 or 2))
                            throw new InvalidDataException("Unsupported mapped NTFS cache header.");
                        sourceWsiLen = reader.ReadInt64();
                        sourceWsiTicks = reader.ReadInt64();
                        journalId = reader.ReadUInt64();
                        nextUsn = reader.ReadInt64();
                        int nodeCount = reader.ReadInt32();
                        int arenaLen = reader.ReadInt32();
                        int orphanCount = reader.ReadInt32();
                        _ = reader.ReadInt32(); // reserved
                        long idsOff = reader.ReadInt64();
                        long parentsOff = reader.ReadInt64();
                        long scansOff = reader.ReadInt64();
                        long arenaOff = reader.ReadInt64();

                        long orderOff = version == 2 ? sourceWsiLen : 0;
                        long payloadEnd = version == 2 ? checked(orderOff + (long)nodeCount * 4) : checked(arenaOff + arenaLen);
                        if (nodeCount < 0 || arenaLen < 0 || orphanCount < 0 || orphanCount > nodeCount ||
                            idsOff < 96L + 12L * orphanCount || (idsOff & 7) != 0 ||
                            parentsOff != checked(idsOff + (long)nodeCount * 8) ||
                            scansOff != ((checked(parentsOff + (long)nodeCount * 4) + 7) & ~7L) ||
                            arenaOff != checked(scansOff + (long)nodeCount * 8) ||
                            (version == 2 && orderOff != ((checked(arenaOff + arenaLen) + 3) & ~3L)) ||
                            checked(payloadEnd + (version == 2 ? 36 : 4)) != fileLen)
                            throw new InvalidDataException("Mapped NTFS cache layout invalid.");

                        root = NormalizeRoot(ReadText(reader));
                        volumeId = ReadText(reader);
                        long orphansOffset = stream.Position;
                        if (orphansOffset + 12L * orphanCount > idsOff) throw new InvalidDataException("Invalid NTFS header length.");
                        stream.Position = payloadEnd;
                        if (version == 2 && !HashPrefix(stream, payloadEnd, token).AsSpan().SequenceEqual(reader.ReadBytes(32)))
                            throw new InvalidDataException("NTFS 快照校验失败。");
                        if (reader.ReadUInt32() != EndMagic)
                            throw new InvalidDataException("Mapped NTFS cache footer missing.");

                        mmf = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
                        stream = null; // owned by mmf now
                        view = mmf.CreateViewAccessor(0, fileLen, MemoryMappedFileAccess.Read);
                        view.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
                        ptrAcquired = true;

                        // Current writers emit these 12-byte records in ascending node order.
                        // Retain a sorted copy only for older files that stored them out of order.
                        var orphans = new ReadOnlySpan<OrphanParent>(ptr + orphansOffset, orphanCount);
                        bool sorted = true;
                        int last = -1;
                        foreach (ref readonly var orphan in orphans)
                        {
                            if ((uint)orphan.Index >= (uint)nodeCount) throw new InvalidDataException("Invalid orphan index.");
                            if (orphan.Index <= last) sorted = false;
                            last = orphan.Index;
                        }
                        OrphanParent[] reordered = null;
                        if (!sorted)
                        {
                            reordered = orphans.ToArray();
                            Array.Sort(reordered, static (x, y) => x.Index.CompareTo(y.Index));
                            for (int i = 1; i < reordered.Length; i++)
                                if (reordered[i].Index == reordered[i - 1].Index) throw new InvalidDataException("Duplicate orphan index.");
                        }
                        return new VolumeBasis(path, null, mmf, view, ptr, nodeCount, arenaLen, idsOff,
                            parentsOff, scansOff, arenaOff, reordered) { _orderOff = orderOff, _orphansOff = orphansOffset, _orphanCount = orphanCount };
                    }
                }
                catch
                {
                    if (ptrAcquired && view != null) try { view.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { }
                    try { view?.Dispose(); } catch { }
                    try { mmf?.Dispose(); } catch { }
                    try { stream?.Dispose(); } catch { }
                    throw;
                }
            }

            internal ReadOnlySpan<ulong> IdsSpan =>
                _basePtr != null ? new ReadOnlySpan<ulong>(_basePtr + _idsOff, NodeCount) : _mIds;

            internal ReadOnlySpan<int> ParentsSpan =>
                _basePtr != null ? new ReadOnlySpan<int>(_basePtr + _parentsOff, NodeCount) : _mParents;

            internal ReadOnlySpan<NodeScan> ScanSpan =>
                _basePtr != null ? new ReadOnlySpan<NodeScan>(_basePtr + _scansOff, NodeCount) : _mScan;

            internal ReadOnlySpan<byte> ArenaSpan =>
                _basePtr != null ? new ReadOnlySpan<byte>(_basePtr + _arenaOff, ArenaLength) : _mArena;

            internal void AddRef()
            {
                while (true)
                {
                    int cur = Volatile.Read(ref _refs);
                    if (cur <= 0) throw new ObjectDisposedException("VolumeBasis");
                    if (Interlocked.CompareExchange(ref _refs, cur + 1, cur) == cur) return;
                }
            }

            internal BasisLease AcquireLease()
            {
                while (true)
                {
                    int cur = Volatile.Read(ref _refs);
                    if (cur <= 0) return new BasisLease(this, false);
                    if (Interlocked.CompareExchange(ref _refs, cur + 1, cur) == cur)
                        return new BasisLease(this, true);
                }
            }

            internal void Release()
            {
                if (Interlocked.Decrement(ref _refs) != 0) return;
                if (_basePtr != null && _view != null)
                {
                    try { _view.SafeMemoryMappedViewHandle.ReleasePointer(); } catch { }
                    _basePtr = null;
                }
                try { _view?.Dispose(); } catch { }
                try { _mmf?.Dispose(); } catch { }
                try { _stream?.Dispose(); } catch { }
                _view = null;
                _mmf = null;
                _stream = null;
                if (_deleteOnRelease && !string.IsNullOrEmpty(_mappedPath))
                {
                    try { File.Delete(_mappedPath); } catch { }
                }
            }
        }

        private sealed class VolumeState
        {
            internal readonly string Root, VolumeId;
            internal readonly ulong JournalId;
            internal readonly long NextUsn, Count;
            internal readonly VolumeBasis Basis;
            internal readonly Dictionary<ulong, RawNode> Overlay;

            internal VolumeState(
                string root,
                string volume,
                ulong journal,
                long cursor,
                VolumeBasis basis,
                Dictionary<ulong, RawNode> overlay)
            {
                Root = root;
                VolumeId = volume;
                JournalId = journal;
                NextUsn = cursor;
                Basis = basis;
                Overlay = overlay ?? new Dictionary<ulong, RawNode>();

                long count = basis.NodeCount;
                if (Overlay.Count > 0)
                {
                    using var lease = basis.AcquireLease();
                    if (lease.Valid)
                    {
                        foreach (var entry in Overlay)
                        {
                            bool existed = lease.FindInBasis(entry.Key) >= 0;
                            if (entry.Value == null && existed) count--;
                            else if (entry.Value != null && !existed) count++;
                        }
                    }
                }
                Count = count;
            }

            internal PathInfo ResolveDirectoryPath(in BasisLease lease, ulong id, int hintIndex, Dictionary<ulong, PathInfo> queryCache)
            {
                if (IsRootId(id))
                    return new PathInfo { Path = Root, Valid = true, Noise = SearchPolicy.IsNoiseDirectoryPath(Root) };
                if (queryCache.TryGetValue(id, out PathInfo cached))
                    return cached;

                var chain = new List<(ulong Id, string Name)>(8);
                ulong current = id;
                int currentIdx = hintIndex;
                PathInfo ancestor = null;
                bool hasOverlay = Overlay.Count > 0;
                ReadOnlySpan<ulong> ids = lease.Ids;
                ReadOnlySpan<NodeScan> scans = lease.Scan;
                ReadOnlySpan<int> parentIndices = lease.ParentIndices;
                ReadOnlySpan<byte> arena = lease.NameArena;

                for (int depth = 0; depth < 256; depth++)
                {
                    if (IsRootId(current))
                    {
                        ancestor = new PathInfo { Path = Root, Valid = true, Noise = SearchPolicy.IsNoiseDirectoryPath(Root) };
                        break;
                    }
                    if (queryCache.TryGetValue(current, out ancestor))
                        break;

                    ulong nextParent;
                    int nextIdx = -1;
                    bool isDir;
                    bool isReparse;
                    string name;

                    if (hasOverlay && Overlay.TryGetValue(current, out RawNode ov))
                    {
                        if (ov == null) { ancestor = PathInfo.Invalid; break; }
                        isDir = (ov.Attributes & 0x10) != 0;
                        isReparse = (ov.Attributes & 0x400) != 0;
                        name = ov.Name;
                        nextParent = ov.ParentId;
                    }
                    else
                    {
                        int idx = currentIdx >= 0 && currentIdx < ids.Length && ids[currentIdx] == current
                            ? currentIdx
                            : lease.FindInBasis(current);
                        if (idx < 0) { ancestor = PathInfo.Invalid; break; }
                        NodeScan sc = scans[idx];
                        isDir = (sc.Flags & FlagDirectory) != 0;
                        isReparse = (sc.Flags & FlagReparse) != 0;
                        name = Encoding.UTF8.GetString(arena.Slice(sc.NameOffset, sc.NameByteLen));
                        nextIdx = parentIndices[idx];
                        nextParent = lease.GetParentId(idx, nextIdx);
                    }

                    if (!isDir || isReparse || current == nextParent)
                    {
                        ancestor = PathInfo.Invalid;
                        break;
                    }

                    chain.Add((current, name));
                    current = nextParent;
                    currentIdx = nextIdx;
                }

                if (ancestor == null || !ancestor.Valid)
                {
                    queryCache[id] = PathInfo.Invalid;
                    return PathInfo.Invalid;
                }

                for (int i = chain.Count - 1; i >= 0; i--)
                {
                    var seg = chain[i];
                    string path = Join(ancestor.Path, seg.Name);
                    ancestor = path.Length > 32767
                        ? PathInfo.Invalid
                        : new PathInfo { Path = path, Valid = true, Noise = ancestor.Noise || SearchPolicy.IsNoiseDirectoryPath(path) };
                    queryCache[seg.Id] = ancestor;
                    if (!ancestor.Valid) break;
                }
                queryCache[id] = ancestor;
                return ancestor;
            }
        }

        private struct ParentQuery { internal PathInfo Path; internal ulong Terms; internal ulong BoundaryTerms; internal bool Excluded; internal bool Impossible; }

        private static bool IsExcludedPath(string path, List<string> excluded)
        {
            foreach (string root in excluded)
                if (Within(path, root)) return true;
            return false;
        }

        private sealed class Ranked { internal int Rank; internal bool RecentFirst; internal SearchResult Result; }

        private static int CompareNameOnly(int rank, string name, Ranked other)
        {
            int compared = rank.CompareTo(other.Rank);
            if (compared != 0) return compared;
            compared = name.Length.CompareTo(other.Result.Name.Length);
            return compared != 0 ? compared : StringComparer.OrdinalIgnoreCase.Compare(name, other.Result.Name);
        }

        private static int CompareName(int rank, string name, UsageStats usage, bool recentFirst, Ranked other)
        {
            int compared = rank.CompareTo(other.Rank);
            if (compared != 0) return compared;
            long count = usage == null ? 0 : usage.Count, lastOpen = usage == null ? 0 : usage.LastOpen;
            compared = recentFirst ? other.Result.LastOpen.CompareTo(lastOpen) : other.Result.UsageCount.CompareTo(count);
            if (compared != 0) return compared;
            compared = recentFirst ? other.Result.UsageCount.CompareTo(count) : other.Result.LastOpen.CompareTo(lastOpen);
            if (compared != 0) return compared;
            compared = name.Length.CompareTo(other.Result.Name.Length);
            return compared != 0 ? compared : StringComparer.OrdinalIgnoreCase.Compare(name, other.Result.Name);
        }

        private sealed class RankedComparer : IComparer<Ranked>
        {
            internal static readonly RankedComparer Instance = new RankedComparer();

            public int Compare(Ranked left, Ranked right)
            {
                int compared = left.Rank.CompareTo(right.Rank);
                if (compared == 0) compared = left.Result.ExactStem.CompareTo(right.Result.ExactStem);
                if (compared == 0) compared = left.Result.IsNoise.CompareTo(right.Result.IsNoise);
                if (compared == 0) compared = left.RecentFirst
                    ? right.Result.LastOpen.CompareTo(left.Result.LastOpen)
                    : right.Result.UsageCount.CompareTo(left.Result.UsageCount);
                if (compared == 0) compared = left.RecentFirst
                    ? right.Result.UsageCount.CompareTo(left.Result.UsageCount)
                    : right.Result.LastOpen.CompareTo(left.Result.LastOpen);
                if (compared == 0) compared = left.Result.IsDemoted.CompareTo(right.Result.IsDemoted);
                if (compared == 0) compared = left.Result.Name.Length.CompareTo(right.Result.Name.Length);
                if (compared == 0) compared = StringComparer.OrdinalIgnoreCase.Compare(left.Result.Name, right.Result.Name);
                if (compared == 0) compared = SearchPolicy.PathDepth(left.Result.Path).CompareTo(SearchPolicy.PathDepth(right.Result.Path));
                if (compared == 0) compared = (left.Result.Path ?? String.Empty).Length.CompareTo((right.Result.Path ?? String.Empty).Length);
                return compared != 0 ? compared : StringComparer.OrdinalIgnoreCase.Compare(left.Result.Path, right.Result.Path);
            }
        }
    }
}
