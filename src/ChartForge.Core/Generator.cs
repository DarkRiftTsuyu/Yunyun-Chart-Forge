namespace ChartForge.Core;

/// <summary>Per-difficulty limits, taken from medians of the official charts (docs/FORMAT-RESEARCH.md).</summary>
public record Profile(int Slot, double Nps, double PeakNps, double MinGap, double LaneGap, int Grid,
    double ChordRate, double HoldRate, int MinHold, double DuringHold, int Rushes, int MinDifficulty, int MaxDifficulty)
{
    public static Profile For(int slot) => slot switch
    {
        1 => new(1, 1.66, 3.0, 0.34, 0.34, 480, 0.17, 0.12, 960, 0, 1, 1, 4),
        3 => new(3, 3.26, 5.5, 0.17, 0.19, 240, 0.20, 0.12, 480, 0, 2, 4, 7),
        4 => new(4, 5.55, 8.6, 0.105, 0.17, 120, 0.28, 0.12, 480, 0.015, 1, 7, 11),
        5 => new(5, 8.58, 13.2, 0.085, 0.11, 120, 0.42, 0.13, 240, 0.086, 2, 11, 15),
        _ => throw new ArgumentOutOfRangeException(nameof(slot), "The game shows level slots 1, 3, 4 and 5 only.")
    };
}

public static class Generator
{
    class Event
    {
        public int Tick;
        public double Weight, Sustain, Pitch, Confidence;
        public Band Band = Band.Mid;
        public bool Vocal, Golden;
    }

    static readonly (int, int)[] ChordPairs = [(2, 5), (3, 4), (4, 5), (2, 3), (3, 5), (2, 4)];

    public static Chart Generate(Project p, int slot, GenerationMode mode)
    {
        var a = p.Analysis ?? throw new InvalidOperationException("Analyse the song before generating.");
        var profile = Profile.For(slot);
        var tempo = p.Tempo;
        var events = Select(Events(p, mode, profile), a, tempo, profile);
        var notes = Place(events, a, tempo, profile);
        var chart = new Chart { Slot = slot, Notes = notes };
        chart.Difficulty = Rate(chart, tempo);
        return chart;
    }

    /// <summary>Replaces automatic notes between two times; hand-edited notes stay exactly as they were.</summary>
    public static void Regenerate(Project p, int slot, double from, double to)
    {
        var fresh = Generate(p, slot, p.Mode);
        var chart = p.Charts[slot];
        bool Inside(Note n) => p.Tempo.Seconds(n.Tick) >= from && p.Tempo.Seconds(n.Tick) < to;
        var kept = chart.Notes.Where(n => n.Manual || !Inside(n)).ToList();
        var added = fresh.Notes.Where(n => Inside(n) && !kept.Any(k => Conflicts(k, n))).ToList();
        chart.Notes = [.. kept.Concat(added).OrderBy(n => n.Tick).ThenBy(n => n.Lane)];
        chart.Difficulty = Rate(chart, p.Tempo);
    }

    /// <summary>Two notes conflict when they share a lane and their spans touch.</summary>
    public static bool Conflicts(Note x, Note y) =>
        Enumerable.Range(x.Lane, x.Width).Any(y.Covers) && x.Tick <= y.End && y.Tick <= x.End;

    public static int Rate(Chart c, Tempo tempo)
    {
        var profile = Profile.For(c.Slot);
        if (c.Notes.Count < 2) return profile.MinDifficulty;
        var span = tempo.Seconds(c.Notes.Max(n => n.End)) - tempo.Seconds(c.Notes.Min(n => n.Tick));
        var relative = Math.Clamp((c.Notes.Count / Math.Max(1, span) / profile.Nps - 0.5), 0, 1);
        return (int)Math.Round(profile.MinDifficulty + relative * (profile.MaxDifficulty - profile.MinDifficulty));
    }

    // ---- 1. musical events ----

    static List<Event> Events(Project p, GenerationMode mode, Profile profile)
    {
        var a = p.Analysis!;
        var tempo = p.Tempo;
        var all = new Dictionary<int, Event>();

        bool Singing(double t) => a.VocalPhrases.Any(s => t >= s.Start - 0.1 && t <= s.End + 0.1);

        void Add(double time, double weight, bool vocal, double sustain, double pitch, Band band, bool golden, double confidence)
        {
            var singing = Singing(time);
            weight *= (mode, vocal) switch
            {
                (GenerationMode.Balanced, true) => 1.0,
                (GenerationMode.Balanced, false) => singing ? 0.5 : 0.95,
                (GenerationMode.Vocal, true) => 1.1,
                (GenerationMode.Vocal, false) => singing ? 0.12 : 0.7,
                (GenerationMode.Instrumental, true) => 0.25,
                _ => 1.0
            };
            if (time < 0 || time > a.Duration - 0.3 || tempo.TickAt(time) < -60) return;
            // Snap to the finest grid the difficulty allows; drop events that would move audibly.
            var tick = (int)Math.Round(tempo.TickAt(time) / profile.Grid) * profile.Grid;
            if (tick < 0 || Math.Abs(tempo.Seconds(tick) - time) > 0.09) return;
            tick = Math.Max(0, tick);
            var metric = tick % 1920 == 0 ? 0.25 : tick % 960 == 0 ? 0.18 : tick % 480 == 0 ? 0.12 : tick % 240 == 0 ? 0.04 : -0.08;
            var score = weight + metric * Math.Min(1, weight * 2);
            if (!all.TryGetValue(tick, out var old))
                all[tick] = new Event { Tick = tick, Weight = score, Vocal = vocal, Sustain = sustain, Pitch = pitch, Band = band, Golden = golden, Confidence = confidence };
            else
            {
                old.Sustain = Math.Max(old.Sustain, sustain);
                old.Golden |= golden;
                if (!vocal && !old.Vocal) old.Weight = Math.Max(old.Weight, score);
                else
                {
                    if (score > old.Weight) (old.Vocal, old.Pitch, old.Confidence) = (vocal, pitch, confidence);
                    if (!vocal) old.Band = band;
                    old.Weight = Math.Max(old.Weight, score) + 0.2 * Math.Min(old.Weight, score);
                }
            }
        }

        var lyrics = p.Syllables.Where(s => s.Kind != SyllableKind.Line).ToList();
        if (lyrics.Count > 0)
            for (int i = 0; i < lyrics.Count; i++)
            {
                var s = lyrics[i];
                // A syllable held through "~" continuations is one long sung note.
                var end = s.End;
                for (int k = i + 1; k < lyrics.Count && lyrics[k].Continuation && lyrics[k].Start - end < tempo.Beat / 2; k++) end = lyrics[k].End;
                var weight = s.Continuation ? 0.4 : s.WordStart ? 0.9 : 0.75;
                if (s.Kind == SyllableKind.Golden) weight *= 1.25;
                if (s.Kind == SyllableKind.Freestyle) weight *= 0.6;
                Add(s.Start, weight, true, end - s.Start, s.Pitch, Band.Mid, s.Kind == SyllableKind.Golden, s.Kind == SyllableKind.Freestyle ? 0.6 : 0.95);
            }
        else
            foreach (var o in a.Vocal)
            {
                var phrase = a.VocalPhrases.FirstOrDefault(s => o.Time >= s.Start - 0.05 && o.Time <= s.End);
                var next = a.Vocal.FirstOrDefault(v => v.Time > o.Time + 0.05)?.Time ?? double.MaxValue;
                var sustain = phrase == null ? 0 : Math.Min(next, phrase.End) - o.Time;
                var f = (int)(o.Time / Analyzer.PitchHop) + 3;
                Add(o.Time, 0.45 + 0.55 * o.Strength, true, sustain, f < a.Pitch.Length ? a.Pitch[f] : 0, Band.Mid, false, 0.5);
            }

        foreach (var o in a.Instrumental)
            Add(o.Time, 0.2 + 0.8 * o.Strength + (o.Band == Band.Low ? 0.08 : 0), false, 0, 0, o.Band, false, 0.4 + 0.5 * o.Strength);

        return [.. all.Values.OrderBy(e => e.Tick)];
    }

    // ---- 2. density ----

    static List<Event> Select(List<Event> events, Analysis a, Tempo tempo, Profile profile)
    {
        var chosen = new SortedSet<int>();
        var times = new SortedSet<double>();
        double window = tempo.Beat * 8;
        var meanIntensity = a.Sections.Count > 0 ? a.Sections.Average(s => s.Intensity) : 0.5;

        bool Fits(double t) =>
            times.GetViewBetween(t - profile.MinGap, t + profile.MinGap).Count == 0
            && times.GetViewBetween(t - 2, t + 2).Count < profile.PeakNps * 4 / (1 + profile.ChordRate);

        foreach (var group in events.GroupBy(e => (int)(tempo.Seconds(e.Tick) / window)))
        {
            var middle = (group.Key + 0.5) * window;
            var intensity = a.Sections.FirstOrDefault(s => middle >= s.Start && middle < s.End)?.Intensity ?? meanIntensity;
            var factor = Math.Clamp(1 + (intensity - meanIntensity) * 1.2, 0.55, 1.35);
            // Chords add notes later, so fewer distinct times are needed.
            var budget = (int)Math.Round(profile.Nps * window * factor / (1 + profile.ChordRate));
            foreach (var e in group.OrderByDescending(e => e.Weight).ThenBy(e => e.Tick))
            {
                if (budget <= 0 || e.Weight < 0.3) break;
                var t = tempo.Seconds(e.Tick);
                if (!Fits(t)) continue;
                times.Add(t);
                chosen.Add(e.Tick);
                budget--;
            }
        }
        return events.Where(e => chosen.Contains(e.Tick)).ToList();
    }

    // ---- 3. note types and lanes ----

    static List<Note> Place(List<Event> events, Analysis a, Tempo tempo, Profile profile)
    {
        var notes = new List<Note>();
        if (events.Count == 0) return notes;
        int barTicks = 1920;
        double gapTicks = tempo.TickAt(profile.MinGap) - tempo.TickAt(0);

        // Rush: a short mash section at the densest instrumental moments of loud parts.
        var rushes = new List<(int From, int To)>();
        int rushLength = 960;
        var candidates = events.Select(e => e.Tick / 960 * 960).Distinct().Select(from =>
            {
                double t0 = tempo.Seconds(from), t1 = tempo.Seconds(from + rushLength);
                var hits = a.Instrumental.Where(o => o.Time >= t0 && o.Time < t1).Sum(o => o.Strength);
                var singing = a.VocalPhrases.Any(s => s.Start < t1 && s.End > t0);
                var intensity = a.Sections.FirstOrDefault(s => t0 >= s.Start && t0 < s.End)?.Intensity ?? 0;
                return (From: from, Score: hits * intensity * (singing ? 0.4 : 1));
            })
            .Where(c => c.Score > 1).OrderByDescending(c => c.Score).ThenBy(c => c.From);
        foreach (var c in candidates)
        {
            if (rushes.Count >= profile.Rushes) break;
            if (rushes.Any(r => Math.Abs(tempo.Seconds(r.From) - tempo.Seconds(c.From)) < 30)) continue;
            rushes.Add((c.From, c.From + rushLength));
        }
        var margin = (int)Math.Max(240, gapTicks);
        events = events.Where(e => !rushes.Any(r => e.Tick >= r.From - margin && e.Tick <= r.To + margin)).ToList();
        foreach (var r in rushes)
            notes.Add(new Note { Tick = r.From, Lane = 3, Kind = NoteKind.Rush, Duration = r.To - r.From, Source = "accent", Confidence = 0.7 });

        // Holds go to the longest sustained notes.
        // Chords copy their note type, so budget by distinct times to keep the overall hold share on target.
        var holdBudget = (int)Math.Round(events.Count * profile.HoldRate / (1 + profile.ChordRate / 2));
        var holds = events.Where(e => e.Sustain >= tempo.Beat * profile.MinHold / 480.0 * 0.85)
            .OrderByDescending(e => e.Sustain).ThenBy(e => e.Tick).Take(holdBudget).ToHashSet();

        // Chords go to the strongest accents.
        var chordBudget = (int)Math.Round(events.Count * profile.ChordRate);
        var chords = events.OrderByDescending(e => e.Weight + (e.Golden ? 0.25 : 0) + (e.Band == Band.Low ? 0.15 : 0) + (e.Tick % 960 == 0 ? 0.2 : 0))
            .ThenBy(e => e.Tick).Take(chordBudget).ToHashSet();

        var busyUntil = new double[6];                       // last time (s) each lane is occupied
        Array.Fill(busyUntil, -10);
        var memory = new Dictionary<(int Pattern, int Position), int>();
        int lane = 3, direction = 1, heldUntil = -1, duringCount = 0, tapCount = 0;
        double previousPitch = 0;
        int previousTick = -100000;
        var removed = new HashSet<Event>();

        bool Free(int l, double t) => l is >= 2 and <= 5 && t - busyUntil[l] >= profile.LaneGap - 0.001;

        int Nearest(int wanted, double t, int except = 0)
        {
            foreach (var d in new[] { 0, direction, -direction, 2 * direction, -2 * direction, 3, -3 })
                if (wanted + d != except && Free(wanted + d, t)) return wanted + d;
            return 0;
        }

        for (int i = 0; i < events.Count; i++)
        {
            var e = events[i];
            if (removed.Contains(e)) continue;
            double t = tempo.Seconds(e.Tick);
            if (e.Tick < heldUntil)
            {
                // Taps during a hold only at the rate the official charts use them.
                if (duringCount >= tapCount * profile.DuringHold) continue;
                duringCount++;
            }

            // Phrase breaks recentre the hands.
            if (e.Tick - previousTick > barTicks) { lane = (e.Tick / barTicks) % 2 == 0 ? 3 : 4; previousPitch = 0; }

            var bar = Math.Clamp((e.Tick - a.BarShift * 480 + barTicks) / barTicks, 0, Math.Max(0, a.BarPatterns.Length - 1));
            var key = (a.BarPatterns.Length > 0 ? a.BarPatterns[bar] : bar, (e.Tick - a.BarShift * 480 + barTicks) % barTicks);
            int wanted;
            if (!e.Vocal && memory.TryGetValue(key, out var remembered)) wanted = remembered;
            else if (e.Vocal && e.Pitch != 0 && previousPitch != 0)
            {
                var interval = e.Pitch - previousPitch;
                wanted = lane + (Math.Abs(interval) < 0.5 ? 0 : Math.Sign(interval) * (Math.Abs(interval) >= 5 ? 2 : 1));
                if (wanted is < 2 or > 5) wanted = lane - Math.Sign(interval);
            }
            else if (!e.Vocal && e.Band == Band.Low) wanted = lane == 3 ? 4 : 3;
            else if (!e.Vocal && e.Band == Band.High) wanted = lane >= 4 ? 2 : 5;
            else
            {
                if (lane + direction is < 2 or > 5) direction = -direction;
                wanted = lane + direction;
            }
            var chosen = Nearest(Math.Clamp(wanted, 2, 5), t);
            if (chosen == 0) continue;
            if (chosen != lane) direction = Math.Sign(chosen - lane);
            if (!e.Vocal) memory.TryAdd(key, chosen);

            var note = new Note { Tick = e.Tick, Lane = chosen, Source = e.Vocal ? "vocal" : "instrumental", Confidence = e.Confidence };
            if (holds.Contains(e) && e.Tick >= heldUntil)
            {
                var length = (int)((tempo.TickAt(t + e.Sustain) - e.Tick) / 240) * 240;
                length = Math.Clamp(length, profile.MinHold, 1920 * 2);
                // Never run into a rush; without overlap, end before the next tap.
                var limit = rushes.Where(r => r.From > e.Tick).Select(r => r.From - margin).DefaultIfEmpty(int.MaxValue).Min();
                if (profile.DuringHold == 0)
                {
                    // Swallow the weaker events a sustained note covers, then end ahead of the next one.
                    for (int k = i + 1; k < events.Count && events[k].Tick < e.Tick + length; k++)
                        if (events[k].Weight < e.Weight + 0.2) removed.Add(events[k]);
                    var next = events.Skip(i + 1).FirstOrDefault(x => !removed.Contains(x));
                    if (next != null) limit = Math.Min(limit, next.Tick - (int)Math.Ceiling(gapTicks / 120) * 120);
                }
                length = Math.Min(length, (limit - e.Tick) / 120 * 120);
                if (length >= 240)
                {
                    note.Kind = NoteKind.Hold;
                    note.Duration = length;
                    heldUntil = e.Tick + length;
                }
            }
            notes.Add(note);
            tapCount++;
            busyUntil[chosen] = tempo.Seconds(note.End);

            if (chords.Contains(e) && e.Tick >= heldUntil - note.Duration && (note.Kind == NoteKind.Hold || e.Tick >= heldUntil))
            {
                var options = ChordPairs.Where(c => c.Item1 == chosen || c.Item2 == chosen)
                    .Select(c => c.Item1 == chosen ? c.Item2 : c.Item1).Where(l => Free(l, t)).ToList();
                if (options.Count > 0)
                {
                    var other = options[(e.Tick / 480) % Math.Min(2, options.Count)];
                    notes.Add(new Note { Tick = note.Tick, Lane = other, Kind = note.Kind, Duration = note.Duration, Source = note.Source, Confidence = note.Confidence });
                    busyUntil[other] = tempo.Seconds(note.End);
                }
            }
            (lane, previousPitch, previousTick) = (chosen, e.Vocal ? e.Pitch : previousPitch, e.Tick);
        }
        return [.. notes.OrderBy(n => n.Tick).ThenBy(n => n.Lane)];
    }
}
