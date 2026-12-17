using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace STools.Features.Search;

// One row per directory and packed UTF-8 filename blocks. The durable directory queue
// is also the scan checkpoint, so the number of files on a drive never becomes a scan limit.
internal sealed class DirectoryCatalog
{
    private readonly string _file;
    private volatile bool _readable;
    private readonly ReaderWriterLockSlim _fileAccess = new();
    private volatile string[] _covered = [];
    internal bool Covers(string root) => Array.BinarySearch(_covered, root, StringComparer.OrdinalIgnoreCase) >= 0;
    internal long Count { get; private set; }
    internal bool Incomplete { get; private set; }
    private const int BlockSize = 32768;
    private const string Schema = """
        PRAGMA foreign_keys=ON;
        CREATE TABLE IF NOT EXISTS roots(path TEXT PRIMARY KEY COLLATE NOCASE,stamp INTEGER NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS dirs(id INTEGER PRIMARY KEY,path TEXT NOT NULL UNIQUE COLLATE NOCASE,
            root TEXT NOT NULL COLLATE NOCASE, parent INTEGER REFERENCES dirs ON DELETE CASCADE,
            seen INTEGER NOT NULL DEFAULT 0,pending INTEGER NOT NULL DEFAULT 2);
        CREATE INDEX IF NOT EXISTS work ON dirs(pending,id) WHERE pending<>0;
        CREATE INDEX IF NOT EXISTS parents ON dirs(parent);
        CREATE TABLE IF NOT EXISTS blocks(dir INTEGER REFERENCES dirs ON DELETE CASCADE,part INTEGER,
            names BLOB NOT NULL,n INTEGER NOT NULL,PRIMARY KEY(dir,part)) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS totals(n INTEGER NOT NULL);
        INSERT INTO totals SELECT 0 WHERE NOT EXISTS(SELECT 1 FROM totals);
        CREATE TRIGGER IF NOT EXISTS addfiles AFTER INSERT ON blocks BEGIN UPDATE totals SET n=n+new.n; END;
        CREATE TRIGGER IF NOT EXISTS rmfiles AFTER DELETE ON blocks BEGIN UPDATE totals SET n=n-old.n; END;
        CREATE TRIGGER IF NOT EXISTS adddir AFTER INSERT ON dirs BEGIN UPDATE totals SET n=n+1; END;
        CREATE TRIGGER IF NOT EXISTS rmdir AFTER DELETE ON dirs BEGIN UPDATE totals SET n=n-1; END;
        """;

    internal DirectoryCatalog(string directory) => _file = Path.Combine(directory, "fallback.sdb");

    internal void Load()
    {
        var legacy = Path.ChangeExtension(_file, ".wsi");
        if (!File.Exists(_file) && File.Exists(legacy)) ImportLegacy(legacy);
        if (!File.Exists(_file)) return;
        try
        {
            using var db = Writer();
            RefreshCoverage(db);
        }
        catch (DirectoryDatabase.DamagedCatalog)
        {
            _readable = false;
            foreach (string suffix in new[] { "-wal", "-shm", "-journal", "" })
                File.Delete(_file + suffix);
            Incomplete = true;
        }
    }

    private DirectoryDatabase Writer()
    {
        var db = new DirectoryDatabase(_file, true);
        try
        {
            db.Exec("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=256; PRAGMA journal_size_limit=1048576;");
            db.Transaction(() => db.Exec(Schema));
            _readable = true;
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private void Refresh(DirectoryDatabase db)
    {
        Count = db.Scalar("SELECT n FROM totals");
        Incomplete = db.Scalar("SELECT EXISTS(SELECT 1 FROM dirs WHERE pending<>0)") != 0;
    }

    private void RefreshCoverage(DirectoryDatabase db)
    {
        var complete = new List<string>();
        using var query = db.Prepare("SELECT path FROM roots WHERE stamp>0");
        while (query.Step()) complete.Add(query.Text(0));
        complete.Sort(StringComparer.OrdinalIgnoreCase);
        _covered = complete.ToArray();
        Refresh(db);
    }

    internal bool NeedsScan(string root, TimeSpan age)
    {
        if (!File.Exists(_file)) return true;
        using var db = new DirectoryDatabase(_file, false);
        using var q = db.Prepare("SELECT stamp FROM roots WHERE path=?");
        q.Bind(1, root);
        if (!q.Step()) return true;
        var elapsed = DateTime.UtcNow.Ticks - q.Number(0);
        return elapsed < 0 || elapsed >= age.Ticks;
    }

    internal void Prune(List<string> roots)
    {
        if (!File.Exists(_file)) return;
        if (roots.Count == 0)
        {
            _fileAccess.EnterWriteLock();
            try
            {
                using (var db = Writer()) db.Exec("PRAGMA wal_checkpoint(TRUNCATE)");
                _readable = false;
                File.Delete(_file);
                Count = 0;
                Incomplete = false;
                _covered = [];
            }
            finally { _fileAccess.ExitWriteLock(); }
            return;
        }
        using var writer = Writer();
        var stale = new List<string>();
        writer.Transaction(() =>
        {
            using (var q = writer.Prepare("SELECT path FROM roots"))
                while (q.Step()) if (!roots.Any(r => SearchPolicy.Within(q.Text(0), r))) stale.Add(q.Text(0));
            foreach (var root in stale)
            {
                using var dirs = writer.Prepare("DELETE FROM dirs WHERE root=?");
                dirs.Bind(1, root).Run();
                using var stamp = writer.Prepare("DELETE FROM roots WHERE path=?");
                stamp.Bind(1, root).Run();
            }
        });
        if (stale.Count > 0)
        {
            long free = writer.Scalar("PRAGMA freelist_count");
            if (free >= 1024 && free * 3 > writer.Scalar("PRAGMA page_count"))
                writer.Exec("VACUUM");
        }
        RefreshCoverage(writer);
    }

    internal void Scan(List<string> roots, List<string> excludes, CancellationToken token,
        Action pause, Action<long, int> progress)
    {
        if (roots.Count == 0) return;
        using var db = Writer();
        db.Transaction(() =>
        {
            foreach (var root in roots)
            {
                if (excludes.Any(p => SearchPolicy.Within(root, p))) continue;
                using var add = db.Prepare("INSERT OR IGNORE INTO roots(path) VALUES(?)");
                add.Bind(1, root).Run();
                using var start = db.Prepare("INSERT OR IGNORE INTO dirs(path,root) VALUES(?,?)");
                start.Bind(1, root).Bind(2, root).Run();
                using var clean = db.Prepare("UPDATE dirs SET pending=2 WHERE root=? AND pending=3");
                clean.Bind(1, root).Run();
                using var again = db.Prepare("UPDATE dirs SET pending=2 WHERE path=? AND (EXISTS(SELECT 1 FROM roots WHERE path=? AND stamp>0) OR NOT EXISTS(SELECT 1 FROM dirs WHERE root=? AND pending IN (1,2)))");
                again.Bind(1, root).Bind(2, root).Bind(3, root).Run();
                using var mark = db.Prepare("UPDATE roots SET stamp=0 WHERE path=?");
                mark.Bind(1, root).Run();
            }
            using var remove = db.Prepare("DELETE FROM dirs WHERE path=?");
            foreach (var exclusion in excludes) remove.Bind(1, exclusion).Run();
        });
        RefreshCoverage(db);
        Drain(db, excludes, token, pause, progress);
    }

    internal void Changes(IEnumerable<string> paths, List<string> excludes, CancellationToken token)
    {
        if (!File.Exists(_file)) return;
        using var db = Writer();
        db.Transaction(() =>
        {
            db.Exec("""
                CREATE TEMP TABLE touched(id INTEGER PRIMARY KEY);
                CREATE TEMP TRIGGER new_child AFTER INSERT ON main.dirs BEGIN INSERT OR IGNORE INTO touched VALUES(new.id); END;
                """);
            using var queue = db.Prepare("INSERT OR IGNORE INTO touched SELECT id FROM dirs WHERE path=?");
            using var update = db.Prepare("UPDATE dirs SET pending=CASE WHEN pending=2 THEN 2 ELSE 1 END WHERE path=?");
            foreach (var path in paths)
            {
                string parent = Path.GetDirectoryName(path) ?? path;
                queue.Bind(1, parent).Run();
                queue.Bind(1, path).Run();
                update.Bind(1, parent).Run();
                update.Bind(1, path).Run();
            }
        });
        Drain(db, excludes, token, () => { }, (_, _) => { }, touchedOnly: true);
    }

    private void Drain(DirectoryDatabase db, List<string> excludes, CancellationToken token, Action pause, Action<long, int> progress, bool touchedOnly = false)
    {
        int skipped = 0;
        using var scanner = new Scanner(db);
        var batch = new List<(long Id, string Path, string Root, int Work)>(32);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            pause();
            batch.Clear();
            using (var q = db.Prepare(touchedOnly
                ? "SELECT d.id,d.path,d.root,d.pending FROM touched t JOIN dirs d ON d.id=t.id WHERE d.pending IN (1,2) ORDER BY d.id LIMIT 32"
                : "SELECT id,path,root,pending FROM dirs WHERE pending IN (1,2) ORDER BY id LIMIT 32"))
                while (q.Step()) batch.Add((q.Number(0), q.Text(1), q.Text(2), (int)q.Number(3)));
            if (batch.Count == 0) break;
            db.Transaction(() =>
            {
                foreach (var dir in batch)
                {
                    token.ThrowIfCancellationRequested();
                    // A previous parent in the batch may have removed this queued subtree.
                    if (!scanner.Exists(dir.Id)) continue;
                    db.Exec("SAVEPOINT directory");
                    try
                    {
                        scanner.Scan(dir.Id, dir.Path, dir.Root, dir.Work == 2, excludes, token);
                        db.Exec("RELEASE directory");
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException
                            or FileNotFoundException or System.Security.SecurityException or FileEnumerationException)
                    {
                        db.Exec("ROLLBACK TO directory; RELEASE directory");
                        using var miss = db.Prepare("UPDATE dirs SET pending=3 WHERE id=?");
                        miss.Bind(1, dir.Id).Run();
                        skipped++;
                    }
                }
            });
            Refresh(db);
            progress(Count, skipped);
        }
        using var complete = db.Prepare("UPDATE roots SET stamp=? WHERE stamp=0 AND NOT EXISTS(SELECT 1 FROM dirs WHERE dirs.root=roots.path AND pending IN (1,2))");
        complete.Bind(1, DateTime.UtcNow.Ticks).Run();
        RefreshCoverage(db);
    }

    private sealed class FileEnumerationException(Exception inner) : IOException(inner.Message, inner);

    private sealed class Scanner : IDisposable
    {
        private readonly DirectoryDatabase.Query _exists, _dropBlocks, _child, _sweep, _finish, _block;
        private readonly byte[] _buffer = new byte[BlockSize];
        internal Scanner(DirectoryDatabase db)
        {
            _exists = db.Prepare("SELECT 1 FROM dirs WHERE id=?");
            _dropBlocks = db.Prepare("DELETE FROM blocks WHERE dir=?");
            _child = db.Prepare("""
                INSERT INTO dirs(path,root,parent,seen,pending) VALUES(?,?,?,?,2) ON CONFLICT(path) DO UPDATE SET
                root=excluded.root,parent=excluded.parent,seen=excluded.seen,pending=CASE WHEN ? THEN 2 ELSE dirs.pending END
                """);
            _sweep = db.Prepare("DELETE FROM dirs WHERE parent=? AND seen<>?");
            _finish = db.Prepare("UPDATE dirs SET pending=0 WHERE id=?");
            _block = db.Prepare("INSERT INTO blocks(dir,part,names,n) VALUES(?,?,?,?)");
        }
        internal bool Exists(long id)
        {
            _exists.Bind(1, id);
            bool exists = _exists.Step();
            _exists.Reset();
            return exists;
        }

        internal void Scan(long id, string path, string root, bool deep, List<string> excludes, CancellationToken token)
        {
            _dropBlocks.Bind(1, id).Run();
            long seen = DateTime.UtcNow.Ticks;
            int used = 0, count = 0, block = 0;
            void Flush()
            {
                if (count == 0) return;
                _block.Bind(1,id).Bind(2,block++).Bind(3,_buffer,used).Bind(4,count).Run();
                used = count = 0;
            }
            IEnumerator<FileSystemInfo> Open()
            {
                try
                {
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("目录已更改为重解析点。");
                    return new DirectoryInfo(path).EnumerateFileSystemInfos().GetEnumerator();
                }
                catch (IOException ex) { throw new FileEnumerationException(ex); }
            }
            using var entries = Open();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                FileSystemInfo entry;
                FileAttributes attrs;
                try
                {
                    if (!entries.MoveNext()) break;
                    entry = entries.Current;
                }
                catch (IOException e) { throw new FileEnumerationException(e); }
                try { attrs = entry.Attributes; }
                catch (FileNotFoundException) { continue; }
                catch (DirectoryNotFoundException) { continue; }
                catch (IOException e) { throw new FileEnumerationException(e); }
                if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    string child = entry.FullName;
                    if (excludes.Any(p => SearchPolicy.Within(child, p))) continue;
                    _child.Bind(1,child).Bind(2,root).Bind(3,id).Bind(4,seen).Bind(5,deep ? 1 : 0).Run();
                    continue;
                }
                int len = Encoding.UTF8.GetByteCount(entry.Name);
                if (used + len + 2 > _buffer.Length) Flush();
                BinaryPrimitives.WriteUInt16LittleEndian(_buffer.AsSpan(used), checked((ushort)len));
                used += 2 + Encoding.UTF8.GetBytes(entry.Name, _buffer.AsSpan(used + 2));
                count++;
            }
            Flush();
            _sweep.Bind(1,id).Bind(2,seen).Run();
            _finish.Bind(1,id).Run();
        }
        public void Dispose()
        {
            _exists.Dispose(); _dropBlocks.Dispose(); _child.Dispose(); _sweep.Dispose(); _finish.Dispose(); _block.Dispose();
        }
    }

    internal delegate void VisitName(string parent, ReadOnlySpan<char> name, bool folder);

    internal void Visit(List<string> roots, List<string> excludes, bool foldersOnly, CancellationToken token,
        VisitName visit)
    {
        _fileAccess.EnterReadLock();
        try
        {
            if (!_readable || roots is { Count: 0 }) return;
            Visit(roots, excludes, foldersOnly, token, visit, _file);
        }
        finally { _fileAccess.ExitReadLock(); }
    }

    private static void Visit(List<string> roots, List<string> excludes, bool foldersOnly, CancellationToken token,
        VisitName visit, string file)
    {
        using var db = new DirectoryDatabase(file, false);
        var sql = foldersOnly ? "SELECT d.id,d.path,NULL FROM dirs d" :
            "SELECT d.id,d.path,b.names FROM dirs d LEFT JOIN blocks b ON b.dir=d.id ORDER BY d.id,b.part";
        using var q = db.Prepare(sql);
        long previous = -1;
        string parent = "";
        bool allowed = false;
        Span<char> scratch = stackalloc char[256];
        while (q.Step())
        {
            token.ThrowIfCancellationRequested();
            long id = q.Number(0);
            if (id != previous)
            {
                previous = id;
                parent = q.Text(1);
                allowed = (roots == null || roots.Any(r => SearchPolicy.Within(parent,r))) &&
                    !excludes.Any(p => SearchPolicy.Within(parent,p));
                if (allowed)
                    visit(Path.GetDirectoryName(parent) ?? "", Path.GetFileName(parent) is { Length: > 0 } name ? name : parent, true);
            }
            if (!allowed || foldersOnly) continue;
            var blob = q.Blob(2);
            while (!blob.IsEmpty)
            {
                if (blob.Length < 2) throw new InvalidDataException("普通索引中的文件名不完整。");
                int len = BinaryPrimitives.ReadUInt16LittleEndian(blob);
                if (len == 0 || len > blob.Length-2) throw new InvalidDataException("普通索引中的文件名无效。");
                var bytes = blob.Slice(2, len);
                int chars = len <= scratch.Length ? len : Encoding.UTF8.GetCharCount(bytes);
                if (chars <= scratch.Length) visit(parent, scratch[..Encoding.UTF8.GetChars(bytes, scratch)], false);
                else visit(parent, Encoding.UTF8.GetString(bytes), false);
                blob = blob[(2 + len)..];
            }
        }
    }

    private void ImportLegacy(string legacy)
    {
        // The old snapshot is a rebuildable cache. Leave it readable until every name has been imported.
        string staging = _file + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            using (var db = new DirectoryDatabase(staging, true))
            using (var reader = new BinaryReader(File.OpenRead(legacy), Encoding.UTF8))
            {
                if (reader.ReadUInt32() != 0x31424653 || reader.ReadInt32() != 1) return;
                db.Exec(Schema);
                db.Transaction(() => ImportRows(db, reader));
            }
            File.Move(staging, _file, false);
            File.Delete(legacy);
        }
        catch (EndOfStreamException) { }
        catch (InvalidDataException) { }
        catch (ArgumentException) { }
        finally { File.Delete(staging); }
    }

    private static void ImportRows(DirectoryDatabase db, BinaryReader reader)
    {
        _ = reader.ReadBoolean();
        int rootCount = reader.ReadInt32();
        if (rootCount is < 0 or > 4096) throw new InvalidDataException();
        var roots = new List<string>();
        for (int i = 0; i < rootCount; i++)
        {
            string path = reader.ReadString();
            if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException();
            roots.Add(path);
            _ = reader.ReadInt64();
        }
        roots.Sort((a, b) => b.Length.CompareTo(a.Length));
        string RootFor(string path) => roots.Count == 0 ? Path.GetPathRoot(path) : roots.FirstOrDefault(r => SearchPolicy.Within(path, r));
        using var root = db.Prepare("INSERT OR IGNORE INTO roots(path) VALUES(?)");
        using var add = db.Prepare("INSERT OR IGNORE INTO dirs(path,root,pending) VALUES(?,?,0)");
        using var find = db.Prepare("SELECT id FROM dirs WHERE path=?");
        long Add(string path)
        {
            if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) return 0;
            string r = RootFor(path);
            if (r == null) return 0;
            root.Bind(1,r).Run();
            add.Bind(1,path).Bind(2,r).Run();
            find.Bind(1, path);
            if (!find.Step()) throw new InvalidDataException();
            long id = find.Number(0);
            find.Reset();
            return id;
        }
        int dirs = reader.ReadInt32();
        if (dirs is < 0 or > 10_000_000) throw new InvalidDataException();
        db.Exec("CREATE TEMP TABLE legacy_dirs(idx INTEGER PRIMARY KEY,path TEXT)");
        using var old = db.Prepare("INSERT INTO legacy_dirs VALUES(?,?)");
        for (int i = 0; i < dirs; i++)
            old.Bind(1, i).Bind(2, reader.ReadString()).Run();

        int items = reader.ReadInt32();
        if (items is < 0 or > 30_000_000) throw new InvalidDataException();
        using var lookup = db.Prepare("SELECT path FROM legacy_dirs WHERE idx=?");
        using var write = db.Prepare("INSERT INTO blocks VALUES(?,?,?,?)");
        byte[] buffer = new byte[BlockSize];
        int current = int.MinValue, used = 0, entries = 0, part = 0;
        long parentId = 0;
        string parent = "";

        void Flush()
        {
            if (entries > 0 && parentId > 0)
                write.Bind(1, parentId).Bind(2, part++).Bind(3, buffer, used).Bind(4, entries).Run();
            entries = used = 0;
        }

        for (int i = 0; i < items; i++)
        {
            int index = reader.ReadInt32();
            bool folder = reader.ReadBoolean();
            string name = reader.ReadString();
            if (index != current)
            {
                Flush();
                current = index;
                parent = "";
                parentId = 0;
                if (index >= 0)
                {
                    lookup.Bind(1, index);
                    if (!lookup.Step()) throw new InvalidDataException();
                    parent = lookup.Text(0);
                    lookup.Reset();
                    parentId = Add(parent);
                }
            }
            if (index >= 0 && (name.Length == 0 || name.Contains('\\') || name.Contains('/') || name is "." or ".."))
                throw new InvalidDataException();
            if (folder)
            {
                Add(Path.Combine(parent, name));
                continue;
            }
            if (parent.Length == 0)
            {
                Flush();
                parentId = Add(Path.GetDirectoryName(name));
                name = Path.GetFileName(name);
            }
            int length = Encoding.UTF8.GetByteCount(name);
            if (length == 0 || length + 2 > buffer.Length) throw new InvalidDataException();
            if (used + length + 2 > buffer.Length) Flush();
            BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(used), (ushort)length);
            used += 2 + Encoding.UTF8.GetBytes(name, buffer.AsSpan(used + 2));
            entries++;
        }
        Flush();
        if (reader.ReadUInt32() != 0x45424653 || reader.BaseStream.Position != reader.BaseStream.Length)
            throw new InvalidDataException();

        using var links = db.Prepare("SELECT id,path,root FROM dirs");
        using var link = db.Prepare("UPDATE dirs SET parent=(SELECT id FROM dirs WHERE path=?) WHERE id=?");
        while (links.Step())
        {
            string path = links.Text(1);
            if (!path.Equals(links.Text(2), StringComparison.OrdinalIgnoreCase))
                link.Bind(1, Path.GetDirectoryName(path) ?? "").Bind(2, links.Number(0)).Run();
        }
        db.Exec("UPDATE dirs SET pending=2 WHERE path=root");
    }
}
