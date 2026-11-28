// dotnet run --project tests/ChartForge.Tests                      unit tests
// dotnet run --project tests/ChartForge.Tests -- <name>            tests whose name contains <name>
// dotnet run --project tests/ChartForge.Tests -- e2e <folder> <out> full pipeline on a real song
using System.Reflection;
using System.Security.Cryptography;
using ChartForge.Core;

if (args is ["e2e", var folder, var output]) return EndToEnd(folder, output);

int failed = 0, ran = 0;
void Test(string name, Action body)
{
    if (args.Length > 0 && !name.Contains(args[0], StringComparison.OrdinalIgnoreCase)) return;
    ran++;
    try { body(); Console.WriteLine("pass  " + name); }
    catch (Exception e) { failed++; Console.WriteLine($"FAIL  {name}: {e.Message}"); }
}
static void True(bool condition, string what) { if (!condition) throw new Exception(what); }
static void Near(double actual, double expected, double tolerance, string what) =>
    True(Math.Abs(actual - expected) <= tolerance, $"{what}: expected {expected}, got {actual}");

const string Sample = "#TITLE:T\n#ARTIST:A\n#BPM:300,0\n#GAP:1000\n: 0 4 2 Hel\n: 4 2 3 lo \n* 8 4 5 you\nF 12 8 5 ~\n- 22\n: 24 4 0 end\nE\n";

Test("ultrastar timing and words", () =>
{
    var c = UltraStar.Parse(Sample);
    True(!c.Failed, string.Join(";", c.Issues));
    var s = c.Syllables;
    True(s.Count == 5, "count");
    Near(s[1].Start, 1 + 4 * 60.0 / 1200, 1e-9, "start");
    Near(s[1].End, 1 + 6 * 60.0 / 1200, 1e-9, "end");
    True(s[0].WordStart && !s[1].WordStart && s[2].WordStart && !s[3].WordStart, "word boundaries");
    True(s[2].Kind == SyllableKind.Golden && s[3].Kind == SyllableKind.Freestyle && s[3].Continuation, "kinds");
    True(s[4].Phrase == 1, "phrase");
});
Test("ultrastar relative and tempo change", () =>
{
    var c = UltraStar.Parse("#TITLE:T\n#ARTIST:A\n#BPM:300\n#RELATIVE:yes\n: 0 2 0 a\n- 10 20\n: 0 2 0 b\nE\n");
    Near(c.Syllables[1].Start, 20 * 0.05, 1e-9, "relative start");
    var t = UltraStar.Parse("#TITLE:T\n#ARTIST:A\n#BPM:300\n: 0 2 0 a\nB 10 150\n: 20 2 0 b\nE\n");
    Near(t.Syllables[1].Start, 10 * 0.05 + 10 * 0.1, 1e-9, "tempo change");
});
Test("ultrastar errors carry line numbers", () =>
{
    var c = UltraStar.Parse("#TITLE:T\n#BPM:abc\n: 0 x 0 a\n: 0 -1 0 b\n");
    True(c.Failed, "should fail");
    True(c.Issues.Any(i => i.Message.StartsWith("line 3")) && c.Issues.Any(i => i.Message.StartsWith("line 4")), "line numbers");
    True(c.Issues.Any(i => i.Message.Contains("BPM")), "bpm error");
});
Test("lyrics export joins syllables into words", () =>
{
    using var doc = System.Text.Json.JsonDocument.Parse(Exporter.LyricsJson(UltraStar.Parse(Sample).Syllables));
    var lines = doc.RootElement.GetProperty("Lines");
    True(lines.GetArrayLength() == 2, "lines");
    var words = lines[0].GetProperty("Words").EnumerateArray().Select(w => w.GetProperty("Text").GetString()).ToList();
    True(string.Join("|", words) == "Hello|you", "words: " + string.Join("|", words));
    Near(lines[0].GetProperty("End").GetDouble(), 1 + 20 * 60.0 / 1200, 1e-9, "held to the end of the ~ note");
});
Test("usdb library scan and import", () =>
{
    var library = Directory.CreateTempSubdirectory("cf-usdb-").FullName;
    try
    {
        var folder = Directory.CreateDirectory(Path.Combine(library, "A - B")).FullName;
        File.WriteAllText(Path.Combine(folder, "chart.txt"), Sample);
        File.WriteAllText(Path.Combine(folder, "real.m4a"), "x");
        File.WriteAllText(Path.Combine(folder, "decoy.mp3"), "much longer decoy file");
        File.WriteAllText(Path.Combine(folder, "id.usdb"),
            "{\"txt\":{\"fname\":\"chart.txt\"},\"audio\":{\"fname\":\"real.m4a\"},\"vocals\":{\"status\":\"skipped_disabled\"},\"cover\":{\"fname\":\"../../x.jpg\"}}");
        var songs = Usdb.Scan(library);
        True(songs is [{ Name: "chart", HasStems: false }], "scan: " + songs.Count);
        True(Path.GetFileName(Ingest.Import(folder).PathOf(Role.Song)) == "real.m4a", "the .usdb file should decide the audio");
    }
    finally { Directory.Delete(library, true); }
});
Test("usdb library setting", () =>
{
    var pickle = new List<byte> { 0x80, 4 };
    foreach (var text in new[] { "pathlib", "WindowsPath", "C:\\Music\\Sóngs" })
    {
        var utf8 = System.Text.Encoding.UTF8.GetBytes(text);
        pickle.Add(0x8C);
        pickle.Add((byte)utf8.Length);
        pickle.AddRange(utf8);
    }
    var stored = System.Text.Encoding.Unicode.GetBytes(new string(pickle.Select(b => (char)b).ToArray()));
    True(Usdb.LibraryFromSetting(stored) == "C:\\Music\\Sóngs", "path: " + Usdb.LibraryFromSetting(stored));
});
Test("usdb pages and sources", () =>
{
    var html = """
<table><tr class="list_tr1" data-songid="16293" data-lastchange="1"><td></td><td><img src="x"></td><td>Audioslave</td>
<td><a href="?link=detail&id=16293">Like A Stone</a></td><td>Rock</td><td>2002</td><td></td><td>Yes</td><td>English</td><td>booh &amp; co</td><td></td><td>5</td></tr></table>
""";
    var songs = UsdbClient.ParseList(html);
    True(songs is [{ Id: 16293, Artist: "Audioslave", Title: "Like A Stone", Language: "English", Creator: "booh & co" }], "list");
    var loose = """
<table><tr class="list_tr1"  data-songid="1" data-lastchange="2" onmouseover="x()"><td><audio><source src="a"></audio><td><img><td>A<td><a href=x>One</td><td><td><td><td><td>English<td>c<td><td>1
<tr class="list_tr2" data-songid="2"><td></td><td></td><td>B</td>
<td><a href=x>Two</td><td></td><td></td><td></td><td></td><td>German</td><td>d</td><td></td><td></td></table>
""";
    True(UsdbClient.ParseList(loose) is [{ Id: 1, Title: "One", Language: "English" }, { Id: 2, Artist: "B", Title: "Two", Creator: "d" }], "unclosed rows");
    True(UsdbClient.ParseTxt("<textarea name=txt>#BPM:1\n: 0 1 0 we&#039;ll</textarea>").Contains("we'll"), "txt");
    var tags = UsdbClient.MetaTags("v=7QU1nvuxaMA,co=a%2Cb.jpg");
    True(tags["v"] == "7QU1nvuxaMA" && tags["co"] == "a,b.jpg", "tags");
    True(UsdbClient.MediaUrl(tags["v"]) == "https://www.youtube.com/watch?v=7QU1nvuxaMA", "id");
    True(UsdbClient.MediaUrl("youtu.be/abc") == "https://youtu.be/abc", "bare host");
    foreach (var bad in new[] { "--exec=calc", "file:///c:/x", "https://evil.example/watch", "https://youtube.com.evil.example/x" })
        True(UsdbClient.MediaUrl(bad) == null, "accepted " + bad);
    True(UsdbClient.SafeName("..\\..\\AC/DC - T.N.T.") is var n && !n.Contains('\\') && !n.Contains('/') && !n.StartsWith('.'), "name");
});
Test("usdb search uses the site's field names", () =>
{
    var site = new FakeSite("");
    using var client = new UsdbClient(site);
    client.SearchAsync("A", "B").GetAwaiter().GetResult();
    foreach (var expected in new[] { "interpret=A", "title=B", "order=interpret" })
        True(site.LastForm.Split('&').Contains(expected), "missing " + expected + " in " + site.LastForm);
});
Test("usdb download builds a folder the importer understands", () =>
{
    var library = Directory.CreateTempSubdirectory("cf-dl-").FullName;
    try
    {
        var txt = "#TITLE:T\n#ARTIST:A\n#BPM:300\n#VIDEO:v=7QU1nvuxaMA\n: 0 4 2 la\nE";
        using var client = new UsdbClient(new FakeSite(txt));
        var song = new OnlineSong(1, "A", "T", "", "");
        var folder = client.DownloadAsync(song, library, fetchAudio: (url, dir, name) =>
        {
            True(url.EndsWith("v=7QU1nvuxaMA"), "url " + url);
            File.WriteAllText(Path.Combine(dir, name + ".m4a"), "x");
            return Task.CompletedTask;
        }).GetAwaiter().GetResult();
        var p = Ingest.Import(folder);
        True(Path.GetFileName(p.PathOf(Role.Song)) == "A - T.m4a" && p.PathOf(Role.Chart) != null && p.PathOf(Role.Cover) != null, "import");
        var failing = false;
        try { client.DownloadAsync(song with { Title = "U" }, library, fetchAudio: (_, _, _) => throw new InvalidOperationException("boom")).GetAwaiter().GetResult(); }
        catch (InvalidOperationException) { failing = true; }
        True(failing && Directory.GetDirectories(library).Length == 1, "a failed download left files behind");
    }
    finally { Directory.Delete(library, true); }
});
Test("lrc lines", () =>
{
    var c = UltraStar.ParseLrc("[00:01.50]one\n[00:03.00]\n[00:05.00]two\n");
    True(c.Syllables.Count == 2, "count");
    Near(c.Syllables[0].End, 3, 1e-9, "end at blank line");
});
Test("tempo conversion matches game formula", () =>
{
    var t = new Tempo { Bpm = 120, Offset = 0.25 };
    Near(t.Seconds(960), 1.25, 1e-9, "seconds");
    Near(t.TickAt(1.25), 960, 1e-9, "tick");
});
Test("tempo changes behave like the game formula", () =>
{
    var t = new Tempo { Bpm = 120, Offset = 0.1, Changes = [new(960, 60), new(1920, 240)] };
    Near(t.Seconds(960), 1.1, 1e-9, "first change");
    Near(t.Seconds(1920), 3.1, 1e-9, "second change");
    Near(t.Seconds(2400), 3.35, 1e-9, "after");
    foreach (var tick in new[] { 100, 1000, 2000 }) Near(t.TickAt(t.Seconds(tick)), tick, 1e-6, "inverse");
});
Test("asset classification", () =>
{
    True(Ingest.Classify("x/vocals.ogg") == Role.Vocals, "vocals");
    True(Ingest.Classify("x/no_vocals.wav") == Role.Instrumental, "no_vocals");
    True(Ingest.Classify("x/Band - Song.m4a") == Role.Song, "song");
    True(Ingest.Classify("x/Band - Song [BG].jpg") == Role.Background, "bg");
});
Test("onsets and tempo from a click track", () =>
{
    var x = new float[Analyzer.Rate * 30];
    var noise = new Random(1);
    for (var t = 0.3; t < 29; t += 0.5)
        for (int i = 0; i < 400; i++) x[(int)(t * Analyzer.Rate) + i] = (float)((noise.NextDouble() - 0.5) * Math.Exp(-i / 80.0));
    var (envelope, onsets) = Analyzer.DetectOnsets(x);
    Near(onsets.Count, 58, 2, "onset count");
    Near(onsets[4].Time, 2.3, 0.025, "onset time");
    Near(Analyzer.EstimateBpm(envelope), 120, 1, "bpm");
});

Project Synthetic()
{
    var p = new Project { Folder = Path.GetTempPath(), Tempo = new Tempo { Bpm = 120 } };
    var a = new Analysis { Duration = 120, Sections = [new(0, 120, 0.8, "all")], BarPatterns = Enumerable.Range(0, 61).Select(i => i % 4).ToArray() };
    for (var t = 2.0; t < 116; t += 0.125) a.Instrumental.Add(new(t, t % 0.5 == 0 ? 0.9 : 0.35, t % 1 == 0 ? Band.Low : Band.High));
    for (var t = 10.0; t < 60; t += 2) { p.Syllables.Add(new(t, t + 1.4, "la", (int)t % 7, SyllableKind.Normal, true, (int)t)); }
    a.VocalPhrases = [new(10, 60)];
    p.Analysis = a;
    return p;
}

Test("generated charts are valid and scale with difficulty", () =>
{
    var p = Synthetic();
    int previous = 0;
    foreach (var slot in Slots.All)
    {
        var c = Generator.Generate(p, slot, GenerationMode.Balanced);
        var errors = Validation.Check(c, p.Tempo, 120).Where(i => i.Severity == Severity.Error).ToList();
        True(errors.Count == 0, $"slot {slot}: {string.Join(";", errors.Take(3))}");
        True(c.Notes.Count > previous, $"slot {slot} not denser: {c.Notes.Count} <= {previous}");
        True(c.Notes.Any(n => n.Kind == NoteKind.Hold) && c.Notes.Any(n => n.Kind == NoteKind.Rush), $"slot {slot} lacks holds or rush");
        previous = c.Notes.Count;
    }
});
Test("silence gets no notes and output is deterministic", () =>
{
    var p = Synthetic();
    p.Analysis!.Instrumental.RemoveAll(o => o.Time > 70);
    var a = Generator.Generate(p, 4, GenerationMode.Balanced);
    var b = Generator.Generate(p, 4, GenerationMode.Balanced);
    True(a.Notes.All(n => p.Tempo.Seconds(n.Tick) < 71), "filler in silence");
    True(a.Notes.Select(n => (n.Tick, n.Lane)).SequenceEqual(b.Notes.Select(n => (n.Tick, n.Lane))), "not deterministic");
});
Test("modes differ", () =>
{
    var p = Synthetic();
    var vocal = Generator.Generate(p, 3, GenerationMode.Vocal).Notes;
    var instrumental = Generator.Generate(p, 3, GenerationMode.Instrumental).Notes;
    True(vocal.Count(n => n.Source == "vocal") > instrumental.Count(n => n.Source == "vocal"), "vocal mode should use more vocal events");
});
Test("regeneration keeps manual notes", () =>
{
    var p = Synthetic();
    p.Charts[3] = Generator.Generate(p, 3, GenerationMode.Balanced);
    var manual = new Note { Tick = (int)p.Tempo.TickAt(30) + 30, Lane = 2, Manual = true };
    p.Charts[3].Notes.RemoveAll(n => Generator.Conflicts(n, manual));
    p.Charts[3].Notes.Add(manual);
    var outside = p.Charts[3].Notes.Count(n => p.Tempo.Seconds(n.Tick) >= 50);
    Generator.Regenerate(p, 3, 20, 50);
    True(p.Charts[3].Notes.Contains(manual), "manual note lost");
    True(p.Charts[3].Notes.Count(n => p.Tempo.Seconds(n.Tick) >= 50) == outside, "changed outside range");
    True(Validation.Check(p.Charts[3], p.Tempo, 120).All(i => i.Severity != Severity.Error), "invalid after regenerate");
});
Test("validation rejects unsupported content", () =>
{
    var t = new Tempo { Bpm = 120 };
    var c = new Chart { Slot = 3, Notes = [
        new() { Tick = 0, Lane = 1 }, new() { Tick = 480, Lane = 5, Kind = NoteKind.Rush, Duration = 480 },
        new() { Tick = -1, Lane = 3 }, new() { Tick = 960, Lane = 2, Kind = NoteKind.Hold, Duration = 0 },
        new() { Tick = 1920, Lane = 3, Kind = NoteKind.Hold, Duration = 960 }, new() { Tick = 2400, Lane = 3 }] };
    var errors = Validation.Check(c, t, 60).Where(i => i.Severity == Severity.Error).Select(i => i.Message).ToList();
    foreach (var expected in new[] { "lane 1", "lane 5", "negative", "duration", "overlapping" })
        True(errors.Any(e => e.Contains(expected)), "missing error: " + expected);
});
Test("project store round trip", () =>
{
    var file = Path.GetTempFileName();
    try
    {
        using var store = new ProjectStore(file);
        var p = Synthetic();
        p.Meta.Title = "Ünïcode ’title’";
        p.Charts[1] = Generator.Generate(p, 1, GenerationMode.Balanced);
        store.Save(p);
        var back = store.Load(p.Folder)!;
        True(back.Meta.Title == p.Meta.Title && back.Charts[1].Notes.Count == p.Charts[1].Notes.Count && back.Syllables.Count == p.Syllables.Count, "mismatch");
    }
    finally { File.Delete(file); }
});

Console.WriteLine($"{ran - failed}/{ran} passed");
return failed == 0 && ran > 0 ? 0 : 1;

static int EndToEnd(string folder, string output)
{
    var clock = System.Diagnostics.Stopwatch.StartNew();
    var before = Snapshot(folder);
    var p = Ingest.Import(folder);
    foreach (var a in p.Assets) Console.WriteLine($"  {a.Role,-12} {Path.GetFileName(a.Path)}");
    Console.WriteLine($"  {p.Meta.Artist} - {p.Meta.Title}, {p.Syllables.Count} syllables, source BPM {p.SourceBpm}");
    Analyzer.Analyze(p, new Progress<string>(_ => { }));
    var an = p.Analysis!;
    Console.WriteLine($"analysis {clock.Elapsed.TotalSeconds:0.0}s: duration {an.Duration:0.0}s, grid {p.Tempo.Bpm} BPM (+{p.Tempo.Changes.Count} changes) offset {p.Tempo.Offset}s (audio estimate {an.AudioBpm}, confidence {an.TempoConfidence:0.00}, drift {an.DriftMs:0}ms)");
    Console.WriteLine($"  onsets: instrumental {an.Instrumental.Count}, vocal {an.Vocal.Count}; vocal phrases {an.VocalPhrases.Count}; sections {an.Sections.Count}; rhythm patterns {an.BarPatterns.Distinct().Count()}/{an.BarPatterns.Length} bars");
    Console.WriteLine($"  lyrics matched to audible onsets {an.LyricMatch:P0}, median offset {an.LyricOffsetMs:0}ms");
    foreach (var i in p.Issues.Concat(an.Issues)) Console.WriteLine("  " + i);
    foreach (var slot in Slots.All)
    {
        var c = p.Charts[slot] = Generator.Generate(p, slot, GenerationMode.Balanced);
        var span = p.Tempo.Seconds(c.Notes[^1].End) - p.Tempo.Seconds(c.Notes[0].Tick);
        var warnings = Validation.Check(c, p.Tempo, an.Duration);
        // Mean distance from each tap to the closest detected musical event.
        var events = an.Instrumental.Concat(an.Vocal).Select(o => o.Time).Concat(p.Syllables.Select(s => s.Start)).Order().ToArray();
        var errors = c.Notes.Where(n => n.Kind != NoteKind.Rush).Select(n =>
        {
            var t = p.Tempo.Seconds(n.Tick);
            var i = Array.BinarySearch(events, t);
            if (i < 0) i = ~i;
            return Math.Min(i < events.Length ? events[i] - t : 9, i > 0 ? t - events[i - 1] : 9) * 1000;
        }).Order().ToList();
        Console.WriteLine($"{Slots.Name(slot),-7} diff {c.Difficulty,2}: {c.Notes.Count} notes ({c.Notes.Count(n => n.Kind == NoteKind.Hold)} hold, {c.Notes.Count(n => n.Kind == NoteKind.Rush)} rush), {c.Notes.Count / span:0.00}/s, " +
            $"chords {c.Notes.GroupBy(n => n.Tick).Count(g => g.Count() > 1) / (double)c.Notes.Select(n => n.Tick).Distinct().Count():P0}, " +
            $"lanes {string.Join("/", Enumerable.Range(2, 4).Select(l => c.Notes.Count(n => n.Lane == l)))}, " +
            $"event distance median {errors[errors.Count / 2]:0}ms p95 {errors[errors.Count * 95 / 100]:0}ms, " +
            $"{warnings.Count(w => w.Severity == Severity.Error)} errors {warnings.Count(w => w.Severity == Severity.Warning)} warnings");
        foreach (var w in warnings.Take(3)) Console.WriteLine("     " + w);
    }
    var result = Exporter.Export(p, output, zip: true, overwrite: true);
    Console.WriteLine(result.Report);
    var errorsInZip = Exporter.ValidatePackage(result.Path);
    var game = CheckWithGame(result.Path, p);
    var untouched = Snapshot(folder).SequenceEqual(before);
    Console.WriteLine($"package validation errors: {errorsInZip.Count}; source files unchanged: {untouched}; total {clock.Elapsed.TotalSeconds:0.0}s");
    return errorsInZip.Count == 0 && untouched && game ? 0 : 1;

    static List<string> Snapshot(string dir) => Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Order()
        .Select(f => { using var s = File.OpenRead(f); return f + Convert.ToHexString(SHA256.HashData(s)); }).ToList();
}

// Deserialises the exported files with the game's own classes and JSON library, if the game is installed.
static bool CheckWithGame(string zip, Project p)
{
    var managed = @"C:\Program Files (x86)\Steam\steamapps\common\Yunyun_Syndrome\Yunyun_Syndrome_Data\Managed";
    if (!Directory.Exists(managed)) { Console.WriteLine("game not installed: game-class check SKIPPED"); return true; }
    var scoreType = Assembly.LoadFrom(Path.Combine(managed, "YYNoteEditor.ScoreData.dll")).GetType("YYNoteEditor.ScoreData", true)!;
    var convert = Assembly.LoadFrom(Path.Combine(managed, "Newtonsoft.Json.dll")).GetType("Newtonsoft.Json.JsonConvert", true)!;
    var deserialize = convert.GetMethod("DeserializeObject", [typeof(string), typeof(Type)])!;
    using var archive = System.IO.Compression.ZipFile.OpenRead(zip);
    foreach (var entry in archive.Entries.Where(e => Path.GetFileName(e.FullName).StartsWith("level")))
    {
        using var reader = new StreamReader(entry.Open());
        var score = deserialize.Invoke(null, [reader.ReadToEnd(), scoreType])!;
        object? Get(string name) => scoreType.GetField(name)!.GetValue(score);
        var play = scoreType.GetMethod("GetPlayTimeFromTick")!;
        int slot = (int)Get("Level")!, count = 0;
        foreach (var name in new[] { "SingleNotes", "HoldNotes", "RushNotes" }) count += ((System.Collections.ICollection)Get(name)!).Count;
        double worst = 0;
        foreach (var n in p.Charts[slot].Notes) worst = Math.Max(worst, Math.Abs((double)play.Invoke(score, [n.Tick])! - p.Tempo.Seconds(n.Tick)));
        Console.WriteLine($"game classes loaded {entry.Name}: {count}/{p.Charts[slot].Notes.Count} notes, worst timing difference {worst * 1000:0.000}ms");
        if (count != p.Charts[slot].Notes.Count || worst > 0.001) return false;
    }
    return true;
}

// Stands in for usdb.animux.de: a text page for the chart, a picture for anything else.
class FakeSite(string txt) : HttpMessageHandler
{
    public string LastForm { get; private set; } = "";
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.Content != null) LastForm = request.Content.ReadAsStringAsync(token).Result;
        HttpContent content = request.RequestUri!.Query.Contains("gettxt")
            ? new StringContent("<textarea>" + txt + "</textarea>")
            : new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/jpeg") } };
        return Task.FromResult(new HttpResponseMessage { Content = content });
    }
}
