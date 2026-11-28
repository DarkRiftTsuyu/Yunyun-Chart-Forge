using System.Security.Cryptography;
using System.Text.Json;

namespace ChartForge.Core;

public static class Ingest
{
    static readonly string[] AudioExt = [".mp3", ".m4a", ".wav", ".flac", ".ogg", ".opus", ".aac"];
    static readonly string[] ImageExt = [".jpg", ".jpeg", ".png"];
    static readonly string[] VideoExt = [".mp4", ".mkv", ".webm", ".avi", ".mov"];

    public static Project Import(string folder)
    {
        folder = Path.GetFullPath(folder);
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(folder);
        var p = new Project { Folder = folder };
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 4 };
        foreach (var path in Directory.EnumerateFiles(folder, "*", options).Order(StringComparer.OrdinalIgnoreCase))
            p.Assets.Add(new Asset { Path = path, Role = Classify(path) });

        // USDB Syncer records exactly which downloaded file is which.
        var synced = p.Assets.Where(a => a.Path.EndsWith(".usdb", StringComparison.OrdinalIgnoreCase)).ToList();
        if (synced.Count == 1)
            foreach (var (role, path) in Usdb.Files(synced[0].Path))
                if (p.Assets.Any(a => a.Path == path)) Assign(p, path, role);

        // The chart's own file references beat filename guessing.
        var chartPath = Pick(p, Role.Chart, a => NameScore(a, folder));
        if (chartPath != null)
        {
            var headers = UltraStar.ParseFile(chartPath).Headers;
            foreach (var (tag, role) in new[] { ("MP3", Role.Song), ("AUDIO", Role.Song), ("VOCALS", Role.Vocals), ("INSTRUMENTAL", Role.Instrumental),
                         ("COVER", Role.Cover), ("BACKGROUND", Role.Background), ("VIDEO", Role.Video) })
            {
                if (!headers.TryGetValue(tag, out var name) || name.Length == 0) continue;
                var hit = p.Assets.FirstOrDefault(a => Path.GetFileName(a.Path).Equals(Path.GetFileName(name), StringComparison.OrdinalIgnoreCase));
                if (hit != null) Assign(p, hit.Path, role);
                else p.Issues.Add(new(Severity.Warning, $"chart references #{tag} '{name}' which is not in the folder"));
            }
        }
        foreach (var role in new[] { Role.Song, Role.Vocals, Role.Instrumental, Role.Cover, Role.Background, Role.Video, Role.Lyrics, Role.Metadata })
            Pick(p, role, a => NameScore(a, folder));
        if (p.PathOf(Role.Cover) == null && p.PathOf(Role.Background) is { } bg) Assign(p, bg, Role.Cover);

        Load(p);
        return p;
    }

    public static Role Classify(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        bool Has(params string[] words) => words.Any(name.Contains);
        if (AudioExt.Contains(ext))
            return Has("instrumental", "karaoke", "no_vocals", "no vocals", "off vocal", "offvocal", "accompaniment", "[instr]") ? Role.Instrumental
                : Has("vocals", "[voc]", "acapella", "a cappella", "vox") ? Role.Vocals : Role.Song;
        if (ImageExt.Contains(ext)) return Has("[bg]", "background", "backdrop") ? Role.Background : Role.Cover;
        if (VideoExt.Contains(ext)) return Role.Video;
        if (ext == ".lrc") return Role.Lyrics;
        if (ext == ".json") return Role.Metadata;
        if (ext == ".txt")
            try { return UltraStar.ReadText(path).Contains("#BPM", StringComparison.OrdinalIgnoreCase) ? Role.Chart : Role.Ignored; }
            catch (IOException) { return Role.Ignored; }
        return Role.Ignored;
    }

    /// <summary>Manual or automatic assignment. Each role has one file; the previous holder is released.</summary>
    public static void Assign(Project p, string path, Role role)
    {
        var target = p.Assets.First(a => a.Path == path);
        if (role != Role.Ignored)
            foreach (var other in p.Assets.Where(a => a.Role == role && a != target)) other.Role = Role.Ignored;
        target.Role = role;
    }

    static int NameScore(Asset a, string folder)
    {
        var name = Path.GetFileNameWithoutExtension(a.Path);
        var score = Path.GetDirectoryName(a.Path) == folder ? 10 : 0;
        if (name.Equals(Path.GetFileName(folder), StringComparison.OrdinalIgnoreCase)) score += 5;
        if (name.Contains("[CO]") || name.Contains("cover", StringComparison.OrdinalIgnoreCase)) score += 3;
        if (a.Role == Role.Metadata && Path.GetFileName(a.Path).Equals("song.json", StringComparison.OrdinalIgnoreCase)) score += 3;
        return score;
    }

    static string? Pick(Project p, Role role, Func<Asset, int> score)
    {
        var found = p.Assets.Where(a => a.Role == role).OrderByDescending(score).ThenByDescending(a => new FileInfo(a.Path).Length).ToList();
        if (found.Count == 0) return null;
        if (found.Count > 1)
        {
            var identical = found.Skip(1).Any(a => SameContent(a.Path, found[0].Path));
            p.Issues.Add(new(Severity.Warning, $"{found.Count} files could be the {role}{(identical ? " (including identical duplicates)" : "")}; using '{Path.GetFileName(found[0].Path)}'. Reassign if wrong."));
        }
        Assign(p, found[0].Path, role);
        return found[0].Path;
    }

    static bool SameContent(string a, string b)
    {
        if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
        using var x = File.OpenRead(a);
        using var y = File.OpenRead(b);
        return SHA256.HashData(x).AsSpan().SequenceEqual(SHA256.HashData(y));
    }

    /// <summary>(Re)reads lyrics and metadata from the current asset roles. Call after a manual reassignment.</summary>
    public static void Load(Project p, bool keepDetails = false)
    {
        p.Issues.RemoveAll(i => !i.Message.Contains("could be the") && !i.Message.StartsWith("chart references"));
        var chartPath = p.PathOf(Role.Chart);
        var lrcPath = p.PathOf(Role.Lyrics);
        SourceChart? source = null;
        if (chartPath != null)
        {
            source = UltraStar.ParseFile(chartPath);
            p.Issues.AddRange(source.Issues);
        }
        if ((source == null || source.Failed) && lrcPath != null)
        {
            source = UltraStar.ParseLrc(UltraStar.ReadText(lrcPath));
            p.Issues.AddRange(source.Issues);
        }
        p.Syllables = source is { Failed: false } ? source.Syllables : [];
        p.SourceBpm = source?.Bpm;

        var typed = p.Meta;
        if (keepDetails) p.Meta = new SongMeta();
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var song = p.PathOf(Role.Song);
        if (song == null) p.Issues.Add(new(Severity.Error, "no song audio found (MP3, M4A, WAV, FLAC or OGG)"));
        else
            try { tags = Ffmpeg.Tags(song); }
            catch (Exception e) { p.Issues.Add(new(Severity.Warning, "could not read audio tags: " + e.Message)); }

        var json = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (p.PathOf(Role.Metadata) is { } meta)
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(meta));
                foreach (var property in doc.RootElement.EnumerateObject())
                    if (property.Value.ValueKind == JsonValueKind.String) json[property.Name] = property.Value.GetString()!;
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            { p.Issues.Add(new(Severity.Warning, $"ignored unreadable JSON metadata '{Path.GetFileName(meta)}'")); }

        var stem = Path.GetFileName(p.Folder).Split(" - ", 2);
        string First(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "";
        string H(string key) => source?.Header(key) ?? "";
        var m = p.Meta;
        m.Title = First(H("TITLE"), json.GetValueOrDefault("Title"), tags.GetValueOrDefault("title"), stem[^1]);
        m.Artist = First(H("ARTIST"), json.GetValueOrDefault("Artist"), tags.GetValueOrDefault("artist"), stem.Length > 1 ? stem[0] : null, "Unknown");
        m.ListArtist = First(json.GetValueOrDefault("ListArtist"), m.Artist);
        m.Composer = First(json.GetValueOrDefault("Composer"), tags.GetValueOrDefault("composer"), "Unknown");
        m.Lyricist = First(json.GetValueOrDefault("Lyricist"), "Unknown");
        m.Arranger = First(json.GetValueOrDefault("Arranger"), "Unknown");
        m.Year = First(H("YEAR"), tags.GetValueOrDefault("date"));
        m.Language = H("LANGUAGE");
        m.Creator = H("CREATOR");
        if (keepDetails) p.Meta = typed;

        if (p.PathOf(Role.Cover) == null) p.Issues.Add(new(Severity.Info, "no cover art: the song will have no icon"));
        if (p.PathOf(Role.Vocals) == null) p.Issues.Add(new(Severity.Info, "no vocal stem: sung notes come only from timed lyrics, if any (automatic vocal separation is not implemented)"));
        if (p.PathOf(Role.Instrumental) == null) p.Issues.Add(new(Severity.Info, "no instrumental stem: instrumental analysis uses the full mix"));
        if (p.Syllables.Count == 0) p.Issues.Add(new(Severity.Info, "no timed lyrics: sung notes come only from a vocal stem, if any (automatic transcription is not implemented)"));
    }
}
