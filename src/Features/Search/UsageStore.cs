using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace STools.Features.Search
{
    public sealed class UsageRecord
    {
        public string Id;
        public string Name;
        public string Path;
        public ResultKind Kind;
        public long Count;
        public long LastOpen;

        public UsageRecord Clone() => new UsageRecord
        {
            Id = Id,
            Name = Name,
            Path = Path,
            Kind = Kind,
            Count = Count,
            LastOpen = LastOpen
        };
    }

    internal sealed class UsagePayload
    {
        public int SchemaVersion = 1;
        public List<UsageRecord> Records = new List<UsageRecord>();
    }

    /// <summary>
    /// 轻量 Frecency 使用记忆库（usage.json &lt; 100 KB），纯内存快照无锁读、防抖原子落盘。
    /// </summary>
    public sealed class UsageStore : IDisposable
    {
        private const int MaxEntries = 2000;
        private readonly string _directory;
        private readonly string _filePath;
        private readonly object _sync = new object();
        private readonly object _ioLock = new object();
        private Timer _flushTimer;
        private bool _dirty;
        private bool _disposed;

        // Queries enumerate these immutable records. Only the public stats snapshot needs a hash index.
        private volatile UsageRecord[] _records = Array.Empty<UsageRecord>();

        private volatile ReadOnlyDictionary<string, UsageStats> _statsSnapshot =
            new ReadOnlyDictionary<string, UsageStats>(new Dictionary<string, UsageStats>(StringComparer.OrdinalIgnoreCase));

        public UsageStore(string directory)
        {
            _directory = Path.GetFullPath(directory);
            _filePath = Path.Combine(_directory, "usage.json");
        }

        public IDictionary<string, UsageStats> StatsSnapshot => _statsSnapshot;

        public void Load()
        {
            Directory.CreateDirectory(_directory);
            var map = new Dictionary<string, UsageRecord>(StringComparer.OrdinalIgnoreCase);

            if (File.Exists(_filePath))
            {
                try
                {
                    using (var fs = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        if (fs.Length > 0 && fs.Length <= 8 * 1024 * 1024)
                        {
                            var payload = JsonSerializer.Deserialize(fs, SearchCatalogJson.Default.UsagePayload);
                            if (payload != null && payload.Records != null)
                            {
                                foreach (var r in payload.Records)
                                {
                                    if (r != null && !String.IsNullOrWhiteSpace(r.Id) && r.Count > 0)
                                        map[r.Id] = r;
                                }
                            }
                        }
                    }
                }
                catch
                {
                    // Corrupted usage file falls back cleanly without blocking search startup.
                }
            }

            lock (_sync)
            {
                PublishLocked(map);
            }
        }

        public void Record(SearchResult item)
        {
            if (item == null || String.IsNullOrWhiteSpace(item.Path)) return;
            long now = DateTime.UtcNow.Ticks;
            string id = SearchResult.CreateId(item.Kind, item.Path);

            lock (_sync)
            {
                if (_disposed) return;
                var next = _records.ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
                next.TryGetValue(id, out var prev);
                next[id] = new UsageRecord
                {
                    Id = id,
                    Name = String.IsNullOrWhiteSpace(item.Name) ? System.IO.Path.GetFileName(item.Path) : item.Name,
                    Path = item.Path,
                    Kind = item.Kind,
                    Count = (prev?.Count ?? 0) + 1,
                    LastOpen = now
                };

                if (next.Count > MaxEntries)
                {
                    next = next.Values
                        .OrderByDescending(x => x.LastOpen)
                        .ThenByDescending(x => x.Count)
                        .Take(MaxEntries)
                        .ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
                }

                PublishLocked(next);
                _dirty = true;
                if (_flushTimer == null)
                    _flushTimer = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
                try { _flushTimer.Change(1200, Timeout.Infinite); } catch (ObjectDisposedException) { }
            }
        }

        public List<SearchResult> QueryRecentFiles(
            string filter,
            int limit,
            bool includeSystemItems,
            IEnumerable<string> exclusions,
            IEnumerable<HiddenResult> hiddenResults,
            FileDateFilter date = default, string query = "")
        {
            var snapshot = _records;
            var terms = query.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            bool pinyin = AppNameMatcher.IsPinyinCandidateQuery(query, terms);
            var policy = new SearchPolicy.FileQuery(query, terms);
            if (snapshot.Length == 0 || limit <= 0) return new List<SearchResult>();

            string f = (filter ?? "all").ToLowerInvariant();
            bool filesOnly = f == "file" || f == "files" || f == "文件";
            bool foldersOnly = f == "folder" || f == "folders" || f == "文件夹";
            var hidden = hiddenResults?.ToList() ?? new List<HiddenResult>();
            var excluded = exclusions?
                .Where(x => !String.IsNullOrWhiteSpace(x))
                .Select(x => System.IO.Path.GetFullPath(x).TrimEnd('\\', '/'))
                .ToList() ?? new List<string>();

            var candidates = snapshot
                .Where(r => r.Kind == ResultKind.File || r.Kind == ResultKind.Folder)
                .Where(r => (!filesOnly || r.Kind == ResultKind.File) && (!foldersOnly || r.Kind == ResultKind.Folder))
                .Where(r => !String.IsNullOrWhiteSpace(r.Path))
                .OrderByDescending(r => r.LastOpen)
                .ThenByDescending(r => r.Count);

            var results = new List<SearchResult>();
            foreach (var r in candidates)
            {
                if (!date.Includes(r.Path, r.LastOpen)) continue;
                string name = string.IsNullOrWhiteSpace(r.Name) ? Path.GetFileName(r.Path) : r.Name;
                if (terms.Length > 0 && !((policy.PathTerms || terms.Any(t => name.Contains(t, StringComparison.OrdinalIgnoreCase))) &&
                    terms.All(t => r.Path.Contains(t, StringComparison.OrdinalIgnoreCase))) &&
                    !(pinyin && AppNameMatcher.TryRankFilePinyin(name, r.Kind == ResultKind.Folder, query, terms, out _))) continue;
                if (!includeSystemItems && SearchPolicy.IsNoisePath(r.Path, r.Kind) && !policy.AllowsNoise(name, r.Path)) continue;
                if (excluded.Any(ex => IsWithin(r.Path, ex))) continue;

                var res = new SearchResult
                {
                    Id = r.Id,
                    Name = String.IsNullOrWhiteSpace(r.Name) ? System.IO.Path.GetFileName(r.Path) : r.Name,
                    Path = r.Path,
                    Kind = r.Kind,
                    UsageCount = r.Count,
                    LastOpen = r.LastOpen
                };
                if (hidden.Any(h => h.Matches(res))) continue;
                if (!PathPresence.Exists(r.Path, r.Kind == ResultKind.Folder)) continue;

                results.Add(res);
                if (results.Count >= limit) break;
            }
            return results;
        }

        public List<SearchResult> SearchUsedItemsByPinyin(
            string query,
            string filter,
            int limit,
            bool includeSystemItems,
            IEnumerable<string> exclusions,
            IEnumerable<HiddenResult> hiddenResults)
        {
            string value = SearchPolicy.NormalizeQuery(query);
            if (value.Length == 0 || limit <= 0) return new List<SearchResult>();
            var snapshot = _records;
            if (snapshot.Length == 0) return new List<SearchResult>();

            string f = (filter ?? "all").ToLowerInvariant();
            bool filesOnly = f == "file" || f == "files" || f == "文件";
            bool foldersOnly = f == "folder" || f == "folders" || f == "文件夹";
            var hidden = hiddenResults?.ToList() ?? new List<HiddenResult>();
            var excluded = exclusions?
                .Where(x => !String.IsNullOrWhiteSpace(x))
                .Select(x => System.IO.Path.GetFullPath(x).TrimEnd('\\', '/'))
                .ToList() ?? new List<string>();

            var matches = new List<(int Rank, SearchResult Item)>();
            foreach (var r in snapshot)
            {
                if (r.Kind != ResultKind.File && r.Kind != ResultKind.Folder) continue;
                if ((filesOnly && r.Kind != ResultKind.File) || (foldersOnly && r.Kind != ResultKind.Folder)) continue;
                if (String.IsNullOrWhiteSpace(r.Path) || String.IsNullOrWhiteSpace(r.Name)) continue;

                var candidate = new SearchResult
                {
                    Id = r.Id,
                    Name = r.Name,
                    Path = r.Path,
                    Kind = r.Kind,
                    UsageCount = r.Count,
                    LastOpen = r.LastOpen
                };
                int rank = SearchRanking.Rank(candidate, value, allowPinyin: true);
                if (rank > 5) continue;
                if (!includeSystemItems && SearchPolicy.IsNoisePath(r.Path, r.Kind)) continue;
                if (excluded.Any(ex => IsWithin(r.Path, ex))) continue;
                if (hidden.Any(h => h.Matches(candidate))) continue;
                if (!PathPresence.Exists(r.Path, r.Kind == ResultKind.Folder)) continue;
                matches.Add((rank, candidate));
            }

            return matches
                .OrderBy(x => x.Rank)
                .ThenByDescending(x => x.Item.UsageCount)
                .ThenByDescending(x => x.Item.LastOpen)
                .Take(limit)
                .Select(x => x.Item)
                .ToList();
        }

        private static bool IsWithin(string path, string parent) =>
            path.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(parent.TrimEnd('\\', '/') + "\\", StringComparison.OrdinalIgnoreCase);

        private void PublishLocked(Dictionary<string, UsageRecord> map)
        {
            _records = map.Values.ToArray();
            var stats = new Dictionary<string, UsageStats>(map.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in map)
                stats[kv.Key] = new UsageStats(kv.Value.Count, kv.Value.LastOpen);
            _statsSnapshot = new ReadOnlyDictionary<string, UsageStats>(stats);
        }

        public void Flush()
        {
            lock (_ioLock)
            {
                List<UsageRecord> snapshot;
                lock (_sync)
                {
                    if (!_dirty) return;
                    snapshot = _records
                        .OrderByDescending(x => x.LastOpen)
                        .ThenByDescending(x => x.Count)
                        .Take(MaxEntries)
                        .ToList();
                    _dirty = false;
                }

                string temp = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    Directory.CreateDirectory(_directory);
                    var payload = new UsagePayload { SchemaVersion = 1, Records = snapshot };
                    using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        JsonSerializer.Serialize(fs, payload, SearchCatalogJson.Default.UsagePayload);
                        fs.Flush();
                    }
                    if (File.Exists(_filePath)) File.Replace(temp, _filePath, null);
                    else File.Move(temp, _filePath);
                }
                catch
                {
                    lock (_sync) _dirty = true;
                }
                finally
                {
                    if (File.Exists(temp)) try { File.Delete(temp); } catch { }
                }
            }
        }

        public void Dispose()
        {
            Timer timer;
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                timer = _flushTimer;
                _flushTimer = null;
            }
            timer?.Dispose();
            Flush();
        }
    }
}
