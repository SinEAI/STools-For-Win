using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace STools.Features.Search;

public sealed partial class CompactNtfsIndex
{
    internal async Task ReleaseCoveredRootsAsync(IEnumerable<string> roots, CancellationToken token)
    {
        var covered = roots.Select(NormalizeRoot).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (covered.Length == 0) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        await _writes.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            foreach (var root in covered)
            {
                linked.Token.ThrowIfCancellationRequested();
                string prefix = Path.Combine(_storageDirectory, RootKey(root));
                if (!_volumes.ContainsKey(root) && !File.Exists(prefix + ".current") && !File.Exists(prefix + ".wsi")) continue;
                File.Delete(prefix + ".current");
                var next = new Dictionary<string, VolumeState>(_volumes, StringComparer.OrdinalIgnoreCase);
                if (next.Remove(root, out var previous))
                {
                    _volumes = next;
                    previous.Basis.MarkObsolete();
                    previous.Basis.Release();
                }
                CleanupGeneration(prefix, null);
                TryDeleteCacheFile(prefix + ".wal");
                _journalRepairRequired.Remove(root);
            }
        }
        finally { _writes.Release(); }
    }

    private IEnumerable<string> SnapshotStems() =>
        Directory.EnumerateFiles(_storageDirectory)
            .Where(p => Path.GetExtension(p) is ".current" or ".wsi")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(s => s.Length == 24 && s.All(Uri.IsHexDigit))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private VolumeState LoadVolume(string stem, CancellationToken token)
    {
        string prefix = Path.Combine(_storageDirectory, stem);
        string manifest = prefix + ".current";
        string legacy = prefix + ".wsi";
        if (File.Exists(manifest))
        {
            try
            {
                if (new FileInfo(manifest).Length != 32 ||
                    !Guid.TryParseExact(File.ReadAllText(manifest), "N", out var generation))
                    throw new InvalidDataException("无效的 NTFS 快照代号。");
                string path = prefix + "." + generation.ToString("N") + ".wsm";
                var current = OpenBasis(path, stem, token, out _, out _);
                if (current.Basis.HasNameOrder)
                {
                    CleanupGeneration(prefix, path);
                    return current;
                }
                current.Basis.Release();
                throw new InvalidDataException("不支持的 NTFS 快照版本。");
            }
            catch (IOException) when (File.Exists(legacy)) { }
            catch (InvalidDataException) when (File.Exists(legacy)) { }
        }

        var info = new FileInfo(legacy);
        VolumeState prior = null;
        foreach (string candidate in Directory.EnumerateFiles(_storageDirectory, stem + ".*.wsm"))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var state = OpenBasis(candidate, stem, token, out long length, out long ticks);
                if (!state.Basis.HasNameOrder && length == info.Length && ticks == info.LastWriteTimeUtc.Ticks)
                {
                    prior = state;
                    break;
                }
                state.Basis.Release();
            }
            catch (IOException) { }
            catch (InvalidDataException) { }
        }
        prior ??= ReadSnapshot(legacy);
        if (!RootKey(prior.Root).Equals(stem, StringComparison.OrdinalIgnoreCase))
        {
            prior.Basis.Release();
            throw new InvalidDataException("NTFS 卷索引和卷根目录不符。");
        }
        var migrated = CommitMappedVolume(prior, token);
        if (migrated.Count >= 20000) CompactManagedHeap();
        return migrated;
    }

    private static VolumeState OpenBasis(string path, string stem, CancellationToken token, out long length, out long ticks)
    {
        var basis = VolumeBasis.OpenMapped(path, out string root, out string volume, out ulong journal,
            out long cursor, out length, out ticks, token);
        if (!RootKey(root).Equals(stem, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(volume))
        {
            basis.Release();
            throw new InvalidDataException("NTFS 卷标识无效。");
        }
        return new VolumeState(root, volume, journal, cursor, basis, null);
    }

    // Immutable generations let concurrent readers finish on their old map. The small pointer
    // is the commit record. The WAL remains replayable on either side of the atomic switch.
    private VolumeState CommitMappedVolume(VolumeState state, CancellationToken token)
    {
        Directory.CreateDirectory(_storageDirectory);
        string stem = RootKey(state.Root);
        string prefix = Path.Combine(_storageDirectory, stem);
        string generation = Guid.NewGuid().ToString("N");
        string map = prefix + "." + generation + ".wsm";
        string pointer = prefix + "." + generation + ".new";
        VolumeState next = null;
        bool committed = false;
        try
        {
            WriteMappedFile(map, state, token);
            next = OpenBasis(map, stem, token, out _, out _);
            using (var file = new FileStream(pointer, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(Encoding.ASCII.GetBytes(generation));
                file.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(pointer, prefix + ".current", true);
            committed = true;
            state.Basis.MarkObsolete();
            return next;
        }
        finally
        {
            state.Basis.Release();
            if (committed) CleanupGeneration(prefix, map);
            else
            {
                next?.Basis.Release();
                TryDeleteCacheFile(map);
            }
            TryDeleteCacheFile(pointer);
        }
    }

    private void CleanupGeneration(string prefix, string current)
    {
        TryDeleteCacheFile(prefix + ".wsi");
        string[] generations;
        try { generations = Directory.GetFiles(_storageDirectory, Path.GetFileName(prefix) + ".*.wsm"); }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }
        foreach (string path in generations)
            if (!path.Equals(current, StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(Path.GetExtension(Path.GetFileNameWithoutExtension(path)).TrimStart('.'), "N", out _))
                TryDeleteCacheFile(path);
    }

    private static void TryDeleteCacheFile(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static byte[] HashPrefix(Stream stream, long length, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        stream.Position = 0;
        byte[] buffer = new byte[64 * 1024];
        while (length > 0)
        {
            token.ThrowIfCancellationRequested();
            int n = stream.Read(buffer, 0, (int)Math.Min(length, buffer.Length));
            if (n == 0) throw new EndOfStreamException();
            hash.AppendData(buffer, 0, n);
            length -= n;
        }
        return hash.GetHashAndReset();
    }

    private static int[] BuildNameOrder(VolumeBasis basis, CancellationToken token)
    {
        int[] offsets = new int[basis.NodeCount];
        for (int i = 0; i < offsets.Length; i++) offsets[i] = i;
        Array.Sort(offsets, (a, b) =>
        {
            var left = basis.ScanSpan[a];
            var right = basis.ScanSpan[b];
            return left.NameOffset == right.NameOffset ? 0 : CompareUtf8(basis.NameAt(a), basis.NameAt(b), false);
        });
        token.ThrowIfCancellationRequested();
        return offsets;
    }

    // Invariant scalar folding keeps the on-disk ordering identical during build and lookup.
    // Prefix comparison returns equality as soon as the entire query has matched.
    private static int CompareUtf8(ReadOnlySpan<byte> name, ReadOnlySpan<byte> query, bool prefix)
    {
        while (!name.IsEmpty && !query.IsEmpty)
        {
            int a = FoldNext(ref name);
            int b = FoldNext(ref query);
            if (a != b) return a.CompareTo(b);
        }
        return query.IsEmpty && prefix ? 0 : name.Length.CompareTo(query.Length);
    }

    private static int FoldNext(ref ReadOnlySpan<byte> bytes)
    {
        byte first = bytes[0];
        if (first < 128)
        {
            bytes = bytes[1..];
            return first is >= (byte)'a' and <= (byte)'z' ? first - 32 : first;
        }
        Rune.DecodeFromUtf8(bytes, out var rune, out int consumed);
        bytes = bytes[Math.Max(1, consumed)..];
        return Rune.ToUpperInvariant(rune).Value;
    }

    private static int PrefixBoundary(in BasisLease lease, ReadOnlySpan<byte> query, bool upper)
    {
        var order = lease.NameOrder;
        int lo = 0, hi = order.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            var node = lease.Scan[order[mid]];
            int cmp = CompareUtf8(lease.NameArena.Slice(node.NameOffset, node.NameByteLen), query, true);
            if (cmp < 0 || (upper && cmp == 0)) lo = mid + 1; else hi = mid;
        }
        return lo;
    }
}
