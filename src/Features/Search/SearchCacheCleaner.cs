using System.IO;
using System.Threading.Tasks;

namespace STools.Features.Search;

public static class SearchCacheCleaner
{
    public static Task ClearAsync(string directory) => Task.Run(() =>
    {
        if (!Directory.Exists(directory)) return;

        foreach (string cacheFile in new[] { "apps.json", "fallback.wsi", "fallback.sdb", "fallback.sdb-wal", "fallback.sdb-shm" })
        {
            string p = Path.Combine(directory, cacheFile);
            if (File.Exists(p)) try { File.Delete(p); } catch { }
        }

        string ntfsSub = Path.Combine(directory, "ntfs");
        foreach (string targetDir in Directory.Exists(ntfsSub) ? new[] { directory, ntfsSub } : new[] { directory })
        {
            foreach (var snapshot in Directory.EnumerateFiles(targetDir, "*.wsi"))
            {
                try { File.Delete(snapshot); } catch { }
                var journal = Path.ChangeExtension(snapshot, ".wal");
                if (File.Exists(journal)) try { File.Delete(journal); } catch { }
            }

            foreach (var manifest in Directory.EnumerateFiles(targetDir, "*.current"))
            {
                try { File.Delete(Path.ChangeExtension(manifest, ".wal")); File.Delete(manifest); } catch { }
            }
            foreach (var mapped in Directory.EnumerateFiles(targetDir, "*.wsm"))
            {
                try { File.Delete(mapped); } catch { }
            }
        }
    });
}
