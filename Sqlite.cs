using System.Reflection;
using System.Runtime.InteropServices;

namespace TokenAccountant;

internal sealed class Sqlite : IDisposable
{
    private const string Library = "token-accountant-sqlite";
    private const int Row = 100;
    private const int Done = 101;
    private nint database;

    static Sqlite()
    {
        NativeLibrary.SetDllImportResolver(typeof(Sqlite).Assembly, Resolve);
    }

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != Library) return IntPtr.Zero;
        var system = OperatingSystem.IsWindows() ? "winsqlite3.dll" : OperatingSystem.IsMacOS() ? "libsqlite3.dylib" : "libsqlite3.so.0";
        return NativeLibrary.Load(system, assembly, searchPath);
    }

    internal Sqlite(string path, bool readOnly = false)
    {
        const int uri = 0x40;
        int result = Open(path, out database, (readOnly ? 1 : 6) | uri, IntPtr.Zero);
        if (result != 0)
        {
            var error = Error(result);
            Dispose();
            throw error;
        }
        BusyTimeout(database, 3000);
    }

    internal IEnumerable<T> Query<T>(string sql, Func<Statement, T> read, params object?[] parameters)
    {
        using var statement = Prepare(sql, parameters);
        int result;
        while ((result = Step(statement.Handle)) == Row) yield return read(statement);
        if (result != Done) throw Error(result);
    }

    internal void Execute(string sql, params object?[] parameters)
    {
        foreach (var _ in Query(sql, _ => 0, parameters)) { }
    }

    private Statement Prepare(string sql, object?[] parameters)
    {
        var result = Prepare(database, sql, -1, out var handle, IntPtr.Zero);
        if (result != 0) throw Error(result);
        var statement = new Statement(handle);
        try
        {
            for (var i = 0; i < parameters.Length; i++)
            {
                result = parameters[i] switch
                {
                    null => BindNull(handle, i + 1),
                    int number => BindInt(handle, i + 1, number),
                    long number => BindInt(handle, i + 1, number),
                    string text => BindText(handle, i + 1, text, -1, new IntPtr(-1)),
                    _ => throw new ArgumentException("Unsupported SQLite parameter.")
                };
                if (result != 0) throw Error(result);
            }
            return statement;
        }
        catch
        {
            statement.Dispose();
            throw;
        }
    }

    private SqliteException Error(int code) => new(code, database == 0 ? "SQLite could not open the database." :
        Marshal.PtrToStringUTF8(ErrorMessage(database)) ?? "SQLite operation failed.");

    public void Dispose()
    {
        if (database == 0) return;
        Close(database);
        database = 0;
    }

    internal sealed class Statement(nint handle) : IDisposable
    {
        internal nint Handle { get; } = handle;
        internal string Text(int index) => Marshal.PtrToStringUTF8(ColumnText(Handle, index)) ?? "";
        internal long Integer(int index) => ColumnInt(Handle, index);
        internal byte[] Blob(int index)
        {
            var size = ColumnBytes(Handle, index);
            if (size <= 0) return [];
            var buffer = new byte[size];
            Marshal.Copy(ColumnBlob(Handle, index), buffer, 0, size);
            return buffer;
        }
        public void Dispose() => FinalizeStatement(Handle);
    }

    [DllImport(Library, EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out nint db, int flags, nint vfs);
    [DllImport(Library, EntryPoint = "sqlite3_busy_timeout", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BusyTimeout(nint db, int milliseconds);
    [DllImport(Library, EntryPoint = "sqlite3_errmsg", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint ErrorMessage(nint db);
    [DllImport(Library, EntryPoint = "sqlite3_close", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Close(nint db);
    [DllImport(Library, EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Prepare(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int length, out nint statement, nint tail);
    [DllImport(Library, EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Step(nint statement);
    [DllImport(Library, EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FinalizeStatement(nint statement);
    [DllImport(Library, EntryPoint = "sqlite3_bind_null", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BindNull(nint statement, int index);
    [DllImport(Library, EntryPoint = "sqlite3_bind_int64", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BindInt(nint statement, int index, long value);
    [DllImport(Library, EntryPoint = "sqlite3_bind_text", CallingConvention = CallingConvention.Cdecl)]
    private static extern int BindText(nint statement, int index, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int count, nint destructor);
    [DllImport(Library, EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint ColumnText(nint statement, int index);
    [DllImport(Library, EntryPoint = "sqlite3_column_int64", CallingConvention = CallingConvention.Cdecl)]
    private static extern long ColumnInt(nint statement, int index);
    [DllImport(Library, EntryPoint = "sqlite3_column_blob", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint ColumnBlob(nint statement, int index);
    [DllImport(Library, EntryPoint = "sqlite3_column_bytes", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ColumnBytes(nint statement, int index);
}

internal sealed class SqliteException(int code, string message) : Exception(message)
{
    internal int Code { get; } = code;
}
