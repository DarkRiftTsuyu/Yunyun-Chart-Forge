using System.Diagnostics;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace ChartForge.Core;

public static class Ffmpeg
{
    static string Exe(string name)
    {
        var local = Path.Combine(AppContext.BaseDirectory, name + ".exe");
        return File.Exists(local) ? local : name;
    }

    static byte[] Run(string exe, IEnumerable<string> args)
    {
        var info = new ProcessStartInfo(Exe(exe))
        { RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 };
        foreach (var a in args) info.ArgumentList.Add(a);
        Process process;
        try { process = Process.Start(info)!; }
        catch (System.ComponentModel.Win32Exception) { throw new InvalidOperationException($"{exe} was not found. Install FFmpeg and add it to PATH."); }
        using (process)
        {
            var error = process.StandardError.ReadToEndAsync();
            var output = new MemoryStream();
            process.StandardOutput.BaseStream.CopyTo(output);
            process.WaitForExit();
            if (process.ExitCode != 0) throw new InvalidOperationException($"{exe} failed: {error.Result.Trim()}");
            return output.ToArray();
        }
    }

    public static float[] Decode(string path, int rate = Analyzer.Rate)
    {
        var bytes = Run("ffmpeg", ["-v", "error", "-i", path, "-vn", "-ac", "1", "-ar", rate.ToString(), "-f", "f32le", "pipe:1"]);
        var samples = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, samples, 0, samples.Length * 4);
        return samples;
    }

    public static void ToOgg(string source, string target) =>
        Run("ffmpeg", ["-v", "error", "-y", "-i", source, "-vn", "-map_metadata", "-1", "-ac", "2", "-ar", "44100", "-c:a", "libvorbis", "-q:a", "6", target]);

    public static void ToWav(string source, string target) =>
        Run("ffmpeg", ["-v", "error", "-y", "-i", source, "-vn", "-ac", "2", "-ar", "44100", "-c:a", "pcm_s16le", target]);

    public static void ToIcon(string source, string target) =>
        Run("ffmpeg", ["-v", "error", "-y", "-i", source, "-vf",
            "scale=180:80:force_original_aspect_ratio=decrease,format=rgba,pad=180:80:(ow-iw)/2:(oh-ih)/2:color=black@0", "-frames:v", "1", target]);

    static JsonDocument Probe(string path) => JsonDocument.Parse(Run("ffprobe",
        ["-v", "error", "-show_entries", "format=duration:format_tags:stream=codec_name,codec_type", "-of", "json", path]));

    public static Dictionary<string, string> Tags(string path)
    {
        using var doc = Probe(path);
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (doc.RootElement.GetProperty("format").TryGetProperty("tags", out var t))
            foreach (var p in t.EnumerateObject()) tags[p.Name] = p.Value.ToString();
        return tags;
    }

    public static (string Codec, double Duration) AudioInfo(string path)
    {
        using var doc = Probe(path);
        var codec = doc.RootElement.GetProperty("streams").EnumerateArray()
            .Where(s => s.GetProperty("codec_type").GetString() == "audio").Select(s => s.GetProperty("codec_name").GetString()).FirstOrDefault() ?? "";
        var duration = double.Parse(doc.RootElement.GetProperty("format").GetProperty("duration").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        return (codec, duration);
    }
}

public enum Band { Low, Mid, High }

public record Onset(double Time, double Strength, Band Band);
public record Span(double Start, double End);
public record Section(double Start, double End, double Intensity, string Label);

public class Analysis
{
    public double Duration { get; set; }
    public double AudioBpm { get; set; }
    /// <summary>0..1: how much stronger the audio is on the chosen beats than elsewhere.</summary>
    public double TempoConfidence { get; set; }
    public double DriftMs { get; set; }
    /// <summary>Which beat of the grid (0..3) starts a bar.</summary>
    public int BarShift { get; set; }
    public List<Onset> Instrumental { get; set; } = [];
    public List<Onset> Vocal { get; set; } = [];
    public List<Span> VocalPhrases { get; set; } = [];
    /// <summary>MIDI pitch every <see cref="Analyzer.PitchHop"/> seconds; 0 = unvoiced.</summary>
    public float[] Pitch { get; set; } = [];
    public List<Section> Sections { get; set; } = [];
    /// <summary>For each bar, the index of the first bar with a similar rhythm.</summary>
    public int[] BarPatterns { get; set; } = [];
    /// <summary>Peak levels, <see cref="Analyzer.PeaksPerSecond"/> per second.</summary>
    public byte[] VocalWave { get; set; } = [];
    public byte[] InstrumentalWave { get; set; } = [];
    public double LyricOffsetMs { get; set; }
    public double LyricMatch { get; set; }
    public List<Issue> Issues { get; set; } = [];
}

public static class Analyzer
{
    public const int Rate = 22050, Frame = 1024, Hop = 256, PeaksPerSecond = 100;
    public const double PitchHop = 0.02;
    const double HopSeconds = (double)Hop / Rate;

    public static void Analyze(Project p, IProgress<string>? progress = null)
    {
        var song = p.PathOf(Role.Song) ?? throw new InvalidOperationException("No song audio assigned.");
        progress?.Report("Decoding audio");
        var mix = Ffmpeg.Decode(song);
        if (mix.Length < Rate * 5) throw new InvalidOperationException("The song is shorter than five seconds.");
        var instrumental = p.PathOf(Role.Instrumental) is { } i ? Ffmpeg.Decode(i) : mix;
        var vocalStem = p.PathOf(Role.Vocals) is { } v ? Ffmpeg.Decode(v) : null;
        var a = new Analysis { Duration = (double)mix.Length / Rate };
        foreach (var (stem, name) in new[] { (instrumental, "instrumental"), (vocalStem ?? mix, "vocal") })
            if (Math.Abs((double)stem.Length / Rate - a.Duration) > 1)
                a.Issues.Add(new(Severity.Warning, $"the {name} stem length differs from the song by more than a second; it may not line up"));

        progress?.Report("Detecting onsets");
        var (envelope, onsets) = DetectOnsets(instrumental);
        a.Instrumental = onsets;
        a.InstrumentalWave = Peaks(instrumental);

        progress?.Report("Finding tempo and beats");
        FitTempo(p, a, envelope);

        progress?.Report("Analysing vocals");
        var voice = vocalStem ?? mix;
        a.VocalWave = Peaks(voice);
        if (vocalStem != null)
        {
            a.VocalPhrases = Activity(voice);
            // Without a stem these would describe the whole band, so they stay empty.
            a.Vocal = DetectOnsets(voice).Onsets.Where(o => a.VocalPhrases.Any(s => o.Time >= s.Start - 0.05 && o.Time <= s.End)).ToList();
            a.Pitch = Pitches(voice, a.VocalPhrases);
        }
        else if (p.Syllables.Count > 0)
            a.VocalPhrases = p.Syllables.GroupBy(s => s.Phrase).Select(g => new Span(g.Min(s => s.Start), g.Max(s => s.End))).ToList();
        if (p.Syllables.Count > 0 && vocalStem != null) CheckLyrics(p, a);

        progress?.Report("Finding sections and patterns");
        Structure(p.Tempo, a, instrumental, envelope);
        p.Analysis = a;
    }

    // ---- onsets ----

    static void Fft(Complex[] x)
    {
        int n = x.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            int bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) (x[i], x[j]) = (x[j], x[i]);
        }
        for (int len = 2; len <= n; len <<= 1)
        {
            var step = Complex.FromPolarCoordinates(1, -2 * Math.PI / len);
            for (int i = 0; i < n; i += len)
            {
                var w = Complex.One;
                for (int k = 0; k < len / 2; k++, w *= step)
                {
                    var u = x[i + k];
                    var t = x[i + k + len / 2] * w;
                    x[i + k] = u + t;
                    x[i + k + len / 2] = u - t;
                }
            }
        }
    }

    /// <summary>Band-split log spectral flux. Frame t is centred on sample t * Hop.</summary>
    public static (float[] Envelope, List<Onset> Onsets) DetectOnsets(float[] x)
    {
        int frames = x.Length / Hop + 1, bins = Frame / 2;
        var window = Enumerable.Range(0, Frame).Select(i => 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / Frame)).ToArray();
        int lowEnd = 150 * Frame / Rate + 1, midEnd = 2500 * Frame / Rate;
        var flux = new[] { new float[frames], new float[frames], new float[frames] };
        var previous = new double[bins];
        var buffer = new Complex[Frame];
        for (int t = 0; t < frames; t++)
        {
            for (int i = 0; i < Frame; i++)
            {
                int s = t * Hop - Frame / 2 + i;
                buffer[i] = s >= 0 && s < x.Length ? x[s] * window[i] : 0;
            }
            Fft(buffer);
            for (int k = 1; k < bins; k++)
            {
                var m = Math.Log(1 + 100 * buffer[k].Magnitude);
                if (t > 0 && m > previous[k]) flux[k < lowEnd ? 0 : k < midEnd ? 1 : 2][t] += (float)(m - previous[k]);
                previous[k] = m;
            }
        }
        foreach (var f in flux)
        {
            var scale = Percentile(f, 0.98);
            if (scale > 0) for (int t = 0; t < frames; t++) f[t] /= scale;
        }
        var envelope = new float[frames];
        for (int t = 0; t < frames; t++) envelope[t] = (flux[0][t] + flux[1][t] + flux[2][t]) / 3;

        // Peak picking against a local mean, so quiet passages keep their own accents.
        var prefix = new double[frames + 1];
        for (int t = 0; t < frames; t++) prefix[t + 1] = prefix[t] + envelope[t];
        var onsets = new List<Onset>();
        int radius = (int)(0.25 / HopSeconds), lastFrame = -100;
        for (int t = 1; t < frames - 1; t++)
        {
            bool peak = true;
            for (int k = Math.Max(0, t - 3); k <= Math.Min(frames - 1, t + 3); k++) if (envelope[k] > envelope[t]) { peak = false; break; }
            if (!peak || t - lastFrame < (int)(0.05 / HopSeconds)) continue;
            int lo = Math.Max(0, t - radius), hi = Math.Min(frames, t + radius);
            var mean = (prefix[hi] - prefix[lo]) / (hi - lo);
            if (envelope[t] < mean * 1.25 + 0.08) continue;
            var band = flux[0][t] >= flux[1][t] && flux[0][t] >= flux[2][t] ? Band.Low : flux[1][t] >= flux[2][t] ? Band.Mid : Band.High;
            onsets.Add(new(t * HopSeconds, Math.Min(1, envelope[t]), band));
            lastFrame = t;
        }
        return (envelope, onsets);
    }

    static float Percentile(float[] values, double q)
    {
        if (values.Length == 0) return 0;
        var sorted = (float[])values.Clone();
        Array.Sort(sorted);
        return sorted[(int)((sorted.Length - 1) * q)];
    }

    // ---- tempo ----

    static double At(float[] e, double seconds)
    {
        var f = seconds / HopSeconds;
        int i = (int)f;
        return i < 0 || i + 1 >= e.Length ? 0 : e[i] + (e[i + 1] - e[i]) * (f - i);
    }

    static double Comb(float[] e, double bpm, double phase, double from, double to)
    {
        double beat = 60 / bpm, sum = 0;
        int n = 0;
        for (var t = phase + Math.Ceiling((from - phase) / beat) * beat; t < to; t += beat, n++) sum += At(e, t);
        return n == 0 ? 0 : sum / n;
    }

    static (double Bpm, double Phase, double Score) Search(float[] e, double low, double high, double step, double duration)
    {
        (double, double, double) best = (low, 0, -1);
        for (var bpm = low; bpm <= high + 1e-9; bpm += step)
            for (double phase = 0; phase < 60 / bpm; phase += 0.005)
            {
                var s = Comb(e, bpm, phase, 0, duration);
                if (s > best.Item3) best = (bpm, phase, s);
            }
        return best;
    }

    public static double EstimateBpm(float[] e)
    {
        double bestBpm = 120, bestScore = -1;
        var mean = e.Length == 0 ? 0 : e.Average();
        for (double bpm = 70; bpm <= 180; bpm += 0.5)
        {
            double lag = 60 / bpm / HopSeconds, score = 0;
            for (int m = 1; m <= 4; m++)
            {
                double sum = 0;
                var shift = lag * m;
                int whole = (int)shift;
                var frac = shift - whole;
                for (int t = 0; t + whole + 1 < e.Length; t++)
                    sum += (e[t] - mean) * (e[t + whole] * (1 - frac) + e[t + whole + 1] * frac - mean);
                score += sum / Math.Max(1, e.Length - whole);
            }
            // Mild preference for moderate tempi resolves half/double ambiguity.
            score *= Math.Exp(-0.5 * Math.Pow(Math.Log2(bpm / 115) / 0.9, 2));
            if (score > bestScore) (bestBpm, bestScore) = (bpm, score);
        }
        return bestBpm;
    }

    public static double Fold(double bpm)
    {
        while (bpm > 180) bpm /= 2;
        while (bpm < 70) bpm *= 2;
        return bpm;
    }

    static void FitTempo(Project p, Analysis a, float[] e)
    {
        a.AudioBpm = EstimateBpm(e);
        var seed = a.AudioBpm;
        if (p.SourceBpm is { } source)
        {
            seed = Fold(source);
            var ratio = a.AudioBpm / seed;
            if (new[] { 0.5, 2.0 / 3, 1, 1.5, 2 }.All(r => Math.Abs(ratio / r - 1) > 0.03))
                a.Issues.Add(new(Severity.Warning, $"source BPM {source:0.##} (beat tempo {seed:0.##}) disagrees with the audio estimate {a.AudioBpm:0.#}; check beat lines"));
        }
        var coarse = Search(e, seed * 0.992, seed * 1.008, seed * 0.0005, a.Duration);
        var fine = Search(e, coarse.Bpm * 0.9995, coarse.Bpm * 1.0005, coarse.Bpm * 0.00005, a.Duration);
        p.Tempo = new Tempo { Bpm = Math.Round(fine.Bpm, 3), Offset = Math.Round(fine.Phase, 4) };
        var mean = e.Average();
        a.TempoConfidence = Math.Clamp((fine.Score / Math.Max(1e-6, mean) - 1) / 2, 0, 1);
        if (a.TempoConfidence < 0.25) a.Issues.Add(new(Severity.Warning, "weak beat: the tempo grid is uncertain"));

        // Drift: how far the locally best phase wanders from the global grid.
        var drifts = new List<double>();
        var beat = p.Tempo.Beat;
        for (double from = 0; from + 20 <= a.Duration; from += 20)
        {
            double bestShift = 0, best = -1;
            for (var s = -beat / 4; s <= beat / 4; s += 0.005)
            {
                var score = Comb(e, p.Tempo.Bpm, p.Tempo.Offset + s, from, from + 20);
                if (score > best) (best, bestShift) = (score, s);
            }
            if (best > mean * 1.5) drifts.Add(Math.Abs(bestShift) * 1000);
        }
        drifts.Sort();
        a.DriftMs = drifts.Count == 0 ? 0 : drifts[(int)((drifts.Count - 1) * 0.9)];
        if (a.DriftMs > 20) FollowDrift(p.Tempo, a);

        var bar = new double[4];
        for (int n = 0; p.Tempo.Offset + n * beat < a.Duration; n++)
        {
            var t = p.Tempo.Offset + n * beat;
            bar[n % 4] += At(e, t);
        }
        a.BarShift = Array.IndexOf(bar, bar.Max());
    }

    /// <summary>
    /// Bends the grid after a performance that was not played to a click: one tempo per four bars,
    /// kept only when it brings the onsets clearly closer to the grid.
    /// shortcut: follows gradual drift and small changes, not an abrupt switch to a very different tempo.
    /// </summary>
    static void FollowDrift(Tempo tempo, Analysis a)
    {
        const int Beats = 16;
        var strong = a.Instrumental.Where(o => o.Strength > 0.35).Select(o => o.Time).ToList();
        if (strong.Count == 0) return;
        double step = tempo.Beat / 4, block = Beats * tempo.Beat;
        double Error(Tempo t) => strong.Average(x => Math.Abs(x - t.Seconds(Math.Round(t.TickAt(x) / 120) * 120)));

        int anchors = (int)((a.Duration - tempo.Offset) / block) + 2;
        var shift = new double[anchors];
        double last = 0;
        for (int k = 0; k < anchors; k++)
        {
            var centre = tempo.Offset + k * block;
            // Track gradual drift from onsets near the 8th-note grid as the previous anchor left it.
            // Anything further away is an off-beat note, and following it would slide the beat.
            var near = strong.Where(t => Math.Abs(t - centre) < block / 2)
                .Select(t => Math.IEEERemainder(t - tempo.Offset - last, tempo.Beat / 2)).Where(r => Math.Abs(r) < step / 2).Order().ToList();
            if (near.Count >= 8) last += near[near.Count / 2];
            shift[k] = last;
        }
        var smooth = shift.Select((v, k) =>
            new[] { shift[Math.Max(0, k - 1)], v, shift[Math.Min(anchors - 1, k + 1)] }.Order().ElementAt(1) * 0.5 + v * 0.5).ToArray();

        var bent = new Tempo { Offset = Math.Round(tempo.Offset + smooth[0], 4) };
        for (int k = 0; k + 1 < anchors; k++)
        {
            var bpm = Math.Round(Beats * 60 / (block + smooth[k + 1] - smooth[k]), 3);
            if (k == 0) bent.Bpm = bpm;
            else bent.Changes.Add(new(k * Beats * Tempo.Tpqn, bpm));
        }
        double before = Error(tempo), after = Error(bent);
        if (after > before * 0.85)
        {
            if (a.DriftMs > 40) a.Issues.Add(new(Severity.Warning, $"tempo wanders up to about {a.DriftMs:0} ms and could not be followed; check the beat lines"));
            return;
        }
        a.Issues.Add(new(Severity.Info, $"tempo drift followed with {bent.Changes.Count} tempo changes (mean grid error {before * 1000:0} ms to {after * 1000:0} ms)"));
        (tempo.Offset, tempo.Bpm, tempo.Changes) = (bent.Offset, bent.Bpm, bent.Changes);
    }

    // ---- vocals ----

    static byte[] Peaks(float[] x)
    {
        int size = Rate / PeaksPerSecond;
        var peaks = new byte[x.Length / size + 1];
        for (int i = 0; i < x.Length; i++) peaks[i / size] = Math.Max(peaks[i / size], (byte)Math.Min(255, Math.Abs(x[i]) * 255));
        return peaks;
    }

    static List<Span> Activity(float[] x)
    {
        int size = Rate / 50;
        var rms = new float[x.Length / size];
        for (int f = 0; f < rms.Length; f++)
        {
            double sum = 0;
            for (int i = f * size; i < (f + 1) * size; i++) sum += x[i] * x[i];
            rms[f] = (float)Math.Sqrt(sum / size);
        }
        var threshold = Math.Max(0.005f, Percentile(rms, 0.95) * 0.1f);
        var spans = new List<Span>();
        for (int f = 0; f < rms.Length; f++)
        {
            if (rms[f] < threshold) continue;
            double start = f * 0.02, end = start + 0.02;
            if (spans.Count > 0 && start - spans[^1].End < 0.3) spans[^1] = spans[^1] with { End = end };
            else spans.Add(new(start, end));
        }
        spans.RemoveAll(s => s.End - s.Start < 0.12);
        return spans;
    }

    /// <summary>YIN pitch tracking on the vocal stem, only inside vocal activity.</summary>
    static float[] Pitches(float[] x, List<Span> phrases)
    {
        int step = (int)(PitchHop * Rate), window = 1024, minLag = Rate / 900, maxLag = Rate / 70;
        var pitch = new float[x.Length / step];
        Parallel.For(0, pitch.Length, f =>
        {
            var t = f * PitchHop;
            int start = f * step;
            if (start + window + maxLag >= x.Length || !phrases.Any(s => t >= s.Start && t <= s.End)) return;
            var d = new double[maxLag + 1];
            double running = 0, previous = 1;
            bool dipping = false;
            for (int lag = 1; lag <= maxLag; lag++)
            {
                double sum = 0;
                for (int i = 0; i < window; i++) { double q = x[start + i] - x[start + i + lag]; sum += q * q; }
                running += sum;
                d[lag] = running > 0 ? sum * lag / running : 1;
                if (lag <= minLag) continue;
                if (dipping && d[lag] > previous) { pitch[f] = (float)(69 + 12 * Math.Log2((double)Rate / (lag - 1) / 440)); return; }
                dipping = d[lag] < 0.15;
                previous = d[lag];
            }
        });
        return pitch;
    }

    static void CheckLyrics(Project p, Analysis a)
    {
        var offsets = new List<double>();
        var heads = p.Syllables.Where(s => !s.Continuation && s.Kind != SyllableKind.Line).ToList();
        foreach (var s in heads)
        {
            var near = a.Vocal.Where(o => Math.Abs(o.Time - s.Start) < 0.15).OrderBy(o => Math.Abs(o.Time - s.Start)).FirstOrDefault();
            if (near != null) offsets.Add((near.Time - s.Start) * 1000);
        }
        if (heads.Count > 0)
        {
            a.LyricMatch = (double)offsets.Count / heads.Count;
            offsets.Sort();
            a.LyricOffsetMs = offsets.Count > 0 ? offsets[offsets.Count / 2] : 0;
        }
        var outside = p.Syllables.Where(s => !a.VocalPhrases.Any(v => s.Start < v.End && s.End > v.Start)).ToList();
        foreach (var s in outside.Take(10))
            a.Issues.Add(new(Severity.Warning, $"lyric '{s.Text.Trim()}' has no audible vocal; check its timing", s.Start));
        if (outside.Count > p.Syllables.Count / 5)
            a.Issues.Add(new(Severity.Warning, $"{outside.Count} of {p.Syllables.Count} syllables fall outside vocal activity; the chart's #GAP may be wrong for this audio"));
        if (Math.Abs(a.LyricOffsetMs) > 60)
            a.Issues.Add(new(Severity.Warning, $"lyrics are typically {a.LyricOffsetMs:0} ms from the audible onsets"));
    }

    // ---- structure ----

    static void Structure(Tempo tempo, Analysis a, float[] x, float[] e)
    {
        double BarStart(int b) => tempo.Seconds((b * 4 + a.BarShift - 4) * Tempo.Tpqn);
        int bars = Math.Max(1, (int)Math.Ceiling((tempo.TickAt(a.Duration) / Tempo.Tpqn - a.BarShift + 4) / 4));
        var energy = new double[bars];
        var shapes = new double[bars][];
        for (int b = 0; b < bars; b++)
        {
            double start = BarStart(b), barSeconds = BarStart(b + 1) - start, sum = 0;
            int lo = Math.Max(0, (int)(start * Rate)), hi = Math.Min(x.Length, (int)((start + barSeconds) * Rate));
            for (int i = lo; i < hi; i++) sum += x[i] * x[i];
            energy[b] = hi > lo ? Math.Sqrt(sum / (hi - lo)) : 0;
            shapes[b] = Enumerable.Range(0, 16).Select(s => At(e, start + s * barSeconds / 16)).ToArray();
        }
        var loud = Math.Max(1e-9, energy.OrderBy(v => v).ElementAt((int)(bars * 0.95)));

        a.BarPatterns = new int[bars];
        for (int b = 0; b < bars; b++)
        {
            a.BarPatterns[b] = b;
            for (int k = 0; k < b; k++)
                if (a.BarPatterns[k] == k && Cosine(shapes[b], shapes[k]) > 0.92) { a.BarPatterns[b] = k; break; }
        }

        // Sections: merge four-bar blocks whose loudness is alike.
        var blocks = new List<(int From, int To, double Level)>();
        for (int b = 0; b < bars; b += 4)
        {
            int to = Math.Min(bars, b + 4);
            var level = Math.Min(1, energy[b..to].Average() / loud);
            if (blocks.Count > 0 && Math.Abs(blocks[^1].Level - level) < 0.12)
            {
                var last = blocks[^1];
                blocks[^1] = (last.From, to, (last.Level * (last.To - last.From) + level * (to - b)) / (to - last.From));
            }
            else blocks.Add((b, to, level));
        }
        a.Sections = blocks.Select((s, i) => new Section(
            Math.Max(0, BarStart(s.From)), Math.Min(a.Duration, BarStart(s.To)), s.Level,
            $"{i + 1}. {(s.Level > 0.75 ? "high" : s.Level > 0.45 ? "medium" : "low")}")).Where(s => s.End > s.Start).ToList();
    }

    static double Cosine(double[] a, double[] b)
    {
        double dot = 0, x = 0, y = 0;
        for (int i = 0; i < a.Length; i++) { dot += a[i] * b[i]; x += a[i] * a[i]; y += b[i] * b[i]; }
        return x > 0 && y > 0 ? dot / Math.Sqrt(x * y) : 0;
    }
}
