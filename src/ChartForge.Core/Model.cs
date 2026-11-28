namespace ChartForge.Core;

public enum Severity { Info, Warning, Error }

public record Issue(Severity Severity, string Message, double? Time = null)
{
    public override string ToString() => $"{Severity}: {Message}" + (Time is { } t ? $" (at {TimeSpan.FromSeconds(t):m\\:ss\\.ff})" : "");
}

public enum Role { Ignored, Song, Vocals, Instrumental, Chart, Lyrics, Cover, Background, Video, Metadata }

public class Asset
{
    public string Path { get; set; } = "";
    public Role Role { get; set; }
}

public class SongMeta
{
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public string ListArtist { get; set; } = "";
    public string Lyricist { get; set; } = "";
    public string Composer { get; set; } = "";
    public string Arranger { get; set; } = "";
    public string Editor { get; set; } = "Chart Forge";
    public string Year { get; set; } = "";
    public string Language { get; set; } = "";
    public string Creator { get; set; } = "";
}

public enum SyllableKind { Normal, Golden, Freestyle, Line }

/// <summary>Source lyric/note event normalised to seconds. Pitch is melodic contour only, never a lane.</summary>
public record Syllable(double Start, double End, string Text, int Pitch, SyllableKind Kind, bool WordStart, int Phrase)
{
    public bool Continuation => Text.Trim() == "~";
}

public record TempoChange(int Tick, double Bpm);

/// <summary>The game's own timing formula: seconds = offset + ticks / 480 * 60 / bpm, summed over tempo segments.</summary>
public class Tempo
{
    public const int Tpqn = 480;
    public double Bpm { get; set; } = 120;
    public double Offset { get; set; }
    /// <summary>Later tempo changes, sorted by tick. <see cref="Bpm"/> is the initial and typical tempo.</summary>
    public List<TempoChange> Changes { get; set; } = [];
    public double Seconds(double tick)
    {
        double time = Offset, at = 0, bpm = Bpm;
        foreach (var c in Changes)
        {
            if (c.Tick > tick) break;
            time += (c.Tick - at) / Tpqn * 60 / bpm;
            (at, bpm) = (c.Tick, c.Bpm);
        }
        return time + (tick - at) / Tpqn * 60 / bpm;
    }
    public double TickAt(double seconds)
    {
        double time = Offset, at = 0, bpm = Bpm;
        foreach (var c in Changes)
        {
            var next = time + (c.Tick - at) / Tpqn * 60 / bpm;
            if (next > seconds) break;
            (time, at, bpm) = (next, c.Tick, c.Bpm);
        }
        return at + (seconds - time) * bpm / 60 * Tpqn;
    }
    public double Beat => 60 / Bpm;
}

public enum NoteKind { Single, Hold, Rush }

public class Note
{
    public int Tick { get; set; }
    public int Lane { get; set; }
    public NoteKind Kind { get; set; }
    public int Duration { get; set; }
    public bool Manual { get; set; }
    public double Confidence { get; set; } = 1;
    public string Source { get; set; } = "";
    public int End => Tick + (Kind == NoteKind.Single ? 0 : Duration);
    public int Width => Kind == NoteKind.Rush ? 2 : 1;
    public bool Covers(int lane) => lane >= Lane && lane < Lane + Width;
    public Note Clone() => (Note)MemberwiseClone();
}

public class Chart
{
    public int Slot { get; set; }
    public int Difficulty { get; set; }
    public List<Note> Notes { get; set; } = [];
}

public static class Slots
{
    public static readonly int[] All = [1, 3, 4, 5];
    public static string Name(int slot) => slot switch { 1 => "Easy", 3 => "Normal", 4 => "Hard", 5 => "Expert", _ => "LV" + slot };
}

public enum GenerationMode { Balanced, Vocal, Instrumental }

public class Project
{
    public string Folder { get; set; } = "";
    public List<Asset> Assets { get; set; } = [];
    public SongMeta Meta { get; set; } = new();
    public List<Syllable> Syllables { get; set; } = [];
    /// <summary>BPM claimed by the source chart or tags; verified against audio, not trusted.</summary>
    public double? SourceBpm { get; set; }
    public Tempo Tempo { get; set; } = new();
    public Analysis? Analysis { get; set; }
    public Dictionary<int, Chart> Charts { get; set; } = [];
    public GenerationMode Mode { get; set; }
    public List<Issue> Issues { get; set; } = [];

    public string? PathOf(Role role) => Assets.FirstOrDefault(a => a.Role == role)?.Path;
}
