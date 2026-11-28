using System.Text;
using System.Text.Json;

namespace ChartForge.Core;

public record UsdbSong(string Folder, string Name, bool HasStems)
{
    public override string ToString() => HasStems ? Name + "  ·  stems" : Name;
}

/// <summary>
/// Reads a library downloaded by USDB Syncer (https://github.com/bohning/usdb_syncer). Each song has a
/// "&lt;id&gt;.usdb" JSON file naming its local files. The library is only ever read.
/// </summary>
public static class Usdb
{
    static readonly (string Key, Role Role)[] Resources =
    [
        ("txt", Role.Chart), ("audio", Role.Song), ("vocals", Role.Vocals), ("instrumental", Role.Instrumental),
        ("cover", Role.Cover), ("background", Role.Background), ("video", Role.Video)
    ];

    /// <summary>The files one .usdb entry points at, limited to those present on disk.</summary>
    public static Dictionary<Role, string> Files(string usdbFile)
    {
        var files = new Dictionary<Role, string>();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(usdbFile));
            var folder = Path.GetDirectoryName(Path.GetFullPath(usdbFile))!;
            foreach (var (key, role) in Resources)
                if (doc.RootElement.TryGetProperty(key, out var entry) && entry.ValueKind == JsonValueKind.Object
                    && entry.TryGetProperty("fname", out var name) && name.ValueKind == JsonValueKind.String)
                {
                    // Only plain names: a metadata file must not point outside its own folder.
                    var path = Path.Combine(folder, Path.GetFileName(name.GetString()!));
                    if (File.Exists(path)) files[role] = path;
                }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException) { }
        return files;
    }

    /// <summary>Songs in a library that have both a chart and audio.</summary>
    /// <remarks>shortcut: one song per folder, the Syncer default; shared folders are left out.</remarks>
    public static List<UsdbSong> Scan(string library)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 6 };
        var songs = new List<UsdbSong>();
        foreach (var group in Directory.EnumerateFiles(library, "*.usdb", options)
                     .Where(f => !Path.GetFileName(f).StartsWith('.')).GroupBy(f => Path.GetDirectoryName(f)!))
        {
            if (group.Count() != 1) continue;
            var files = Files(group.First());
            if (!files.TryGetValue(Role.Chart, out var chart) || !files.ContainsKey(Role.Song)) continue;
            var stems = Directory.EnumerateFiles(group.Key).Select(Ingest.Classify).Any(r => r is Role.Vocals or Role.Instrumental);
            songs.Add(new(group.Key, Path.GetFileNameWithoutExtension(chart), stems));
        }
        return [.. songs.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>
    /// Syncer stores its library folder in the registry as a pickled Python path inside a Qt value.
    /// This reads just the path strings out of that pickle; nothing is unpickled.
    /// </summary>
    public static string? LibraryFromSetting(byte[] value)
    {
        // The registry bytes are UTF-16 text in which every character carries one pickle byte.
        var bytes = Encoding.Unicode.GetString(value).Select(c => (byte)c).ToArray();
        var parts = new List<string>();
        bool seenType = false;
        for (int i = 0; i + 1 < bytes.Length; i++)
        {
            if (bytes[i] != 0x8C) continue; // SHORT_BINUNICODE
            int length = bytes[i + 1];
            if (length == 0 || i + 2 + length > bytes.Length) continue;
            var text = Encoding.UTF8.GetString(bytes, i + 2, length);
            if (seenType) parts.Add(text);
            seenType |= text is "WindowsPath" or "PosixPath";
            i += 1 + length;
        }
        if (parts.Count == 0) return null;
        var path = Path.Combine([.. parts]);
        return Path.IsPathFullyQualified(path) ? path : null;
    }
}
