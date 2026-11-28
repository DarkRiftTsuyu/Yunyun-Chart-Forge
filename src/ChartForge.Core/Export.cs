using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ChartForge.Core;

public static class Validation
{
    /// <summary>Checks a chart against the game's verified mechanics. Errors block export.</summary>
    public static List<Issue> Check(Chart chart, Tempo tempo, double duration)
    {
        var issues = new List<Issue>();
        var name = Slots.Name(chart.Slot);
        void Add(Severity s, string message, Note? n = null) =>
            issues.Add(new(s, $"{name}: {message}", n == null ? null : tempo.Seconds(n.Tick)));

        if (!Slots.All.Contains(chart.Slot)) Add(Severity.Error, $"level slot {chart.Slot} is not shown by the game");
        if (tempo.Changes.Any(x => x.Bpm is <= 0 or > 500 || x.Tick <= 0)) Add(Severity.Error, "a tempo change is outside the engine's range");
        if (tempo.Bpm is <= 0 or > 500 || !double.IsFinite(tempo.Offset)) Add(Severity.Error, "tempo is outside the engine's range");
        if (chart.Notes.Count == 0) Add(Severity.Error, "chart has no notes");
        foreach (var n in chart.Notes)
        {
            if (n.Tick < 0) Add(Severity.Error, "negative note position", n);
            if (n.Lane < 2 || n.Lane + n.Width - 1 > 5) Add(Severity.Error, $"lane {n.Lane} is outside the playable lanes 2-5", n);
            if (n.Kind != NoteKind.Single && n.Duration <= 0) Add(Severity.Error, "hold or rush without a positive duration", n);
            if (tempo.Seconds(n.Tick) > duration) Add(Severity.Error, "note starts after the song ends", n);
            else if (tempo.Seconds(n.End) > duration + 0.05) Add(Severity.Warning, "note ends after the song", n);
        }
        var sorted = chart.Notes.OrderBy(n => n.Tick).ToList();
        for (int i = 0; i < sorted.Count; i++)
            for (int k = i + 1; k < sorted.Count && sorted[k].Tick <= sorted[i].End; k++)
                if (Generator.Conflicts(sorted[i], sorted[k])) Add(Severity.Error, $"overlapping notes in lane {sorted[k].Lane}", sorted[k]);

        // Playability warnings.
        var profile = Profile.For(Slots.All.Contains(chart.Slot) ? chart.Slot : 5);
        for (int lane = 2; lane <= 5; lane++)
        {
            var inLane = sorted.Where(n => n.Covers(lane)).ToList();
            for (int i = 1; i < inLane.Count; i++)
                if (tempo.Seconds(inLane[i].Tick) - tempo.Seconds(inLane[i - 1].End) < profile.LaneGap * 0.8)
                    Add(Severity.Warning, $"very fast repeat in lane {lane} for this difficulty", inLane[i]);
        }
        foreach (var group in sorted.GroupBy(n => n.Tick).Where(g => g.Count() > (chart.Slot >= 4 ? 4 : 2)))
            Add(Severity.Warning, $"{group.Count()} simultaneous notes", group.First());
        return issues;
    }
}

public record ExportResult(string Path, List<Issue> Issues)
{
    public string Report => $"Chart Forge export report\n{Path}\n\n" +
        (Issues.Count == 0 ? "No problems found.\n" : string.Join("\n", Issues) + "\n");
}

public static class Exporter
{
    const string AudioName = "music.ogg", IconName = "icon.png";
    static readonly JsonSerializerOptions Json = new()
    { WriteIndented = true, IndentCharacter = '\t', IndentSize = 1, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string SongId(SongMeta m)
    {
        var slug = Regex.Replace($"{m.Artist}_{m.Title}", "[^A-Za-z0-9]+", "_").Trim('_');
        return $"CF_{slug[..Math.Min(40, slug.Length)]}_{Hash(m.Artist + "\n" + m.Title)}";
    }

    static string Hash(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..8];

    // The level file name is the game's score ID, so it must be unique across songs.
    static string LevelName(string id, int slot) => $"level{slot}_{Hash(id + slot)}.json";

    public static string LevelJson(Chart c, Tempo tempo, string songId)
    {
        object Plain(Note n) => new { n.Tick, n.Lane, Type = 0 };
        object Long(Note n) => new { n.Tick, n.Lane, Type = 0, n.Duration };
        var notes = c.Notes.OrderBy(n => n.Tick).ThenBy(n => n.Lane).ToList();
        return JsonSerializer.Serialize(new
        {
            Version = 1,
            MusicInfoName = songId,
            Level = c.Slot,
            MusicPath = Path.GetFileNameWithoutExtension(AudioName),
            ScoreOffset = tempo.Offset,
            InitBpm = new { Tick = 0, tempo.Bpm },
            InitTimeSignature = new { Tick = 0, Numerator = 4, Denominator = 4 },
            BpmChangeEvents = tempo.Changes.Select(x => new { x.Tick, x.Bpm }).ToList(),
            TimeSignature = Array.Empty<object>(),
            PhaseChangeEvents = Array.Empty<object>(),
            SingleNotes = notes.Where(n => n.Kind == NoteKind.Single).Select(Plain).ToList(),
            HoldNotes = notes.Where(n => n.Kind == NoteKind.Hold).Select(Long).ToList(),
            ShiftNotes = Array.Empty<object>(),
            RushNotes = notes.Where(n => n.Kind == NoteKind.Rush).Select(Long).ToList()
        }, Json);
    }

    /// <summary>
    /// Word-timed lyric lines for an in-game overlay. Neither the game nor YunYunLoader reads this file.
    /// Times are seconds into the audio.
    /// </summary>
    public static string LyricsJson(IReadOnlyList<Syllable> syllables)
    {
        var lines = syllables.GroupBy(s => s.Phrase).Select(phrase =>
        {
            var words = new List<(double Start, double End, string Text)>();
            foreach (var s in phrase)
            {
                // "~" only stretches the word being sung.
                var text = s.Text.Replace("~", "").Trim();
                if (words.Count == 0 || (s.WordStart && text.Length > 0)) words.Add((s.Start, s.End, text));
                else words[^1] = (words[^1].Start, s.End, words[^1].Text + text);
            }
            return words.Where(w => w.Text.Length > 0).ToList();
        }).Where(words => words.Count > 0);
        return JsonSerializer.Serialize(new
        {
            Lines = lines.Select(words => new
            {
                words[0].Start,
                words[^1].End,
                Words = words.Select(w => new { w.Start, w.End, w.Text })
            })
        }, Json);
    }

    /// <summary>Builds a song package as a ZIP or folder inside <paramref name="outputDirectory"/>.</summary>
    public static ExportResult Export(Project p, string outputDirectory, bool zip, bool overwrite = false)
    {
        var song = p.PathOf(Role.Song) ?? throw new InvalidOperationException("No song audio assigned.");
        var duration = p.Analysis?.Duration ?? Ffmpeg.AudioInfo(song).Duration;
        var charts = p.Charts.Values.OrderBy(c => c.Slot).ToList();
        if (charts.Count == 0) throw new InvalidOperationException("Generate at least one difficulty first.");
        var issues = charts.SelectMany(c => Validation.Check(c, p.Tempo, duration)).ToList();
        if (issues.Any(i => i.Severity == Severity.Error))
            throw new InvalidOperationException("Fix these errors before export:\n" + string.Join("\n", issues.Where(i => i.Severity == Severity.Error).Take(15)));

        var id = SongId(p.Meta);
        outputDirectory = Path.GetFullPath(outputDirectory);
        var target = Path.Combine(outputDirectory, zip ? id + ".zip" : id);
        if (Path.GetFullPath(target).StartsWith(p.Folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Export outside the source folder so original files are never touched.");
        if (!overwrite && (File.Exists(target) || Directory.Exists(target)))
            throw new IOException($"'{target}' already exists.");

        var staging = Directory.CreateTempSubdirectory("chartforge-").FullName;
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(staging, id)).FullName;
            Ffmpeg.ToOgg(song, Path.Combine(folder, AudioName));
            var icon = "";
            if (p.PathOf(Role.Cover) is { } cover)
                try { Ffmpeg.ToIcon(cover, Path.Combine(folder, IconName)); icon = IconName; }
                catch (InvalidOperationException e) { issues.Add(new(Severity.Warning, "cover could not be converted: " + e.Message)); }

            var m = p.Meta;
            string Or(string value) => string.IsNullOrWhiteSpace(value) ? "Unknown" : value.Trim();
            File.WriteAllText(Path.Combine(folder, "song.json"), JsonSerializer.Serialize(new
            {
                ID = id,
                Audio = AudioName,
                Icon = icon,
                Title = Or(m.Title),
                Artist = Or(m.Artist),
                ListArtist = Or(m.ListArtist),
                Lyricist = Or(m.Lyricist),
                Composer = Or(m.Composer),
                Arranger = Or(m.Arranger),
                Levels = charts.Select(c => new { Editor = Or(m.Editor), c.Difficulty, Path = LevelName(id, c.Slot) }).ToList()
            }, Json));
            foreach (var c in charts)
                File.WriteAllText(Path.Combine(folder, LevelName(id, c.Slot)), LevelJson(c, p.Tempo, id));

            if (p.Syllables.Count > 0) File.WriteAllText(Path.Combine(folder, "lyrics.json"), LyricsJson(p.Syllables));

            var packaged = Path.Combine(staging, "package.zip");
            if (zip) ZipFile.CreateFromDirectory(folder, packaged, CompressionLevel.Optimal, includeBaseDirectory: true);
            var check = ValidatePackage(zip ? packaged : folder);
            issues.AddRange(check);
            if (check.Any(i => i.Severity == Severity.Error))
                throw new InvalidOperationException("The built package failed validation:\n" + string.Join("\n", check));

            Directory.CreateDirectory(outputDirectory);
            if (zip) File.Move(packaged, target, overwrite);
            else
            {
                // Only replace a folder that is recognisably a package, file by file.
                if (Directory.Exists(target) && !File.Exists(Path.Combine(target, "song.json")))
                    throw new IOException($"'{target}' exists and is not a song package.");
                Directory.CreateDirectory(target);
                foreach (var file in Directory.GetFiles(folder)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite);
            }
            return new(target, issues);
        }
        finally { Directory.Delete(staging, true); }
    }

    /// <summary>Applies the loader's own rules to a package folder or ZIP.</summary>
    public static List<Issue> ValidatePackage(string path)
    {
        var issues = new List<Issue>();
        void Error(string m) => issues.Add(new(Severity.Error, m));
        string? temp = null;
        try
        {
            var dir = path;
            if (File.Exists(path))
            {
                temp = dir = Directory.CreateTempSubdirectory("chartforge-check-").FullName;
                ZipFile.ExtractToDirectory(path, temp);
                if (!File.Exists(Path.Combine(dir, "song.json")) && Directory.GetDirectories(dir) is [var only]) dir = only;
            }
            if (!File.Exists(Path.Combine(dir, "song.json"))) { Error("song.json not found where the loader looks"); return issues; }
            using var songDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "song.json")));
            var song = songDoc.RootElement;
            string Field(string name)
            {
                if (song.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String) return v.GetString()!;
                Error($"song.json: '{name}' is missing or null (the loader rejects the song)");
                return "";
            }
            var id = Field("ID");
            var audio = Field("Audio");
            var iconName = Field("Icon");
            foreach (var f in new[] { "Title", "Artist", "ListArtist", "Lyricist", "Composer", "Arranger" })
                if (Field(f).Length == 0) Error($"song.json: '{f}' is empty");

            double duration = 0;
            var audioPath = Path.Combine(dir, audio);
            if (audio.Length == 0 || !File.Exists(audioPath)) Error($"audio '{audio}' is missing");
            else
            {
                var info = Ffmpeg.AudioInfo(audioPath);
                duration = info.Duration;
                if (info.Codec != "vorbis") Error($"audio must be Ogg Vorbis, found '{info.Codec}'");
            }
            if (iconName.Length > 0 && !File.Exists(Path.Combine(dir, iconName))) Error($"icon '{iconName}' is missing");

            if (!song.TryGetProperty("Levels", out var levels) || levels.ValueKind != JsonValueKind.Array || levels.GetArrayLength() == 0)
            { Error("song.json: no levels"); return issues; }
            var used = new HashSet<int>();
            foreach (var level in levels.EnumerateArray())
            {
                var file = level.GetProperty("Path").GetString() ?? "";
                level.GetProperty("Difficulty").GetInt32();
                if (string.IsNullOrEmpty(level.GetProperty("Editor").GetString())) Error($"{file}: Editor is empty");
                if (!File.Exists(Path.Combine(dir, file))) { Error($"level file '{file}' is missing"); continue; }
                using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, file)));
                var r = doc.RootElement;
                var slot = r.GetProperty("Level").GetInt32();
                if (!used.Add(slot)) Error($"{file}: level slot {slot} is used twice");
                if (r.GetProperty("MusicInfoName").GetString() != id) Error($"{file}: MusicInfoName must equal the song ID");
                if (r.GetProperty("MusicPath").GetString() != Path.GetFileNameWithoutExtension(audio)) Error($"{file}: MusicPath must match the audio name");
                if (r.GetProperty("ShiftNotes").GetArrayLength() > 0) Error($"{file}: ShiftNotes are never played by the game");
                var tempo = new Tempo { Bpm = r.GetProperty("InitBpm").GetProperty("Bpm").GetDouble(), Offset = r.GetProperty("ScoreOffset").GetDouble() };
                foreach (var x in r.GetProperty("BpmChangeEvents").EnumerateArray())
                    tempo.Changes.Add(new(x.GetProperty("Tick").GetInt32(), x.GetProperty("Bpm").GetDouble()));
                var chart = new Chart { Slot = slot };
                foreach (var (array, kind) in new[] { ("SingleNotes", NoteKind.Single), ("HoldNotes", NoteKind.Hold), ("RushNotes", NoteKind.Rush) })
                    foreach (var n in r.GetProperty(array).EnumerateArray())
                    {
                        if (n.GetProperty("Type").GetInt32() != 0) Error($"{file}: unknown note Type");
                        chart.Notes.Add(new Note
                        {
                            Kind = kind, Tick = n.GetProperty("Tick").GetInt32(), Lane = n.GetProperty("Lane").GetInt32(),
                            Duration = kind == NoteKind.Single ? 0 : n.GetProperty("Duration").GetInt32()
                        });
                    }
                issues.AddRange(Validation.Check(chart, tempo, duration > 0 ? duration : double.MaxValue).Where(i => i.Severity == Severity.Error));
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or IOException or InvalidDataException or FormatException)
        {
            Error("package could not be read: " + e.Message);
        }
        finally { if (temp != null) Directory.Delete(temp, true); }
        return issues;
    }
}
