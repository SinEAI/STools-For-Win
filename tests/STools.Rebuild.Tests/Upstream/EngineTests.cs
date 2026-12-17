#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace STools.Features.Search
{
    public static class EngineTests
    {
        public static string Run()
        {
            string root = STools.Rebuild.Tests.TestEnvironment.SearchFixturePath("engine-tests");
            try
            {
            string fixture = System.IO.Path.Combine(root, "fixture");
            string state = System.IO.Path.Combine(root, "state");
            Directory.CreateDirectory(fixture);
            Directory.CreateDirectory(System.IO.Path.Combine(fixture, "needle-directory"));
            Directory.CreateDirectory(System.IO.Path.Combine(fixture, "private"));
            Directory.CreateDirectory(System.IO.Path.Combine(fixture, "private2"));
            File.WriteAllText(System.IO.Path.Combine(fixture, "needle.txt"), "fixture");
            File.WriteAllText(System.IO.Path.Combine(fixture, "needle-directory", "alpha.txt"), "fixture");
            File.WriteAllText(System.IO.Path.Combine(fixture, "年度计划.docx"), "fixture");
            File.WriteAllText(System.IO.Path.Combine(fixture, "README.md"), "fixture");
            File.WriteAllText(System.IO.Path.Combine(fixture, "literal_100%.txt"), "fixture");
            File.WriteAllText(System.IO.Path.Combine(fixture, "literalA100x.txt"), "fixture");
            File.WriteAllText(System.IO.Path.Combine(fixture, "private", "excluded.txt"), "fixture");
            File.WriteAllText(System.IO.Path.Combine(fixture, "private2", "included.txt"), "fixture");
            File.WriteAllText(System.IO.Path.Combine(fixture, "Need"), "fixture");
            File.WriteAllText(System.IO.Path.Combine(fixture, "policy-hidden.DLL"), "fixture");
            File.WriteAllText(System.IO.Path.Combine(fixture, "policy-visible.json"), "fixture");
            File.WriteAllText(System.IO.Path.Combine(fixture, "policy-visible.dat"), "fixture");
            foreach (string folder in new[] { "AppData", ".git", "node_modules", "__pycache__", ".venv", "cache", "cache-notes", "node_modules-notes", "bin", "obj" })
            {
                Directory.CreateDirectory(System.IO.Path.Combine(fixture, folder));
                File.WriteAllText(System.IO.Path.Combine(fixture, folder, "policy-notes.txt"), "fixture");
            }
            string[] roots = new[] { fixture };
            string[] exclusions = new[] { System.IO.Path.Combine(fixture, "private") };
            int passed = 0;
            using (SearchEngine engine = new SearchEngine(state))
            {
                engine.InitializeAsync().GetAwaiter().GetResult();
                engine.ReplaceApplicationsAsync(new[]
                {
                    new SearchResult { Name = "Needle", Path = "shell:AppsFolder\\fixture-needle", Kind = ResultKind.App },
                    new SearchResult { Name = "Editor", Path = "shell:AppsFolder\\fixture-editor", Kind = ResultKind.App },
                    new SearchResult { Name = "系统诊断", Path = "C:\\Program Files\\Fixture\\diagnose.exe", Kind = ResultKind.App }
                }).GetAwaiter().GetResult();
                engine.ReindexAsync(roots, exclusions, CancellationToken.None).GetAwaiter().GetResult();
                Check(engine.Status.ItemCount >= 10 && !engine.Status.IsIndexing, "persistent index populated", ref passed);
                Check(Find(engine, "Need", "all")[0].Kind == ResultKind.App, "application prefix ranks before exact filename", ref passed);
                Check(Find(engine, "policy-hidden", "files").Count == 0, "default mode hides system/binary extensions", ref passed);
                Check(engine.SearchAsync("policy-hidden", "files", 100, CancellationToken.None, true).GetAwaiter().GetResult().Count == 1, "show system items restores complete indexed results", ref passed);
                Check(Find(engine, "policy-notes", "files").Count == 4, "noise directories hidden with exact segment boundaries; bin and obj retained", ref passed);
                Check(Find(engine, "policy-visible", "files").Count == 2, "json and dat remain useful documents", ref passed);
                Check(Find(engine, "系统诊断", "all").Count == 1, "applications under Program Files are never filtered", ref passed);
                Check(Find(engine, System.IO.Path.Combine(fixture, "policy-hidden.DLL"), "files").Count == 1, "absolute path bypasses everyday filtering", ref passed);
                Check(Find(engine, "\"" + System.IO.Path.Combine(fixture, "policy-hidden.DLL").Replace('\\', '/') + "\"", "files").Count == 1, "quoted absolute path and forward slashes normalize", ref passed);
                var needle = Find(engine, "needle", "all");
                Check(needle[0].Kind == ResultKind.App && needle[0].Name == "Needle", "exact application name ranks first", ref passed);
                Check(needle.Any(x => x.Name == "needle.txt") && !needle.Any(x => x.Name == "alpha.txt"), "a matching parent alone does not return every child", ref passed);
                Check(Find(engine, "年度", "files").Count == 1, "two-character Chinese fallback", ref passed);
                Check(Find(engine, "年度计划", "files").Count == 1, "Chinese trigram/fulltext match", ref passed);
                Check(Find(engine, "needle alpha", "files").Single().Name == "alpha.txt", "name and directory terms can be combined", ref passed);
                Check(Find(engine, "readme", "files").Count == 1, "case insensitive filename", ref passed);
                Check(Find(engine, "年度计划 docx", "files").Count == 1, "multiple token AND", ref passed);
                Check(Find(engine, "年度计划 missing-token", "all").Count == 0, "AND rejects partial match", ref passed);
                Check(Find(engine, "100%", "files").Count == 1, "literal percent escaping", ref passed);
                Check(Find(engine, "literal_", "files").Count == 1, "literal underscore escaping", ref passed);
                Check(Find(engine, "' OR 1=1 --", "all").Count == 0, "SQL and FTS injection-safe search", ref passed);
                Check(Find(engine, "excluded", "all").Count == 0 && Find(engine, "included", "all").Count == 1, "directory exclusion boundary", ref passed);
                Check(Find(engine, "needle", "folders").All(x => x.Kind == ResultKind.Folder), "kind filter", ref passed);
                var opened = Find(engine, "年度计划", "files")[0];
                engine.RecordUsage(opened);
                Check(Find(engine, "", "files")[0].Id == opened.Id, "recent open ranks first within files", ref passed);
                Check(Find(engine, "", "all")[0].Kind == ResultKind.App && Find(engine, "needle", "items").All(x => x.Kind != ResultKind.App), "empty search keeps applications first; items filter excludes applications", ref passed);
                Check(engine.SearchAsync("needle", "items", 100, CancellationToken.None, true, new string[0]).GetAwaiter().GetResult().Count == 0, "empty fallback root scope hides all legacy files", ref passed);
                Check(engine.SearchAsync("included", "items", 100, CancellationToken.None, true, new[] { System.IO.Path.Combine(fixture, "private") }).GetAwaiter().GetResult().Count == 0, "fallback root scope honors directory boundaries", ref passed);
                Check(engine.SearchAsync("needle", "all", 100, CancellationToken.None, true, new string[0]).GetAwaiter().GetResult().Count == 1, "fallback scope never hides applications", ref passed);
                long beforeCancel = engine.Status.ItemCount;
                using (CancellationTokenSource cancellation = new CancellationTokenSource())
                {
                    Action<IndexStatus> cancelOnStart = delegate(IndexStatus status) { if (status.IsIndexing) cancellation.Cancel(); };
                    engine.StatusChanged += cancelOnStart;
                    bool cancelled = false;
                    try { engine.ReindexAsync(roots, exclusions, cancellation.Token).GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) { cancelled = true; }
                    engine.StatusChanged -= cancelOnStart;
                    Check(cancelled && engine.Status.ItemCount == beforeCancel && !engine.Status.IsIndexing, "cancellation preserves previous index", ref passed);
                }
                using (CancellationTokenSource cancelledSearch = new CancellationTokenSource())
                {
                    cancelledSearch.Cancel();
                    bool cancelled = false;
                    try { engine.SearchAsync("needle", "all", 50, cancelledSearch.Token).GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) { cancelled = true; }
                    Check(cancelled, "search cancellation", ref passed);
                }
                engine.StartWatching(roots, exclusions);
                string liveFile = System.IO.Path.Combine(fixture, "watch-created.txt");
                File.WriteAllText(liveFile, "fixture");
                Check(WaitUntil(delegate { return Find(engine, "watch-created", "files").Count == 1; }), "watcher create", ref passed);
                string renamedFile = System.IO.Path.Combine(fixture, "watch-renamed.txt");
                File.Move(liveFile, renamedFile);
                Check(WaitUntil(delegate { return Find(engine, "watch-renamed", "files").Count == 1 && Find(engine, "watch-created", "files").Count == 0; }), "watcher rename", ref passed);
                File.Delete(renamedFile);
                Check(WaitUntil(delegate { return Find(engine, "watch-renamed", "files").Count == 0; }), "watcher delete", ref passed);
                string oldDirectory = System.IO.Path.Combine(fixture, "directory-old");
                string newDirectory = System.IO.Path.Combine(fixture, "directory-new");
                Directory.CreateDirectory(oldDirectory);
                File.WriteAllText(System.IO.Path.Combine(oldDirectory, "child.txt"), "fixture");
                Check(WaitUntil(delegate { return Find(engine, "directory-old child", "files").Count == 1; }), "watcher directory tree create", ref passed);
                Directory.Move(oldDirectory, newDirectory);
                Check(WaitUntil(delegate { return Find(engine, "directory-new child", "files").Count == 1 && Find(engine, "directory-old", "all").Count == 0; }), "watcher directory tree rename", ref passed);
                File.Delete(System.IO.Path.Combine(newDirectory, "child.txt"));
                Directory.Delete(newDirectory);
                Check(WaitUntil(delegate { return Find(engine, "directory-new", "all").Count == 0; }), "watcher directory tree delete", ref passed);
                engine.StartWatching(new string[0], exclusions);
                File.Delete(System.IO.Path.Combine(fixture, "README.md"));
                engine.ReindexAsync(roots, exclusions, CancellationToken.None).GetAwaiter().GetResult();
                Check(Find(engine, "readme", "files").Count == 0, "rescan removes offline deletions", ref passed);
                Check(!File.Exists(System.IO.Path.Combine(state, "search-index.sqlite3")) && File.Exists(System.IO.Path.Combine(state, "fallback.sdb")), "directory-block catalog persists searchable names", ref passed);
                Check(PolicyVisible("C:\\Windows\\System32\\policy.txt", ResultKind.File) == false && PolicyVisible("C:\\Program Files\\Fixture\\policy.txt", ResultKind.File) == false, "Windows and Program Files roots hidden", ref passed);
                Check(PolicyVisible("C:\\Projects\\Windows\\policy.txt", ResultKind.File) && PolicyVisible("C:\\Windows-old\\policy.txt", ResultKind.File), "ordinary Windows-named folders and boundary lookalikes remain", ref passed);
                Check(PolicyVisible("C:\\Documents\\cache", ResultKind.File) && !PolicyVisible("C:\\Documents\\cache", ResultKind.Folder), "directory policies do not hide a same-named ordinary file", ref passed);
                engine.ReindexAsync(roots, new[] { fixture }, CancellationToken.None).GetAwaiter().GetResult();
                Check(Find(engine, "年度计划", "files").Count == 0 && Find(engine, "Needle", "apps").Count == 1, "excluding a previously indexed root purges only file metadata", ref passed);
                engine.ReindexAsync(roots, exclusions, CancellationToken.None).GetAwaiter().GetResult();
            }
            using (SearchEngine reopened = new SearchEngine(state))
            {
                reopened.InitializeAsync().GetAwaiter().GetResult();
                Check(Find(reopened, "年度计划", "files").Count == 1, "index survives restart", ref passed);
                Check(Find(reopened, "", "files")[0].Name == "年度计划.docx", "usage survives restart", ref passed);
                Check(!File.Exists(System.IO.Path.Combine(state, "search-index.sqlite3")), "restart never recreates SQLite database", ref passed);
            }
            return passed + " engine checks passed. Compact fallback snapshot; zero SQLite. Fixture: " + root;
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            }
        }

        private static List<SearchResult> Find(SearchEngine engine, string query, string filter)
        {
            return engine.SearchAsync(query, filter, 100, CancellationToken.None).GetAwaiter().GetResult();
        }
        private static bool PolicyVisible(string path, ResultKind kind)
        {
            return !SearchPolicy.IsNoisePath(path, kind);
        }
        private static bool WaitUntil(Func<bool> condition)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(8);
            do { if (condition()) return true; Thread.Sleep(100); } while (DateTime.UtcNow < deadline);
            return condition();
        }
        private static void Check(bool passed, string description, ref int count)
        {
            if (!passed) throw new InvalidOperationException("Engine self-test failed: " + description);
            count++;
        }
    }
}

