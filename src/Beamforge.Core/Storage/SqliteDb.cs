using System.Runtime.InteropServices;
using System.Text;

namespace Beamforge.Core.Storage;

/// <summary>
/// Thread-safe, strictly parameterized SQLite wrapper over Windows built-in winsqlite3.dll.
/// </summary>
public sealed class SqliteDb : IDisposable
{
    private const int SQLITE_OK = 0;
    private const int SQLITE_ROW = 100;
    private const int SQLITE_DONE = 101;
    private const int SQLITE_OPEN_READWRITE = 0x00000002;
    private const int SQLITE_OPEN_CREATE = 0x00000004;
    private const int SQLITE_OPEN_FULLMUTEX = 0x00010000;
    private static readonly IntPtr SQLITE_TRANSIENT = new(-1);

    private const int SQLITE_INTEGER = 1;
    private const int SQLITE_FLOAT = 2;
    private const int SQLITE_TEXT = 3;
    private const int SQLITE_NULL = 5;

    private IntPtr _db;
    private readonly object _sync = new();

    public string DatabasePath { get; }

    public SqliteDb(string databasePath)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        var dir = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var rc = sqlite3_open_v2(
            DatabasePath,
            out _db,
            SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_FULLMUTEX,
            IntPtr.Zero);

        if (rc != SQLITE_OK || _db == IntPtr.Zero)
        {
            var err = _db != IntPtr.Zero ? GetLastError() : $"rc={rc}";
            if (_db != IntPtr.Zero) sqlite3_close_v2(_db);
            _db = IntPtr.Zero;
            throw new InvalidOperationException($"Failed to open SQLite database '{DatabasePath}': {err}");
        }

        sqlite3_busy_timeout(_db, 5000);
        ExecuteNonQuery("PRAGMA foreign_keys = ON;");
        ExecuteNonQuery("PRAGMA journal_mode = WAL;");
    }

    public int ExecuteNonQuery(string sql, params (string Name, object? Value)[] parameters)
    {
        lock (_sync)
        {
            if (parameters.Length == 0)
            {
                var rc = sqlite3_exec(_db, sql, IntPtr.Zero, IntPtr.Zero, out var errPtr);
                if (rc != SQLITE_OK)
                {
                    var err = errPtr != IntPtr.Zero ? Marshal.PtrToStringUTF8(errPtr) : GetLastError();
                    if (errPtr != IntPtr.Zero) sqlite3_free(errPtr);
                    throw new InvalidOperationException($"SQLite exec error ({rc}): {err}\nSQL: {sql}");
                }
                return sqlite3_changes(_db);
            }

            using var stmt = Prepare(sql, parameters);
            var stepRc = sqlite3_step(stmt.Handle);
            if (stepRc != SQLITE_DONE && stepRc != SQLITE_ROW)
                throw new InvalidOperationException($"SQLite step error ({stepRc}): {GetLastError()}\nSQL: {sql}");
            return sqlite3_changes(_db);
        }
    }

    public List<Dictionary<string, object?>> Query(string sql, params (string Name, object? Value)[] parameters)
    {
        lock (_sync)
        {
            var rows = new List<Dictionary<string, object?>>();
            using var stmt = Prepare(sql, parameters);
            var colCount = sqlite3_column_count(stmt.Handle);
            var colNames = new string[colCount];
            for (int i = 0; i < colCount; i++)
            {
                colNames[i] = Marshal.PtrToStringUTF8(sqlite3_column_name(stmt.Handle, i)) ?? $"col_{i}";
            }

            while (true)
            {
                var rc = sqlite3_step(stmt.Handle);
                if (rc == SQLITE_DONE) break;
                if (rc != SQLITE_ROW)
                    throw new InvalidOperationException($"SQLite query error ({rc}): {GetLastError()}\nSQL: {sql}");

                var row = new Dictionary<string, object?>(colCount, StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < colCount; i++)
                {
                    var type = sqlite3_column_type(stmt.Handle, i);
                    row[colNames[i]] = type switch
                    {
                        SQLITE_NULL => null,
                        SQLITE_INTEGER => sqlite3_column_int64(stmt.Handle, i),
                        SQLITE_FLOAT => sqlite3_column_double(stmt.Handle, i),
                        SQLITE_TEXT => Marshal.PtrToStringUTF8(sqlite3_column_text(stmt.Handle, i)),
                        _ => Marshal.PtrToStringUTF8(sqlite3_column_text(stmt.Handle, i))
                    };
                }
                rows.Add(row);
            }
            return rows;
        }
    }

    public T? Scalar<T>(string sql, params (string Name, object? Value)[] parameters)
    {
        var rows = Query(sql, parameters);
        if (rows.Count == 0 || rows[0].Count == 0) return default;
        var val = rows[0].Values.First();
        if (val is null) return default;
        return (T)Convert.ChangeType(val, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
    }

    public void RunInTransaction(Action action)
    {
        lock (_sync)
        {
            ExecuteNonQuery("BEGIN IMMEDIATE;");
            try
            {
                action();
                ExecuteNonQuery("COMMIT;");
            }
            catch
            {
                try { ExecuteNonQuery("ROLLBACK;"); } catch { }
                throw;
            }
        }
    }

    private PreparedStatement Prepare(string sql, (string Name, object? Value)[] parameters)
    {
        var utf8 = Encoding.UTF8.GetBytes(sql);
        var rc = sqlite3_prepare_v2(_db, utf8, utf8.Length, out var stmt, IntPtr.Zero);
        if (rc != SQLITE_OK || stmt == IntPtr.Zero)
            throw new InvalidOperationException($"SQLite prepare error ({rc}): {GetLastError()}\nSQL: {sql}");

        var wrapper = new PreparedStatement(stmt);
        try
        {
            foreach (var (name, value) in parameters)
            {
                var paramName = name.StartsWith('@') || name.StartsWith(':') ? name : "@" + name;
                var idx = sqlite3_bind_parameter_index(stmt, paramName);
                if (idx == 0)
                    throw new ArgumentException($"SQL parameter '{paramName}' not found in statement.");

                var bindRc = value switch
                {
                    null => sqlite3_bind_null(stmt, idx),
                    int iv => sqlite3_bind_int64(stmt, idx, iv),
                    long lv => sqlite3_bind_int64(stmt, idx, lv),
                    bool bv => sqlite3_bind_int64(stmt, idx, bv ? 1L : 0L),
                    double dv => sqlite3_bind_double(stmt, idx, dv),
                    float fv => sqlite3_bind_double(stmt, idx, fv),
                    decimal dec => sqlite3_bind_double(stmt, idx, (double)dec),
                    _ => BindText(stmt, idx, value.ToString() ?? "")
                };

                if (bindRc != SQLITE_OK)
                    throw new InvalidOperationException($"SQLite bind error ({bindRc}) for {paramName}: {GetLastError()}");
            }
            return wrapper;
        }
        catch
        {
            wrapper.Dispose();
            throw;
        }
    }

    private static int BindText(IntPtr stmt, int idx, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return sqlite3_bind_text(stmt, idx, bytes, bytes.Length, SQLITE_TRANSIENT);
    }

    private string GetLastError() =>
        _db == IntPtr.Zero ? "Database closed" : Marshal.PtrToStringUTF8(sqlite3_errmsg(_db)) ?? "Unknown SQLite error";

    public void Dispose()
    {
        lock (_sync)
        {
            if (_db != IntPtr.Zero)
            {
                sqlite3_close_v2(_db);
                _db = IntPtr.Zero;
            }
        }
    }

    private sealed class PreparedStatement(IntPtr handle) : IDisposable
    {
        public IntPtr Handle { get; private set; } = handle;
        public void Dispose()
        {
            if (Handle != IntPtr.Zero)
            {
                sqlite3_finalize(Handle);
                Handle = IntPtr.Zero;
            }
        }
    }

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern int sqlite3_open_v2(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string filename,
        out IntPtr ppDb,
        int flags,
        IntPtr zVfs);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close_v2(IntPtr db);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_busy_timeout(IntPtr db, int ms);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_changes(IntPtr db);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_errmsg(IntPtr db);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void sqlite3_free(IntPtr ptr);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_exec(
        IntPtr db,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        IntPtr callback,
        IntPtr arg,
        out IntPtr errmsg);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_prepare_v2(
        IntPtr db,
        byte[] zSql,
        int nByte,
        out IntPtr ppStmt,
        IntPtr pzTail);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_bind_parameter_index(
        IntPtr stmt,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string zName);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_bind_null(IntPtr stmt, int idx);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_bind_int64(IntPtr stmt, int idx, long value);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_bind_double(IntPtr stmt, int idx, double value);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_bind_text(IntPtr stmt, int idx, byte[] value, int nBytes, IntPtr destructor);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_step(IntPtr stmt);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_finalize(IntPtr stmt);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_column_count(IntPtr stmt);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_column_name(IntPtr stmt, int iCol);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_column_type(IntPtr stmt, int iCol);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern long sqlite3_column_int64(IntPtr stmt, int iCol);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern double sqlite3_column_double(IntPtr stmt, int iCol);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_column_text(IntPtr stmt, int iCol);
}
