using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace STools.Features.Search
{
    public enum ResultKind { App, File, Folder, Setting }

    public sealed class SearchResult
    {
        public string Id;
        public string Name;
        public string Path;
        public string TargetStem;
        public ResultKind Kind;
        public long UsageCount, LastOpen;
        public bool IsNoise;
        public bool IsDemoted;
        public bool ExactStem;
        public string TypeLabel =>
            Kind == ResultKind.Setting ? "系统设置" :
            Kind == ResultKind.App ? "应用" :
            Kind == ResultKind.Folder ? "文件夹" : "文件";

        public static string CreateId(ResultKind kind, string path) =>
            ((int)kind).ToString() + ":" + (path ?? String.Empty).ToUpperInvariant();
    }

    public sealed class IndexStatus
    {
        public bool IsIndexing;
        public long ItemCount;
        public int SkippedCount;
        public string Message;
    }

    internal sealed class PersistedAppEntry
    {
        public string Name;
        public string Path;
        public string TargetStem;
    }

    internal sealed class PersistedAppCatalog
    {
        public int SchemaVersion = 2;
        public List<PersistedAppEntry> Apps = new List<PersistedAppEntry>();
    }

    /// <summary>In-memory application catalog and a paged, resumable directory index for ordinary volumes.</summary>
    public sealed class SearchEngine : IDisposable
    {
        private readonly string _directory;
        private readonly string _appsFilePath;
        private readonly DirectoryCatalog _catalog;
        private readonly UsageStore _usageStore;
        private readonly object _writeLock = new object();
        private readonly object _stateLock = new object();
        private readonly SemaphoreSlim _scanGate = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _reconcileGate = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
        private readonly List<FileSystemWatcher> _watchers = new List<FileSystemWatcher>();
        private readonly ConcurrentQueue<string> _changes = new ConcurrentQueue<string>();
        private readonly List<string> _watchExclusions = new List<string>();

        private Timer _watchTimer;
        private volatile bool _initialized;
        private volatile bool _disposed;
        private volatile bool _scanIncomplete;
        private int _watchProcessing;
        private int _watchScheduled;
        private int _watchError;
        public volatile bool SearchVisible;

        private volatile AppEntry[] _apps = Array.Empty<AppEntry>();
        private IndexStatus _status = new IndexStatus { Message = "正在准备本机索引…" };
        public event Action<IndexStatus> StatusChanged;
        public IndexStatus Status { get { lock (_stateLock) return Clone(_status); } }

        internal bool CoverageIncomplete => _scanIncomplete || _watchError != 0;
        public UsageStore Usage => _usageStore;
        public IDictionary<string, UsageStats> UsageSnapshot => _usageStore.StatsSnapshot;

        private readonly struct AppEntry
        {
            public readonly string Id;
            public readonly string Name;
            public readonly string Path;
            public readonly string TargetStem;
            public readonly string AsciiAcronym;
            public readonly string AsciiCompact;
            public readonly PinyinUnit[] Pinyin;
            public readonly bool Auxiliary;

            public AppEntry(string name, string path, string targetStem = null)
            {
                Name = name ?? String.Empty;
                Path = path ?? String.Empty;
                TargetStem = ResolveTargetStem(targetStem, Path);
                AppNameMatcher.ExtractAsciiAppTokens(Name, out AsciiAcronym, out AsciiCompact);
                Id = SearchResult.CreateId(ResultKind.App, Path);
                Pinyin = AppNameMatcher.AnalyzeAppUnits(Name);
                Auxiliary = ApplicationPolicy.IsAuxiliary(Name);
            }

            private static string ResolveTargetStem(string explicitStem, string path)
            {
                if (!String.IsNullOrWhiteSpace(explicitStem))
                    return explicitStem.Trim();
                if (String.IsNullOrWhiteSpace(path))
                    return String.Empty;
                if (path.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
                {
                    string aumid = path.Substring("shell:AppsFolder\\".Length);
                    int bang = aumid.IndexOf('!');
                    int underscore = bang > 0 ? aumid.LastIndexOf('_', bang) : -1;
                    if (underscore > 0)
                    {
                        string pkg = aumid.Substring(0, underscore);
                        int lastDot = pkg.LastIndexOf('.');
                        string shortPkg = lastDot >= 0 && lastDot + 1 < pkg.Length ? pkg.Substring(lastDot + 1) : pkg;
                        if (shortPkg.Length >= 2)
                            return shortPkg;
                    }
                    return String.Empty;
                }
                string ext = System.IO.Path.GetExtension(path);
                if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".com", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".bat", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".msc", StringComparison.OrdinalIgnoreCase))
                {
                    return System.IO.Path.GetFileNameWithoutExtension(path) ?? String.Empty;
                }
                return String.Empty;
            }
        }

        public SearchEngine(string dataDirectory)
        {
            if (String.IsNullOrWhiteSpace(dataDirectory))
                throw new ArgumentException("需要指定索引目录。", "dataDirectory");
            _directory = NormalizePath(dataDirectory);
            _appsFilePath = System.IO.Path.Combine(_directory, "apps.json");
            _catalog = new DirectoryCatalog(_directory);
            _usageStore = new UsageStore(_directory);
        }

        internal bool HasApplications => _apps.Length > 0;
        private readonly object _catalogInit = new();
        private Task _loadCatalog;

        public Task InitializeAsync()
        {
            lock (_catalogInit) return _loadCatalog ??= LoadCatalogAsync();
        }

        private async Task LoadCatalogAsync()
        {
            await InitializeApplicationsAsync().ConfigureAwait(false);
            await Task.Run(() =>
            {
                _catalog.Load();
                _scanIncomplete = _catalog.Incomplete;
                RefreshCount();
            }).ConfigureAwait(false);
        }

        internal Task InitializeApplicationsAsync()
        {
            return Task.Run(delegate
            {
                lock (_writeLock)
                {
                    ThrowIfDisposed();
                    if (_initialized) return;
                    Directory.CreateDirectory(_directory);

                    _usageStore.Load();
                    LoadAppsFromDisk();

                    _initialized = true;
                    long total = TotalCountLocked();
                    Publish(
                        false,
                        total,
                        0,
                        _scanIncomplete
                            ? "上次索引未完成；已有结果可用，正在等待继续扫描。"
                            : total == 0 ? "尚未建立文件索引。" : "本机索引已载入。");
                }
            });
        }

        public Task ReplaceApplicationsAsync(IEnumerable<SearchResult> applications)
        {
            if (applications == null) throw new ArgumentNullException("applications");
            List<SearchResult> list = applications.Where(a => a != null && !String.IsNullOrWhiteSpace(a.Path)).ToList();
            return Task.Run(delegate
            {
                EnsureInitialized();
                lock (_writeLock)
                {
                    ThrowIfDisposed();
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var built = new List<AppEntry>(list.Count);
                    foreach (var app in list)
                    {
                        string id = SearchResult.CreateId(ResultKind.App, app.Path);
                        if (!seen.Add(id)) continue;
                        string name = String.IsNullOrWhiteSpace(app.Name) ? System.IO.Path.GetFileName(app.Path) : app.Name;
                        built.Add(new AppEntry(name, app.Path, app.TargetStem));
                    }
                    _apps = built.ToArray();
                    SaveAppsToDisk(_apps);
                    RefreshCount();
                }
            });
        }

        internal bool Covers(string root) => _catalog.Covers(root);

        public bool NeedsReconciliation(IEnumerable<string> roots, TimeSpan age) =>
            roots != null && roots.Any(root => _watchError != 0 || _catalog.NeedsScan(NormalizePath(root), age));

        public Task PruneOutsideRootsAsync(IEnumerable<string> activeFallbackRoots, CancellationToken token = default) => Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
            await _reconcileGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                await _scanGate.WaitAsync(linked.Token).ConfigureAwait(false);
                try
                {
                    _catalog.Prune(NormalizeRoots(activeFallbackRoots));
                    _scanIncomplete = _catalog.Incomplete;
                    RefreshCount();
                }
                finally { _scanGate.Release(); }
            }
            finally { _reconcileGate.Release(); }
        });

        public Task ReindexAsync(IEnumerable<string> roots, IEnumerable<string> exclusions, CancellationToken token,
            bool maintenance = false, bool skipNoiseTrees = false)
        {
            var scope = NormalizeRoots(roots);
            var excluded = NormalizeExclusions(exclusions);
            return Task.Run(async () =>
            {
                EnsureInitialized();
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
                var ct = linked.Token;
                await _reconcileGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await _scanGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        using var background = new IndexMaintenance.BackgroundThread();
                        _scanIncomplete = true;
                        int skipped = 0;
                        Publish(true, CountItems(), 0, "正在扫描目录，已有结果可用");
                        ct.ThrowIfCancellationRequested();
                        Interlocked.Exchange(ref _watchError, 0);
                        long nextUpdate = 0;
                        _catalog.Scan(scope, excluded, ct, () =>
                        {
                            if (maintenance) YieldForActivity(ct);
                            if (SearchVisible && ct.WaitHandle.WaitOne(8)) ct.ThrowIfCancellationRequested();
                        }, (count, misses) =>
                        {
                            skipped = misses;
                            if (Environment.TickCount64 < nextUpdate) return;
                            nextUpdate = Environment.TickCount64 + 500;
                            Publish(true, _apps.Length + count, skipped, "正在补全目录索引");
                        });
                        _scanIncomplete = _catalog.Incomplete;
                        Publish(false, CountItems(), skipped, _scanIncomplete ? "部分目录暂不可访问，已有结果可用" : "索引已就绪" + WatchWarning());
                    }
                    catch (OperationCanceledException)
                    {
                        Publish(false, CountItems(), 0, "已保留进度，下次继续索引");
                        throw;
                    }
                    finally { _scanGate.Release(); }
                }
                finally { _reconcileGate.Release(); }
            }, token);
        }

        private void YieldForActivity(CancellationToken token)
        {
            if (IndexMaintenance.CanMaintain) return;
            _scanGate.Release();
            try { IndexMaintenance.WaitForIdle(token); }
            finally { _scanGate.Wait(); }
            token.ThrowIfCancellationRequested();
        }

        private static bool IsAccessFailure(Exception ex) =>
            ex is UnauthorizedAccessException || ex is IOException ||
            ex is System.Security.SecurityException || ex is ArgumentException || ex is NotSupportedException;

        public Task<List<SearchResult>> SearchAsync(string query, string filter, int limit, CancellationToken token) =>
            SearchAsync(query, filter, limit, token, false);

        public Task<List<SearchResult>> SearchAsync(string query, string filter, int limit, CancellationToken token, bool includeSystemItems) =>
            SearchAsync(query, filter, limit, token, includeSystemItems, null);

        public Task<List<SearchResult>> SearchAsync(
            string query,
            string filter,
            int limit,
            CancellationToken token,
            bool includeSystemItems,
            IEnumerable<string> includedRoots,
            IEnumerable<HiddenResult> hiddenResults = null,
            bool allowFilePinyin = false, FileDateFilter dateFilter = default, IEnumerable<string> exclusions = null)
        {
            List<HiddenResult> hidden = hiddenResults == null ? new List<HiddenResult>() : hiddenResults.Select(x => x.Clone()).ToList();
            string rawNormalized = SearchPolicy.NormalizeQuery(query);
            string input = rawNormalized.ToLowerInvariant();
            bool everyday = !includeSystemItems && !SearchPolicy.HasExplicitAbsolutePath(input);
            string selectedFilter = (filter ?? "all").ToLowerInvariant();
            var excludes = NormalizeExclusions(exclusions);
            List<string> scopedRoots = includedRoots == null ? null : NormalizeRoots(includedRoots);
            int maxResults = Math.Max(1, Math.Min(limit, 200));

            return Task.Run(delegate
            {
                token.ThrowIfCancellationRequested();
                EnsureInitialized();
                using (CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token))
                {
                    CancellationToken ct = linked.Token;
                    ct.ThrowIfCancellationRequested();
                    int kind = FilterKind(selectedFilter);
                    string[] tokens = input.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    bool canTryPinyin = allowFilePinyin && AppNameMatcher.IsPinyinCandidateQuery(input, tokens);
                    var usage = _usageStore.StatsSnapshot;
                    bool requestsAux = ApplicationPolicy.RequestsAuxiliary(input);

                    var candidates = new List<ScoredCandidate>();

                    // 1. In-memory Application search (< 0.05ms, supports full pinyin + initials)
                    if (kind == -1 || kind == 0)
                    {
                        AppEntry[] apps = _apps;
                        for (int i = 0; i < apps.Length; i++)
                        {
                            ref readonly AppEntry app = ref apps[i];
                            if (IsHidden(app.Id, app.Path, hidden)) continue;
                            if (tokens.Length > 0 && !MatchesApp(in app, input, tokens)) continue;

                            usage.TryGetValue(app.Id, out UsageStats stats);
                            var result = new SearchResult
                            {
                                Id = app.Id,
                                Name = app.Name,
                                Path = app.Path,
                                TargetStem = app.TargetStem,
                                Kind = ResultKind.App,
                                UsageCount = stats == null ? 0 : stats.Count,
                                LastOpen = stats == null ? 0 : stats.LastOpen
                            };
                            int rank = tokens.Length == 0 ? 2 : RankApp(in app, input, tokens);
                            candidates.Add(new ScoredCandidate
                            {
                                GroupOrder = 0,
                                AuxPenalty = !requestsAux && app.Auxiliary ? 1 : 0,
                                Rank = rank,
                                Result = result
                            });
                        }
                    }

                    if (kind != 0 && (scopedRoots == null || scopedRoots.Count > 0))
                    {
                        string fileInput = input.IndexOf('/') >= 0 && input.IndexOf("://", StringComparison.Ordinal) < 0
                            ? input.Replace('/', '\\')
                            : input;
                        string[] fileTokens = ReferenceEquals(fileInput, input)
                            ? tokens
                            : fileInput.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                        var policy = new SearchPolicy.FileQuery(
                            rawNormalized.IndexOf('/') >= 0 && rawNormalized.IndexOf("://", StringComparison.Ordinal) < 0 ? rawNormalized.Replace('/', '\\') : rawNormalized,
                            fileTokens);
                        _catalog.Visit(scopedRoots, excludes, kind == 2, ct, (parent, name, folder) =>
                        {
                            if ((kind == 1 && folder) || (kind == 2 && !folder)) return;
                            bool allName = true, anyName = false;
                            foreach (var term in fileTokens)
                            {
                                bool hit = name.Contains(term, StringComparison.OrdinalIgnoreCase);
                                allName &= hit;
                                anyName |= hit;
                            }
                            int rank = 6;
                            string path = null;
                            string fileName = null;
                            if (allName)
                                rank = fileTokens.Length == 0 ? 2 : name.Equals(fileInput, StringComparison.OrdinalIgnoreCase) ? 0
                                    : name.StartsWith(fileInput, StringComparison.OrdinalIgnoreCase) ? 1 : 2;
                            if (rank == 1 && !folder && SearchPolicy.ExactStem(name, fileInput)) rank = 0;
                            if (!allName && (!canTryPinyin || !AppNameMatcher.TryRankFilePinyin(name, folder, fileInput, fileTokens, out rank)))
                            {
                                if (!policy.PathTerms && !anyName) return;
                                // Pre-check path terms on (parent, name) before allocating Path.Combine string
                                string parentWithSlash = null;
                                foreach (var term in fileTokens)
                                {
                                    if (name.Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
                                    if (parent.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0) continue;
                                    int lastSlash = term.LastIndexOf('\\');
                                    if (lastSlash >= 0)
                                    {
                                        ReadOnlySpan<char> leafPart = term.AsSpan(lastSlash + 1);
                                        if (leafPart.Length > 0 && !name.StartsWith(leafPart, StringComparison.OrdinalIgnoreCase))
                                            return;
                                        parentWithSlash ??= parent.EndsWith("\\", StringComparison.Ordinal) ? parent : parent + "\\";
                                        if (SearchPolicy.EndsAtPathBoundary(parentWithSlash, term.AsSpan(0, lastSlash + 1)))
                                            continue;
                                    }
                                    return;
                                }
                            }
                            fileName ??= name.ToString();
                            path ??= Path.Combine(parent, fileName);
                            var resultKind = folder ? ResultKind.Folder : ResultKind.File;
                            bool noise = SearchPolicy.IsNoisePath(path, resultKind);
                            if (everyday && noise && !SearchPolicy.IsUnderExplicitTestRoot(path) && !policy.AllowsNoise(fileName, path)) return;
                            bool demoted = !noise && SearchPolicy.IsDemotedPath(path, resultKind);
                            if (excludes.Any(p => SearchPolicy.Within(path,p))) return;
                            string id = SearchResult.CreateId(resultKind, path);
                            if (IsHidden(id, path, hidden)) return;
                            usage.TryGetValue(id, out var stats);
                            if (!dateFilter.Includes(path, stats?.LastOpen ?? 0)) return;
                            candidates.Add(new ScoredCandidate { GroupOrder = 1, Rank = rank, Result = new SearchResult {
                                Name = fileName, Path = path, Kind = resultKind, Id = id, IsNoise = noise, IsDemoted = demoted, ExactStem = rank == 0 && fileName.Length != input.Length,
                                UsageCount = stats?.Count ?? 0, LastOpen = stats?.LastOpen ?? 0 } });
                            if (candidates.Count >= maxResults * 2)
                                candidates = Order(candidates, empty: tokens.Length == 0).Take(maxResults).ToList();
                        });
                    }

                    ct.ThrowIfCancellationRequested();
                    bool emptyQuery = tokens.Length == 0;
                    return Order(candidates, emptyQuery)
                        .Take(maxResults)
                        .Select(c => c.Result)
                        .ToList();
                }
            }, token);
        }

        private static IOrderedEnumerable<ScoredCandidate> Order(List<ScoredCandidate> candidates, bool empty) =>
            candidates
            .OrderBy(c => c.GroupOrder)
            .ThenBy(c => c.AuxPenalty)
            .ThenBy(c => c.Rank)
            .ThenBy(c => c.Result.ExactStem)
            .ThenBy(c => c.Result.IsNoise)
            .ThenByDescending(c => empty ? c.Result.LastOpen : c.Result.UsageCount)
            .ThenByDescending(c => empty ? c.Result.UsageCount : c.Result.LastOpen)
            .ThenBy(c => c.Result.IsDemoted)
            .ThenBy(c => empty && c.Result.Kind == ResultKind.App ? 0 : c.Result.Name.Length)
            .ThenBy(c => SearchPolicy.PathDepth(c.Result.Path))
            .ThenBy(c => (c.Result.Path ?? String.Empty).Length)
            .ThenBy(c => c.Result.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Result.Path, StringComparer.OrdinalIgnoreCase);

        private struct ScoredCandidate
        {
            public int GroupOrder;
            public int AuxPenalty;
            public int Rank;
            public SearchResult Result;
        }

        private static bool MatchesApp(in AppEntry app, string input, string[] tokens)
        {
            if (AppNameMatcher.TryRankAppExtra(app.Name, app.TargetStem, app.AsciiAcronym, app.AsciiCompact, input, tokens, out _))
                return true;

            for (int i = 0; i < tokens.Length; i++)
            {
                string part = tokens[i];
                if (app.Name.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    app.Path.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;
                if (!String.IsNullOrEmpty(app.TargetStem) && part.Length >= 2 &&
                    app.TargetStem.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;
                if (!String.IsNullOrEmpty(app.AsciiCompact) && part.Length >= 2 &&
                    app.AsciiCompact.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;
                if (!String.IsNullOrEmpty(app.AsciiAcronym) && part.Length >= 2 &&
                    app.AsciiAcronym.StartsWith(part, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (AppNameMatcher.MatchesAppToken(app.Pinyin, part))
                    continue;
                return false;
            }
            return true;
        }

        private static int RankApp(in AppEntry app, string input, string[] tokens)
        {
            string appName = app.Name;
            if (appName.Equals(input, StringComparison.OrdinalIgnoreCase) || AppNameMatcher.IsLocalizedAlias(appName, input)) return 0;
            if (appName.StartsWith(input, StringComparison.OrdinalIgnoreCase)) return 1;

            int best = 6;
            bool allInName = true;
            for (int i = 0; i < tokens.Length; i++)
            {
                if (appName.IndexOf(tokens[i], StringComparison.OrdinalIgnoreCase) < 0)
                {
                    allInName = false;
                    break;
                }
            }
            if (allInName) best = 2;

            if (AppNameMatcher.TryRankAppExtra(appName, app.TargetStem, app.AsciiAcronym, app.AsciiCompact, input, tokens, out int extraRank) && extraRank < best)
                best = extraRank;
            if (best <= 2) return best;

            if (AppNameMatcher.TryRankAppUnits(app.Pinyin, input, tokens, out int pyRank) && pyRank < best)
                best = pyRank;
            return best;
        }

        private static bool IsHidden(string id, string path, List<HiddenResult> hidden)
        {
            for (int i = 0; i < hidden.Count; i++)
            {
                HiddenResult rule = hidden[i];
                if (String.Equals(id, rule.Id, StringComparison.OrdinalIgnoreCase)) return true;
                if (rule.IncludeChildren && IsWithin(path, rule.Path)) return true;
            }
            return false;
        }

        private static int FilterKind(string filter)
        {
            if (filter == "app" || filter == "apps" || filter == "应用") return 0;
            if (filter == "file" || filter == "files" || filter == "文件") return 1;
            if (filter == "folder" || filter == "folders" || filter == "文件夹") return 2;
            if (filter == "items") return -2;
            return -1;
        }

        public void RecordUsage(SearchResult item)
        {
            if (item == null) return;
            EnsureInitialized();
            _usageStore.Record(item);
        }

        public void StartWatching(IEnumerable<string> roots, IEnumerable<string> exclusions, bool skipNoiseTrees = false)
        {
            EnsureInitialized();
            List<string> rootList = NormalizeRoots(roots);
            List<string> excluded = NormalizeExclusions(exclusions);
            lock (_watchers)
            {
                ThrowIfDisposed();
                foreach (FileSystemWatcher existing in _watchers) existing.Dispose();
                _watchers.Clear();
                _watchExclusions.Clear();
                _watchExclusions.AddRange(excluded);
                Interlocked.Exchange(ref _watchError, 0);
                foreach (string root in rootList)
                {
                    if (IsExcluded(root, excluded) || !Directory.Exists(root)) continue;
                    try
                    {
                        var watcher = new FileSystemWatcher(root)
                        {
                            IncludeSubdirectories = true,
                            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                            InternalBufferSize = 32768
                        };
                        watcher.Created += (_, args) => QueueChange(args.FullPath);
                        watcher.Deleted += (_, args) => QueueChange(args.FullPath);
                        watcher.Renamed += (_, args) => { QueueChange(args.OldFullPath); QueueChange(args.FullPath); };
                        watcher.Error += delegate { WatchError(); };
                        watcher.EnableRaisingEvents = true;
                        _watchers.Add(watcher);
                    }
                    catch (Exception ex)
                    {
                        if (!IsAccessFailure(ex)) throw;
                        WatchError();
                    }
                }
                if (_watchTimer == null) _watchTimer = new Timer(ProcessChanges, null, Timeout.Infinite, Timeout.Infinite);
                if (!_changes.IsEmpty) _watchTimer.Change(650, Timeout.Infinite);
            }
        }

        private void QueueChange(string path)
        {
            if (_disposed) return;
            lock (_watchers)
            {
                if (IsExcluded(path, _watchExclusions)) return;
            }
            if (_changes.Count > 40000) { WatchError(); return; }
            _changes.Enqueue(path);
            ScheduleChanges();
        }

        private void ScheduleChanges()
        {
            var timer = _watchTimer;
            if (timer != null && !_disposed && Interlocked.CompareExchange(ref _watchScheduled, 1, 0) == 0)
            {
                try { timer.Change(650, Timeout.Infinite); }
                catch (ObjectDisposedException) { Interlocked.Exchange(ref _watchScheduled, 0); }
            }
        }

        private void WatchError()
        {
            Interlocked.Exchange(ref _watchError, 1);
            IndexStatus status = Status;
            Publish(status.IsIndexing, status.ItemCount, status.SkippedCount, "部分文件变化未能实时同步；请在设置中重新索引。已有结果仍可用。");
        }

        private string WatchWarning() => _watchError != 0 ? " · 部分实时监视异常，请重新索引。" : String.Empty;

        private void ProcessChanges(object ignored)
        {
            Interlocked.Exchange(ref _watchScheduled, 0);
            if (_disposed || _changes.IsEmpty || Interlocked.CompareExchange(ref _watchProcessing, 1, 0) != 0) return;
            bool acquired = false;
            try
            {
                acquired = _scanGate.Wait(0);
                if (!acquired) return;

                List<string> exclusions;
                lock (_watchers) exclusions = new List<string>(_watchExclusions);
                var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (changed.Count < 1000 && _changes.TryDequeue(out var path)) changed.Add(path);
                _catalog.Changes(changed, exclusions, _lifetime.Token);
                RefreshCount();
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch { if (!_disposed) WatchError(); }
            finally
            {
                if (acquired) _scanGate.Release();
                Interlocked.Exchange(ref _watchProcessing, 0);
                if (!_disposed && !_changes.IsEmpty) ScheduleChanges();
            }
        }


        private void LoadAppsFromDisk()
        {
            if (!File.Exists(_appsFilePath)) return;
            try
            {
                using (var fs = new FileStream(_appsFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (fs.Length == 0 || fs.Length > 8 * 1024 * 1024) return;
                    var cat = JsonSerializer.Deserialize(fs, SearchCatalogJson.Default.PersistedAppCatalog);
                    if (cat != null && cat.Apps != null)
                    {
                        _apps = cat.Apps
                            .Where(x => x != null && !String.IsNullOrWhiteSpace(x.Path))
                            .Select(x => new AppEntry(x.Name, x.Path, x.TargetStem))
                            .ToArray();
                    }
                }
            }
            catch { }
        }

        private void SaveAppsToDisk(AppEntry[] apps)
        {
            string temp = _appsFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(_directory);
                var payload = new PersistedAppCatalog
                {
                    SchemaVersion = 2,
                    Apps = apps.Select(a => new PersistedAppEntry { Name = a.Name, Path = a.Path, TargetStem = a.TargetStem }).ToList()
                };
                using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(fs, payload, SearchCatalogJson.Default.PersistedAppCatalog);
                    fs.Flush();
                }
                if (File.Exists(_appsFilePath)) File.Replace(temp, _appsFilePath, null);
                else File.Move(temp, _appsFilePath);
            }
            catch { }
            finally
            {
                if (File.Exists(temp)) try { File.Delete(temp); } catch { }
            }
        }

        private List<string> NormalizeExclusions(IEnumerable<string> exclusions)
        {
            List<string> result = NormalizeRoots(exclusions);
            if (!result.Contains(_directory, StringComparer.OrdinalIgnoreCase)) result.Add(_directory);
            return result;
        }

        public static List<string> GetLocalRoots()
        {
            var roots = new List<string>();
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    if ((drive.DriveType == DriveType.Fixed || drive.DriveType == DriveType.Removable) && drive.IsReady)
                        roots.Add(drive.RootDirectory.FullName);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return roots;
        }

        public static List<string> GetControlledFallbackRoots(IEnumerable<string> rawRoots, bool includeSystemItems, out List<string> extraExclusions)
        {
            extraExclusions = new List<string>();
            return NormalizeRoots(rawRoots);
        }

        private static List<string> NormalizeRoots(IEnumerable<string> roots)
        {
            var result = new List<string>();
            if (roots == null) return result;
            foreach (string root in roots)
            {
                if (String.IsNullOrWhiteSpace(root)) continue;
                string normalized = NormalizePath(root);
                if (!result.Any(existing => IsWithin(normalized, existing)))
                {
                    result.RemoveAll(existing => IsWithin(existing, normalized));
                    result.Add(normalized);
                }
            }
            return result;
        }

        private static string NormalizePath(string path)
        {
            string value = System.IO.Path.GetFullPath(path);
            string root = System.IO.Path.GetPathRoot(value);
            return value.Length > root.Length
                ? value.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)
                : value;
        }

        private static bool IsWithin(string path, string parent) =>
            path.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(parent.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        private static bool IsExcluded(string path, IEnumerable<string> exclusions) =>
            exclusions.Any(exclusion => IsWithin(path, exclusion));

        private void EnsureInitialized()
        {
            ThrowIfDisposed();
            if (!_initialized) throw new InvalidOperationException("请先初始化索引引擎。");
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException("SearchEngine");
        }

        private long TotalCountLocked() => _apps.Length + _catalog.Count;

        private void RefreshCount()
        {
            IndexStatus current = Status;
            Publish(current.IsIndexing, TotalCountLocked(), current.SkippedCount, current.Message);
        }

        private long CountItems() => _apps.Length + _catalog.Count;
        private long SafeCount() => _disposed ? 0 : CountItems();

        private void Publish(bool indexing, long count, int skipped, string message)
        {
            IndexStatus snapshot;
            lock (_stateLock)
            {
                _status = new IndexStatus
                {
                    IsIndexing = indexing,
                    ItemCount = count,
                    SkippedCount = skipped,
                    Message = message
                };
                snapshot = Clone(_status);
            }
            StatusChanged?.Invoke(snapshot);
        }

        private static IndexStatus Clone(IndexStatus s) =>
            new IndexStatus { IsIndexing = s.IsIndexing, ItemCount = s.IsIndexing ? s.ItemCount : s.ItemCount, SkippedCount = s.SkippedCount, Message = s.Message };

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _lifetime.Cancel();
            try
            {
                if (_scanGate.Wait(TimeSpan.FromSeconds(8)))
                    _scanGate.Release();
            }
            catch (ObjectDisposedException) { }

            lock (_watchers)
            {
                foreach (FileSystemWatcher watcher in _watchers) watcher.Dispose();
                _watchers.Clear();
                _watchTimer?.Dispose();
                _watchTimer = null;
            }

            _usageStore.Dispose();
        }
    }
}
