using System;
using System.IO;
using System.Runtime.InteropServices;

namespace STools.Features.Search;

// The Windows inbox SQLite library pages directory-sized blocks. No database engine is shipped with STools.
internal sealed class DirectoryDatabase : IDisposable
{
    private IntPtr _db;
    internal DirectoryDatabase(string path, bool write)
    {
        int code = sqlite3_open_v2(path, out _db, write ? 6 : 1, IntPtr.Zero);
        try
        {
            Check(code);
            Check(sqlite3_busy_timeout(_db, 5000));
            Exec("PRAGMA cache_size=-768; PRAGMA foreign_keys=ON;");
        }
        catch { Dispose(); throw; }
    }

    internal void Exec(string sql) => Check(sqlite3_exec(_db, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));
    internal Query Prepare(string sql) => new(this, sql);
    internal long Scalar(string sql)
    {
        using var query = Prepare(sql);
        return query.Step() ? query.Number(0) : 0;
    }

    internal void Transaction(Action body)
    {
        Exec("BEGIN IMMEDIATE");
        try { body(); Exec("COMMIT"); }
        catch { Exec("ROLLBACK"); throw; }
    }

    internal sealed class DamagedCatalog(string message) : IOException(message);

    private void Check(int code)
    {
        if (code == 0) return;
        string message = "普通索引数据库：" + (_db == IntPtr.Zero ? code.ToString() : Marshal.PtrToStringUTF8(sqlite3_errmsg(_db)));
        if ((code & 255) is 11 or 26) throw new DamagedCatalog(message);
        throw new IOException(message);
    }

    public void Dispose()
    {
        if (_db == IntPtr.Zero) return;
        sqlite3_close_v2(_db);
        _db = IntPtr.Zero;
    }

    internal sealed class Query : IDisposable
    {
        private readonly DirectoryDatabase _owner;
        private IntPtr _stmt;

        internal Query(DirectoryDatabase owner, string sql)
        {
            _owner = owner;
            owner.Check(sqlite3_prepare_v2(owner._db, sql, -1, out _stmt, IntPtr.Zero));
        }
        internal Query Bind(int index, string value)
        {
            _owner.Check(sqlite3_bind_text(_stmt, index, value, -1, new IntPtr(-1)));
            return this;
        }
        internal Query Bind(int index, long value)
        {
            _owner.Check(sqlite3_bind_int64(_stmt, index, value));
            return this;
        }
        internal Query Bind(int index, byte[] value, int length)
        {
            _owner.Check(sqlite3_bind_blob(_stmt, index, value, length, new IntPtr(-1)));
            return this;
        }
        internal bool Step()
        {
            int rc = sqlite3_step(_stmt);
            if (rc == 100) return true;
            if (rc != 101) _owner.Check(rc);
            return false;
        }
        internal void Run() { Step(); Reset(); }
        internal void Reset() { _owner.Check(sqlite3_reset(_stmt)); _owner.Check(sqlite3_clear_bindings(_stmt)); }
        internal long Number(int i) => sqlite3_column_int64(_stmt, i);
        internal string Text(int i) => Marshal.PtrToStringUTF8(sqlite3_column_text(_stmt, i)) ?? "";
        // Valid until the statement is stepped, reset or disposed.
        internal unsafe ReadOnlySpan<byte> Blob(int i) =>
            new((void*)sqlite3_column_blob(_stmt, i), sqlite3_column_bytes(_stmt, i));
        public void Dispose()
        {
            if (_stmt != IntPtr.Zero) { sqlite3_finalize(_stmt); _stmt = IntPtr.Zero; }
        }
    }

    private const string Library = "winsqlite3.dll";
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr data, IntPtr error);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_errmsg(IntPtr db);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_prepare_v2(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int len, out IntPtr statement, IntPtr tail);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_text(IntPtr statement, int index, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int len, IntPtr destructor);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_int64(IntPtr statement, int index, long value);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_blob(IntPtr statement, int index, byte[] value, int len, IntPtr destructor);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_step(IntPtr statement);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_reset(IntPtr statement);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_clear_bindings(IntPtr statement);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern long sqlite3_column_int64(IntPtr statement, int index);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_column_text(IntPtr statement, int index);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_column_blob(IntPtr statement, int index);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_bytes(IntPtr statement, int index);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_busy_timeout(IntPtr db, int milliseconds);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_finalize(IntPtr statement);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close_v2(IntPtr db);
}
