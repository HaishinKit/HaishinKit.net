using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Streaming;

internal sealed class SqliteDatabase : SafeHandleZeroOrMinusOneIsInvalid
{
    private SqliteDatabase() : base(ownsHandle: true)
    {
    }

    internal static SqliteDatabase Open(string path, bool readOnly = false)
    {
        const int read = 1;
        const int readWrite = 2;
        int result = sqlite3_open_v2(path, out var database, readOnly ? read : readWrite, IntPtr.Zero);
        if (result == 0)
            return database;

        using (database)
            throw database.GetError(result);
    }

    internal void Execute(string sql)
    {
        int result = sqlite3_exec(this, sql, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (result != 0)
            throw GetError(result);
    }

    internal List<T> Query<T>(string sql, Func<SqliteStatement, T> read) =>
        EnumerateRows(sql, read).ToList();

    internal IEnumerable<T> EnumerateRows<T>(string sql, Func<SqliteStatement, T> read,
        CancellationToken cancellation = default)
    {
        const int row = 100;
        const int done = 101;
        cancellation.ThrowIfCancellationRequested();
        int result = sqlite3_prepare_v2(this, sql, -1, out var statement, IntPtr.Zero);
        using (statement)
        {
            if (result != 0)
                throw GetError(result);

            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                result = sqlite3_step(statement);
                if (result == done)
                    yield break;
                if (result != row)
                    throw GetError(result);
                yield return read(statement);
            }
        }
    }

    internal void BackupTo(SqliteDatabase destination, CancellationToken cancellation)
    {
        const int done = 101;
        cancellation.ThrowIfCancellationRequested();
        IntPtr backup = sqlite3_backup_init(destination, "main", this, "main");
        if (backup == IntPtr.Zero)
            throw destination.GetError(sqlite3_errcode(destination));

        try
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                int result = sqlite3_backup_step(backup, 64);
                if (result == done)
                    return;
                if (result != 0)
                    throw destination.GetError(result);
            }
        }
        finally
        {
            sqlite3_backup_finish(backup);
        }
    }

    internal void EnableWriteAheadLogging()
    {
        bool enabled = false;
        int result = sqlite3_exec(this, "PRAGMA journal_mode = WAL;", (_, columns, values, _) =>
        {
            enabled = columns == 1 && Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(values)) == "wal";
            return 0;
        }, IntPtr.Zero, IntPtr.Zero);
        if (result != 0)
            throw GetError(result);
        if (!enabled)
            throw new IOException("SQLite could not enable WAL for live recording.");
    }

    internal void CheckpointStagingWal()
    {
        bool checkpointed = false;
        int result = sqlite3_exec(this, "PRAGMA wal_checkpoint(TRUNCATE);", (_, columns, values, _) =>
        {
            checkpointed = columns == 3 && Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(values)) == "0";
            return 0;
        }, IntPtr.Zero, IntPtr.Zero);
        if (result != 0)
            throw GetError(result);
        if (!checkpointed)
            throw new IOException("SQLite could not checkpoint the staging database before publication.");
    }

    private IOException GetError(int result)
    {
        string? message = IsInvalid ? null : Marshal.PtrToStringUTF8(sqlite3_errmsg(this));
        return new IOException($"SQLite operation failed ({result}): {message}");
    }

    protected override bool ReleaseHandle() => sqlite3_close(handle) == 0;

    [DllImport(NativeLibraryNames.Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        out SqliteDatabase database, int flags, IntPtr vfs);

    [DllImport(NativeLibraryNames.Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_exec(SqliteDatabase database,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr context, IntPtr error);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SqliteRowCallback(IntPtr context, int columns, IntPtr values, IntPtr names);

    [DllImport(NativeLibraryNames.Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_exec(SqliteDatabase database,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, SqliteRowCallback callback, IntPtr context, IntPtr error);

    [DllImport(NativeLibraryNames.Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr sqlite3_errmsg(SqliteDatabase database);

    [DllImport(NativeLibraryNames.Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_close(IntPtr database);

    [DllImport(NativeLibraryNames.Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_prepare_v2(SqliteDatabase database,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int bytes, out SqliteStatement statement, IntPtr tail);

    [DllImport(NativeLibraryNames.Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_step(SqliteStatement statement);

    [DllImport(NativeLibraryNames.Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr sqlite3_backup_init(SqliteDatabase destination,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destinationName, SqliteDatabase source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sourceName);

    [DllImport(NativeLibraryNames.Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_backup_step(IntPtr backup, int pages);

    [DllImport(NativeLibraryNames.Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_backup_finish(IntPtr backup);

    [DllImport(NativeLibraryNames.Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_errcode(SqliteDatabase database);
}

internal sealed class SqliteStatement : SafeHandleZeroOrMinusOneIsInvalid
{
    private SqliteStatement() : base(ownsHandle: true)
    {
    }

    internal string? GetText(int column)
    {
        IntPtr address = sqlite3_column_text(this, column);
        return address == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(address, sqlite3_column_bytes(this, column));
    }

    internal string RequireText(int column) =>
        GetText(column) ?? throw new InvalidDataException("A required SQLite field is missing.");

    internal long GetInt64(int column) => sqlite3_column_int64(this, column);
    internal double GetDouble(int column) => sqlite3_column_double(this, column);

    // sqlite3_finalize always releases the statement, even when it reports a prior evaluation error.
    protected override bool ReleaseHandle()
    {
        sqlite3_finalize(handle);
        return true;
    }

    [DllImport(NativeLibraryNames.Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_finalize(IntPtr statement);

    [DllImport(NativeLibraryNames.Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr sqlite3_column_text(SqliteStatement statement, int column);

    [DllImport(NativeLibraryNames.Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int sqlite3_column_bytes(SqliteStatement statement, int column);

    [DllImport(NativeLibraryNames.Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern long sqlite3_column_int64(SqliteStatement statement, int column);

    [DllImport(NativeLibraryNames.Sqlite, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern double sqlite3_column_double(SqliteStatement statement, int column);
}
