using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ChartForge.Core;
using Microsoft.Win32;

namespace ChartForge.App;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}

public class Command(Action run, Func<bool>? can = null) : ICommand
{
    public bool CanExecute(object? parameter) => can?.Invoke() ?? true;
    public void Execute(object? parameter) => run();
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
}

public class AssetRow(Asset asset, Action<Asset, Role> assign) : Observable
{
    public string Name { get; } = Path.GetFileName(asset.Path);
    public string FullPath => asset.Path;
    public static Role[] Roles { get; } = Enum.GetValues<Role>();
    public Role Role { get => asset.Role; set { if (value != asset.Role) assign(asset, value); } }
}

public record Choice<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

public class MainViewModel : Observable, IDisposable
{
    readonly ProjectStore store = new();
    readonly MediaPlayer player = new();
    readonly Stopwatch clock = new();
    double clockBase;
    string? wav;
    readonly Stack<(int Slot, List<Note> Notes)> undo = new(), redo = new();

    public Project? Project { get; private set; }
    public ObservableCollection<AssetRow> Assets { get; } = [];
    public ObservableCollection<Issue> Issues { get; } = [];
    public HashSet<Note> Selection { get; } = [];
    public (double From, double To)? Range { get; set; }
    /// <summary>Raised when anything drawn on the timeline or preview changes.</summary>
    public event Action? Redraw;

    public static Choice<int>[] SlotChoices { get; } = [.. Slots.All.Select(s => new Choice<int>(s, Slots.Name(s)))];
    public static Choice<GenerationMode>[] ModeChoices { get; } =
        [new(GenerationMode.Balanced, "Balanced"), new(GenerationMode.Vocal, "Vocal-focused"), new(GenerationMode.Instrumental, "Instrumental-focused")];
    public static Choice<double>[] SpeedChoices { get; } = [new(0.5, "0.5×"), new(0.75, "0.75×"), new(1, "1×"), new(1.25, "1.25×")];
    public static Choice<int>[] SnapChoices { get; } = [new(480, "1/4"), new(240, "1/8"), new(120, "1/16"), new(160, "1/8 triplet"), new(60, "1/32")];

    public MainViewModel()
    {
        OpenCommand = new(OpenDialog, () => !Busy);
        UsdbCommand = new(OpenUsdb, () => !Busy);
        AnalyseCommand = new(async () => await Analyse(), () => !Busy && Project?.PathOf(Role.Song) != null);
        GenerateCommand = new(Generate, () => !Busy && Project?.Analysis != null);
        RegenerateCommand = new(Regenerate, () => !Busy && Project?.Analysis != null && Range != null && Chart != null);
        ExportCommand = new(ExportDialog, () => !Busy && Project?.Charts.Count > 0);
        PlayCommand = new(TogglePlay, () => wav != null);
        StopCommand = new(() => { Pause(); Position = 0; }, () => wav != null);
        UndoCommand = new(() => History(undo, redo), () => undo.Count > 0);
        RedoCommand = new(() => History(redo, undo), () => redo.Count > 0);
        DeleteCommand = new(DeleteSelection, () => Selection.Count > 0);
        player.MediaEnded += (_, _) => Pause();
        player.MediaFailed += (_, e) => Status = "Playback failed: " + e.ErrorException.Message;
    }

    public Command OpenCommand { get; }
    public Command UsdbCommand { get; }
    public Command AnalyseCommand { get; }
    public Command GenerateCommand { get; }
    public Command RegenerateCommand { get; }
    public Command ExportCommand { get; }
    public Command PlayCommand { get; }
    public Command StopCommand { get; }
    public Command UndoCommand { get; }
    public Command RedoCommand { get; }
    public Command DeleteCommand { get; }

    string status = "Drag a song folder onto this window to begin.";
    public string Status { get => status; set { status = value; Raise(); } }
    bool busy;
    public bool Busy { get => busy; private set { busy = value; Raise(); CommandManager.InvalidateRequerySuggested(); } }
    public SongMeta? Meta => Project?.Meta;
    public string Summary => Project == null ? "No song loaded"
        : $"{Project.Assets.Count(a => a.Role != Role.Ignored)} of {Project.Assets.Count} files used · {Project.Syllables.Count} timed syllables";
    public string AnalysisSummary => Project?.Analysis is not { } a ? "Not analysed yet"
        : $"{TimeSpan.FromSeconds(a.Duration):m\\:ss} · {Project.Tempo.Bpm:0.##} BPM{(Project.Tempo.Changes.Count > 0 ? " (varying)" : "")} · grid confidence {a.TempoConfidence:P0}" +
          (a.LyricMatch > 0 ? $" · lyrics heard {a.LyricMatch:P0}" : "");

    int slot = 4;
    public int Slot { get => slot; set { slot = value; Selection.Clear(); Raise(); Changed(); } }
    public Chart? Chart => Project?.Charts.GetValueOrDefault(Slot);
    public GenerationMode Mode
    {
        get => Project?.Mode ?? GenerationMode.Balanced;
        set { if (Project != null) Project.Mode = value; Raise(); }
    }
    public string ChartSummary => Chart is not { } c ? "No chart for this difficulty"
        : $"{c.Notes.Count} notes · {c.Notes.Count(n => n.Kind == NoteKind.Hold)} holds · {c.Notes.Count(n => n.Kind == NoteKind.Rush)} rush · {c.Notes.Count(n => n.Manual)} edited by hand";
    public int Difficulty
    {
        get => Chart?.Difficulty ?? 0;
        set { if (Chart != null) Chart.Difficulty = Math.Clamp(value, 1, 15); Raise(); }
    }
    public int Snap { get; set; } = 120;
    public bool Follow { get; set; } = true;
    double speed = 1;
    public double Speed
    {
        get => speed;
        set { var at = Position; speed = value; player.SpeedRatio = value; Resync(at); Raise(); }
    }
    public double Duration => Project?.Analysis?.Duration ?? (player.NaturalDuration.HasTimeSpan ? player.NaturalDuration.TimeSpan.TotalSeconds : 0);
    public IReadOnlyList<Section> Sections => Project?.Analysis?.Sections ?? [];
    public Section? CurrentSection { get => null; set { if (value != null) Position = value.Start; } }

    // ---- playback ----

    public bool Playing => clock.IsRunning;
    public double Position
    {
        get => Math.Min(Math.Max(0, Duration), clockBase + clock.Elapsed.TotalSeconds * speed);
        set
        {
            var t = Math.Clamp(value, 0, Math.Max(0, Duration));
            player.Position = TimeSpan.FromSeconds(t);
            Resync(t);
            Tick();
        }
    }
    public string TimeText => $"{TimeSpan.FromSeconds(Position):m\\:ss\\.ff} / {TimeSpan.FromSeconds(Duration):m\\:ss}";

    void Resync(double t)
    {
        clockBase = t;
        if (clock.IsRunning) clock.Restart(); else clock.Reset();
    }

    public void TogglePlay()
    {
        if (Playing) { Pause(); return; }
        player.Play();
        player.SpeedRatio = speed;
        clock.Start();
    }

    void Pause()
    {
        var t = Position;
        player.Pause();
        clock.Reset();
        clockBase = t;
        Tick();
    }

    /// <summary>Called every frame: keeps the smooth clock honest against the audio device.</summary>
    public void Tick()
    {
        if (Playing && clock.Elapsed.TotalSeconds > 0.4 && Math.Abs(player.Position.TotalSeconds - Position) > 0.08)
            Resync(player.Position.TotalSeconds);
        Raise(nameof(TimeText));
        Redraw?.Invoke();
    }

    // ---- project ----

    void OpenDialog()
    {
        var dialog = new OpenFolderDialog { Title = "Choose a song folder" };
        if (dialog.ShowDialog() == true) _ = Open(dialog.FolderName);
    }

    void OpenUsdb()
    {
        var picker = new UsdbWindow { Owner = Application.Current.MainWindow };
        if (picker.ShowDialog() == true && picker.Folder != null) _ = Open(picker.Folder);
    }

    public async Task Open(string folder)
    {
        if (Busy) return;
        Save();
        await Run("Reading folder", () =>
        {
            var fresh = Ingest.Import(folder);
            var saved = store.Load(fresh.Folder);
            // Resume saved work only if its files are still there.
            var same = saved != null && saved.Assets.Select(a => a.Path).ToHashSet().SetEquals(fresh.Assets.Select(a => a.Path));
            return same ? (saved!, true) : (fresh, false);
        }, async result =>
        {
            var (project, resumed) = result;
            Pause();
            Project = project;
            undo.Clear(); redo.Clear(); Selection.Clear(); Range = null;
            Slot = project.Charts.Count > 0 && !project.Charts.ContainsKey(Slot) ? project.Charts.Keys.Max() : Slot;
            Refresh();
            await LoadAudio();
            Position = 0;
            Status = resumed ? "Saved work restored." : "Check the detected files, then press Analyse.";
        });
    }

    async Task LoadAudio()
    {
        CloseAudio();
        if (Project?.PathOf(Role.Song) is not { } song) return;
        // A fresh name each time: the player may still hold the previous file.
        var target = Path.Combine(ProjectStore.DataDirectory, $"playback-{Guid.NewGuid():N}.wav");
        try
        {
            await Task.Run(() => Ffmpeg.ToWav(song, target));
            player.Open(new Uri(target));
            wav = target;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException) { Status = "Playback unavailable: " + e.Message; }
        CommandManager.InvalidateRequerySuggested();
    }

    void CloseAudio()
    {
        player.Close();
        wav = null;
        foreach (var old in Directory.GetFiles(ProjectStore.DataDirectory, "playback-*.wav"))
            try { File.Delete(old); }
            catch (IOException) { /* still being released; removed next time */ }
    }

    void Assign(Asset asset, Role role)
    {
        if (Project == null) return;
        var audio = (Project.PathOf(Role.Song), Project.PathOf(Role.Vocals), Project.PathOf(Role.Instrumental), Project.PathOf(Role.Chart), Project.PathOf(Role.Lyrics));
        Ingest.Assign(Project, asset.Path, role);
        Ingest.Load(Project, keepDetails: true);
        if (audio != (Project.PathOf(Role.Song), Project.PathOf(Role.Vocals), Project.PathOf(Role.Instrumental), Project.PathOf(Role.Chart), Project.PathOf(Role.Lyrics)))
        {
            Project.Analysis = null;
            Status = "Sources changed: analyse again. Existing charts are kept.";
            if (audio.Item1 != Project.PathOf(Role.Song)) _ = LoadAudio();
        }
        // Rebuild after the combo box that raised this has finished updating.
        Application.Current.Dispatcher.BeginInvoke(Refresh);
    }

    public async Task Analyse()
    {
        if (Project is not { } p) return;
        var progress = new Progress<string>(s => Status = s + "…");
        await Run("Analysing", () => { Analyzer.Analyze(p, progress); return true; }, _ =>
        {
            Refresh();
            Save();
            Status = "Analysis complete. Choose a mode and press Generate.";
            return Task.CompletedTask;
        });
    }

    public void Generate()
    {
        if (Project is not { Analysis: not null } p) return;
        var edited = p.Charts.Values.Sum(c => c.Notes.Count(n => n.Manual));
        foreach (var s in Slots.All)
        {
            if (p.Charts.TryGetValue(s, out var existing))
            {
                undo.Push((s, [.. existing.Notes.Select(n => n.Clone())]));
                Generator.Regenerate(p, s, 0, p.Analysis.Duration + 1);
            }
            else p.Charts[s] = Generator.Generate(p, s, p.Mode);
        }
        redo.Clear();
        Selection.Clear();
        Changed();
        Save();
        Status = "Generated Easy, Normal, Hard and Expert." + (edited > 0 ? $" {edited} hand-edited notes were kept." : "");
    }

    void Regenerate()
    {
        if (Project == null || Chart == null || Range is not var (from, to)) return;
        Remember();
        Generator.Regenerate(Project, Slot, from, to);
        Selection.Clear();
        Changed();
        Status = "Section regenerated; hand-edited notes were kept.";
    }

    void ExportDialog()
    {
        if (Project == null) return;
        const string game = @"C:\Program Files (x86)\Steam\steamapps\common\Yunyun_Syndrome\Songs";
        var dialog = new OpenFolderDialog { Title = "Export the song ZIP into this folder (the game's Songs folder installs it)" };
        if (Directory.Exists(game)) dialog.InitialDirectory = game;
        if (dialog.ShowDialog() != true) return;
        var target = Path.Combine(dialog.FolderName, Exporter.SongId(Project.Meta) + ".zip");
        var overwrite = File.Exists(target);
        if (overwrite && MessageBox.Show($"Replace the existing file?\n{target}", "Chart Forge", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        var p = Project;
        _ = Run("Exporting", () => Exporter.Export(p, dialog.FolderName, zip: true, overwrite), result =>
        {
            Show(result.Issues);
            Save();
            Status = "Exported " + result.Path + ". Restart the game to see it.";
            MessageBox.Show(result.Report, "Export complete");
            return Task.CompletedTask;
        });
    }

    async Task Run<T>(string what, Func<T> work, Func<T, Task> done)
    {
        Busy = true;
        Status = what + "…";
        try { await done(await Task.Run(work)); }
        catch (Exception e)
        {
            Status = what + " failed: " + e.Message;
            MessageBox.Show(e.Message, what + " failed");
        }
        finally { Busy = false; }
    }

    public void Save()
    {
        if (Project == null) return;
        try { store.Save(Project); }
        catch (IOException e) { Status = "Could not save the project: " + e.Message; }
    }

    void Refresh()
    {
        Assets.Clear();
        foreach (var a in Project!.Assets) Assets.Add(new(a, Assign));
        Show(Project.Issues.Concat(Project.Analysis?.Issues ?? []));
        foreach (var name in new[] { nameof(Meta), nameof(Summary), nameof(AnalysisSummary), nameof(Sections), nameof(Mode), nameof(Slot) }) Raise(name);
        Changed();
        CommandManager.InvalidateRequerySuggested();
    }

    void Show(IEnumerable<Issue> issues)
    {
        var list = issues.OrderByDescending(i => i.Severity).ToList();
        Issues.Clear();
        foreach (var i in list) Issues.Add(i);
    }

    // ---- editing ----

    /// <summary>Snapshot the current chart before changing it.</summary>
    public void Remember()
    {
        if (Chart == null) return;
        undo.Push((Slot, [.. Chart.Notes.Select(n => n.Clone())]));
        redo.Clear();
    }

    void History(Stack<(int Slot, List<Note> Notes)> from, Stack<(int Slot, List<Note> Notes)> to)
    {
        if (Project == null || from.Count == 0) return;
        var (s, notes) = from.Pop();
        if (!Project.Charts.TryGetValue(s, out var chart)) return;
        to.Push((s, chart.Notes));
        chart.Notes = notes;
        Selection.Clear();
        if (s != Slot) Slot = s; else Changed();
    }

    public void Changed()
    {
        foreach (var name in new[] { nameof(Chart), nameof(ChartSummary), nameof(Difficulty) }) Raise(name);
        Redraw?.Invoke();
    }

    public int SnapTick(double tick) => Math.Max(0, (int)Math.Round(tick / Snap) * Snap);

    bool Fits(Note note, ICollection<Note> ignore) =>
        note.Tick >= 0 && note.Lane >= 2 && note.Lane + note.Width <= 6
        && Chart != null && !Chart.Notes.Any(n => !ignore.Contains(n) && n != note && Generator.Conflicts(n, note));

    public void AddNote(int tick, int lane)
    {
        if (Chart == null) return;
        var note = new Note { Tick = tick, Lane = lane, Manual = true, Source = "manual" };
        if (!Fits(note, [])) { Status = "That lane is already occupied there."; return; }
        Remember();
        Chart.Notes.Add(note);
        Selection.Clear();
        Selection.Add(note);
        Changed();
    }

    /// <summary>Applies one change to every selected note, or none if any result would be invalid.</summary>
    public bool Edit(Action<Note> change, bool remember = true)
    {
        if (Chart == null || Selection.Count == 0) return false;
        var edited = Selection.Select(n => { var c = n.Clone(); change(c); c.Manual = true; return (Note: n, New: c); }).ToList();
        bool valid = edited.All(e => Fits(e.New, Selection))
            && !edited.Any(a => edited.Any(b => a.Note != b.Note && Generator.Conflicts(a.New, b.New)));
        if (!valid) { Status = "That change would overlap another note or leave the lanes."; return false; }
        if (remember) Remember();
        foreach (var (note, c) in edited)
            (note.Tick, note.Lane, note.Kind, note.Duration, note.Manual) = (c.Tick, c.Lane, c.Kind, c.Duration, true);
        Changed();
        return true;
    }

    public void SetKind(NoteKind kind) => Edit(n =>
    {
        n.Kind = kind;
        n.Duration = kind == NoteKind.Single ? 0 : Math.Max(n.Duration, 480);
        if (kind == NoteKind.Rush) n.Lane = Math.Min(n.Lane, 4);
    });

    public void DeleteSelection()
    {
        if (Chart == null || Selection.Count == 0) return;
        Remember();
        Chart.Notes.RemoveAll(Selection.Contains);
        Selection.Clear();
        Changed();
    }

    public void Dispose()
    {
        Save();
        CloseAudio();
        store.Dispose();
    }
}
