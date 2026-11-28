using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace ChartForge.Core;

/// <summary>Projects and analysis results in SQLite, using the library Windows ships as winsqlite3.dll.</summary>
public sealed class ProjectStore : IDisposable
{
    IntPtr db;

    public static string DataDirectory => Directory.CreateDirectory(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YunYunChartForge")).FullName;

    public ProjectStore(string? file = null)
    {
        Check(sqlite3_open(Utf8(file ?? Path.Combine(DataDirectory, "forge.db")), out db));
        Run("CREATE TABLE IF NOT EXISTS projects(folder TEXT PRIMARY KEY, json TEXT NOT NULL, updated TEXT NOT NULL)");
    }

    public void Save(Project p) =>
        Run("INSERT OR REPLACE INTO projects VALUES(?, ?, datetime('now'))", p.Folder.ToLowerInvariant(), JsonSerializer.Serialize(p));

    public Project? Load(string folder)
    {
        var json = Run("SELECT json FROM projects WHERE folder = ?", Path.GetFullPath(folder).ToLowerInvariant());
        if (json == null) return null;
        try { return JsonSerializer.Deserialize<Project>(json); }
        catch (JsonException) { return null; }
    }

    string? Run(string sql, params string[] args)
    {
        Check(sqlite3_prepare_v2(db, Utf8(sql), -1, out var statement, IntPtr.Zero));
        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                var bytes = Encoding.UTF8.GetBytes(args[i]);
                Check(sqlite3_bind_text(statement, i + 1, bytes, bytes.Length, new IntPtr(-1)));
            }
            var result = sqlite3_step(statement);
            if (result == 100) return Marshal.PtrToStringUTF8(sqlite3_column_text(statement, 0));
            if (result != 101) Check(result);
            return null;
        }
        finally { sqlite3_finalize(statement); }
    }

    void Check(int code)
    {
        if (code != 0) throw new IOException($"project database error {code}: {Marshal.PtrToStringUTF8(sqlite3_errmsg(db))}");
    }

    static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s + "\0");

    public void Dispose()
    {
        if (db != IntPtr.Zero) sqlite3_close(db);
        db = IntPtr.Zero;
    }

    const string Dll = "winsqlite3";
    [DllImport(Dll)] static extern int sqlite3_open(byte[] file, out IntPtr db);
    [DllImport(Dll)] static extern int sqlite3_close(IntPtr db);
    [DllImport(Dll)] static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int n, out IntPtr statement, IntPtr tail);
    [DllImport(Dll)] static extern int sqlite3_bind_text(IntPtr statement, int index, byte[] text, int n, IntPtr destructor);
    [DllImport(Dll)] static extern int sqlite3_step(IntPtr statement);
    [DllImport(Dll)] static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
    [DllImport(Dll)] static extern int sqlite3_finalize(IntPtr statement);
    [DllImport(Dll)] static extern IntPtr sqlite3_errmsg(IntPtr db);
}
