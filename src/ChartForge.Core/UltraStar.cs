using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ChartForge.Core;

public class SourceChart
{
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<Syllable> Syllables { get; } = [];
    public List<Issue> Issues { get; } = [];
    public double? Bpm { get; set; }
    public double GapMs { get; set; }
    public string Header(string key) => Headers.GetValueOrDefault(key, "");
    public bool Failed => Issues.Any(i => i.Severity == Severity.Error);
}

public static partial class UltraStar
{
    public static string ReadText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        try { return new UTF8Encoding(false, true).GetString(bytes).TrimStart('﻿'); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(bytes); }
    }

    public static SourceChart ParseFile(string path) => Parse(ReadText(path));

    public static SourceChart Parse(string text)
    {
        var c = new SourceChart();
        var lines = text.Split('\n');
        var raw = new List<(int Beat, int Length, int Pitch, string Text, SyllableKind Kind, int Phrase)>();
        var tempoChanges = new List<(double Beat, double Bpm)>();
        int phrase = 0, relativeBase = 0, player = 1, lineNo = 0;
        bool relative = false, ended = false;

        void Error(string m) => c.Issues.Add(new(Severity.Error, $"line {lineNo}: {m}"));
        void Warn(string m) => c.Issues.Add(new(Severity.Warning, $"line {lineNo}: {m}"));

        foreach (var original in lines)
        {
            lineNo++;
            var line = original.TrimEnd('\r');
            if (line.Trim().Length == 0) continue;
            if (line[0] == '#')
            {
                var colon = line.IndexOf(':');
                if (colon < 2) { Warn("header without a name or ':'"); continue; }
                var key = line[1..colon].Trim();
                if (c.Headers.ContainsKey(key)) Warn($"duplicate header #{key}");
                c.Headers[key] = line[(colon + 1)..].Trim();
                if (key.Equals("RELATIVE", StringComparison.OrdinalIgnoreCase))
                    relative = c.Header(key).Equals("yes", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (line[0] == 'E') { ended = true; break; }
            if (line[0] == 'P')
            {
                if (int.TryParse(line[1..].Trim(), out var p)) player = p; else Warn("bad player marker");
                if (player != 1) Warn("duet: only player 1 is used");
                continue;
            }
            if (player != 1) continue;
            var parts = line[1..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (line[0] == '-')
            {
                phrase++;
                if (relative && parts.Length > 0 && int.TryParse(parts[^1], out var shift)) relativeBase += shift;
                continue;
            }
            if (line[0] == 'B')
            {
                if (parts.Length >= 2 && Number(parts[0]) is { } at && Number(parts[1]) is { } bpm && bpm > 0) tempoChanges.Add((at, bpm));
                else Error("bad tempo change");
                continue;
            }
            SyllableKind? kind = line[0] switch
            {
                ':' or 'R' => SyllableKind.Normal,
                '*' or 'G' => SyllableKind.Golden,
                'F' => SyllableKind.Freestyle,
                _ => null
            };
            if (kind is null) { Warn($"unknown line type '{line[0]}' ignored"); continue; }
            // Text is everything after the fourth field; its leading space is meaningful.
            var m = NoteLine().Match(line);
            if (!m.Success) { Error($"malformed note: '{line}'"); continue; }
            if (!int.TryParse(m.Groups[1].Value, out var beat) || !int.TryParse(m.Groups[2].Value, out var length) || !int.TryParse(m.Groups[3].Value, out var pitch))
            { Error("number out of range"); continue; }
            if (length < 0) { Error($"negative note length {length}"); continue; }
            if (length == 0) Warn("zero-length note");
            raw.Add((beat + relativeBase, length, pitch, m.Groups[4].Value, kind.Value, phrase));
        }

        lineNo = 0;
        if (!ended) c.Issues.Add(new(Severity.Warning, "missing end marker 'E'; the file may be truncated"));
        if (c.Header("BPM") is var b && Number(b) is { } head && head > 0) c.Bpm = head;
        else c.Issues.Add(new(Severity.Error, $"#BPM is missing or invalid ('{b}')"));
        if (c.Header("GAP") is { Length: > 0 } g)
        {
            if (Number(g) is { } gap) c.GapMs = gap;
            else c.Issues.Add(new(Severity.Error, $"#GAP is invalid ('{g}')"));
        }
        foreach (var required in new[] { "TITLE", "ARTIST" })
            if (c.Header(required).Length == 0) c.Issues.Add(new(Severity.Warning, $"#{required} is missing"));
        if (raw.Count == 0) c.Issues.Add(new(Severity.Error, "no notes found"));
        if (c.Bpm is null) return c;

        // UltraStar beats are quarter-beats of the header BPM.
        tempoChanges.Sort();
        double Seconds(double beat)
        {
            double t = c.GapMs / 1000, at = 0, bpm = c.Bpm.Value;
            foreach (var ch in tempoChanges.TakeWhile(ch => ch.Beat < beat))
            {
                t += (ch.Beat - at) * 60 / (bpm * 4);
                (at, bpm) = (ch.Beat, ch.Bpm);
            }
            return t + (beat - at) * 60 / (bpm * 4);
        }

        string previousText = "";
        int previousPhrase = -1, previousEnd = int.MinValue;
        foreach (var n in raw)
        {
            if (n.Beat < previousEnd) c.Issues.Add(new(Severity.Warning, $"note at beat {n.Beat} overlaps the previous note", Seconds(n.Beat)));
            var wordStart = n.Phrase != previousPhrase || n.Text.StartsWith(' ') || previousText.EndsWith(' ');
            if (n.Text.Trim() == "~") wordStart = false;
            c.Syllables.Add(new(Seconds(n.Beat), Seconds(n.Beat + n.Length), n.Text, n.Pitch, n.Kind, wordStart, n.Phrase));
            (previousText, previousPhrase, previousEnd) = (n.Text, n.Phrase, n.Beat + n.Length);
        }
        c.Syllables.Sort((x, y) => x.Start.CompareTo(y.Start));
        return c;
    }

    /// <summary>LRC gives line timing only, so each line becomes one phrase-level event.</summary>
    public static SourceChart ParseLrc(string text)
    {
        var c = new SourceChart();
        var found = new List<(double Time, string Text)>();
        double offset = 0;
        foreach (var line in text.Split('\n'))
        {
            var o = Regex.Match(line, @"^\[offset:\s*([+-]?\d+)\]");
            if (o.Success) offset = -double.Parse(o.Groups[1].Value, CultureInfo.InvariantCulture) / 1000;
            var stamps = Regex.Matches(line, @"\[(\d+):(\d+(?:\.\d+)?)\]");
            var words = Regex.Replace(line, @"\[[^\]]*\]|<[^>]*>", "").Trim();
            foreach (Match s in stamps)
                found.Add((int.Parse(s.Groups[1].Value) * 60 + double.Parse(s.Groups[2].Value, CultureInfo.InvariantCulture), words));
        }
        found.Sort();
        for (int i = 0; i < found.Count; i++)
            if (found[i].Text.Length > 0)
            {
                var start = found[i].Time + offset;
                var end = i + 1 < found.Count ? found[i + 1].Time + offset : start + 4;
                c.Syllables.Add(new(start, end, found[i].Text, 0, SyllableKind.Line, true, i));
            }
        if (c.Syllables.Count == 0) c.Issues.Add(new(Severity.Error, "no timed lyric lines found"));
        return c;
    }

    static double? Number(string s) =>
        double.TryParse(s.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;

    [GeneratedRegex(@"^.\s*(-?\d+)\s+(-?\d+)\s+(-?\d+) ?(.*)$")]
    private static partial Regex NoteLine();
}
