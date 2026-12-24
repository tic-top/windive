using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal sealed class LedgerSQLite : IDisposable
{
    const string Library = "winsqlite3.dll";
    const int Ok = 0, Row = 100, Done = 101, Blob = 4;
    const int ReadWrite = 2, Create = 4, FullMutex = 0x10000, LimitLength = 0;
    readonly Connection handle;

    sealed class Connection : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal Connection(IntPtr pointer) : base(true) => SetHandle(pointer);
        protected override bool ReleaseHandle() => sqlite3_close(handle) == Ok;
    }

    internal LedgerSQLite(string path)
    {
        int result = sqlite3_open_v2(Path.GetFullPath(path), out IntPtr opened, ReadWrite | Create | FullMutex, IntPtr.Zero);
        handle = new Connection(opened);
        try
        {
            Check(result);
            Check(sqlite3_busy_timeout(handle, 5000));
            sqlite3_limit(handle, LimitLength, 50 * 1024 * 1024);
        }
        catch { handle.Dispose(); throw; }
    }

    public void Dispose() => handle.Dispose();

    internal void Execute(string sql) => Check(sqlite3_exec(handle, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero));

    internal int Integer(string sql) => Statement(sql, stmt =>
    {
        Check(sqlite3_step(stmt), Row);
        return sqlite3_column_int(stmt, 0);
    });

    internal void OpenAccount(byte[] account, LedgerCipher cipher, LedgerFormat format)
    {
        int id = Integer("PRAGMA application_id");
        int version = Integer("PRAGMA user_version");
        byte[] slot = format.MarkerSlot;
        if (id == 0 && version == 0 && Integer("SELECT count(*) FROM sqlite_master") == 0)
        {
            Execute(format.InitializeSQL);
            Put(cipher.Seal(account, format.MarkerAAD), slot, format.WriteSQL);
            return;
        }
        if (id != format.ApplicationId || version != format.UserVersion || Get(slot, format.ReadSQL) is not { } marker)
            throw new LedgerStorageException("format");
        if (!cipher.Open(marker, format.MarkerAAD).AsSpan().SequenceEqual(account))
            throw new LedgerStorageException("authentication");
    }

    internal byte[]? Get(byte[] slot, string sql) => Statement<byte[]?>(sql, stmt =>
    {
        Bind(stmt, 1, slot);
        int result = sqlite3_step(stmt);
        if (result == Done) return null;
        Check(result, Row);
        return Column(stmt, 0);
    });

    internal List<(byte[] Slot, byte[] Sealed)> List(string sql) => Statement(sql, stmt =>
    {
        var rows = new List<(byte[], byte[])>();
        while (true)
        {
            int result = sqlite3_step(stmt);
            if (result == Done) return rows;
            Check(result, Row);
            rows.Add((Column(stmt, 0), Column(stmt, 1)));
        }
    });

    internal void Delete(byte[] slot, string sql) =>
        Statement(sql, stmt =>
        {
            Bind(stmt, 1, slot);
            Check(sqlite3_step(stmt), Done);
            return true;
        });

    static byte[] Column(IntPtr stmt, int column)
    {
        if (sqlite3_column_type(stmt, column) != Blob) throw new LedgerStorageException("format");
        var pointer = sqlite3_column_blob(stmt, column);
        if (pointer == IntPtr.Zero) throw new LedgerStorageException("format");
        var bytes = new byte[sqlite3_column_bytes(stmt, column)];
        Marshal.Copy(pointer, bytes, 0, bytes.Length);
        return bytes;
    }

    internal void Put(byte[] sealedBytes, byte[] slot, string sql) =>
        Statement(sql, stmt =>
        {
            Bind(stmt, 1, slot);
            Bind(stmt, 2, sealedBytes);
            Check(sqlite3_step(stmt), Done);
            return true;
        });

    T Statement<T>(string sql, Func<IntPtr, T> perform)
    {
        Check(sqlite3_prepare_v2(handle, sql, -1, out IntPtr stmt, IntPtr.Zero));
        if (stmt == IntPtr.Zero) throw new LedgerStorageException("format");
        try { return perform(stmt); }
        finally { sqlite3_finalize(stmt); }
    }

    static void Bind(IntPtr stmt, int index, byte[] bytes) =>
        Check(sqlite3_bind_blob(stmt, index, bytes, bytes.Length, new IntPtr(-1)));

    static void Check(int result, int expected = Ok)
    {
        if (result != expected) throw new LedgerStorageException("sqlite", result);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr db, int flags, IntPtr vfs);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_close(IntPtr db);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_busy_timeout(Connection db, int milliseconds);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_limit(Connection db, int id, int value);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_exec(Connection db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr data, IntPtr error);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_prepare_v2(Connection db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int length, out IntPtr stmt, IntPtr tail);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_finalize(IntPtr stmt);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_step(IntPtr stmt);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_bind_blob(IntPtr stmt, int index, byte[] value, int length, IntPtr destructor);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_column_type(IntPtr stmt, int column);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr sqlite3_column_blob(IntPtr stmt, int column);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_column_bytes(IntPtr stmt, int column);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    static extern int sqlite3_column_int(IntPtr stmt, int column);
}
