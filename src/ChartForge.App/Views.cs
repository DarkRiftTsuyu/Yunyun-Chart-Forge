using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ChartForge.Core;

namespace ChartForge.App;

static class Draw
{
    public static SolidColorBrush Brush(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }
    public static readonly Brush Back = Brush("#121318"), LaneA = Brush("#181A22"), LaneB = Brush("#1D202A"), Line = Brush("#333746"),
        Beat = Brush("#262935"), Text = Brush("#C9CCD8"), Dim = Brush("#777C8E"), Edge = Brush("#B97CFF"), Middle = Brush("#3FCF6F"),
        Rush = Brush("#FFB454"), Playhead = Brush("#FF6B6B"), Manual = Brush("#FFFFFF"), Selected = Brush("#6AA9FF"),
        Vocal = Brush("#E85D9A"), Instrument = Brush("#4C86C6"), Range = Brush("#336AA9FF"), Doubt = Brush("#FFD84A");
    // Same colouring as the community editor: purple outer lanes, green inner lanes.
    public static Brush Note(Note n) => n.Kind == NoteKind.Rush ? Rush : n.Lane is 2 or 5 ? Edge : Middle;

    public static void Label(DrawingContext dc, Visual v, string s, double x, double y, Brush brush, double size = 11) =>
        dc.DrawText(new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), size, brush,
            VisualTreeHelper.GetDpi(v).PixelsPerDip), new Point(x, y));
}

/// <summary>Waveforms, lyrics and the four lanes on a time axis; all note editing happens here.</summary>
public class TimelineView : FrameworkElement
{
    const double Ruler = 22, SectionRow = 18, Wave = 56, Lyrics = 20, Gutter = 70;
    const double LaneTop = Ruler + SectionRow + Wave * 2 + Lyrics;
    public double PixelsPerSecond { get; private set; } = 140;
    public double Start { get; set; }
    public event Action? ViewChanged;
    MainViewModel? Vm => DataContext as MainViewModel;

    enum Drag { None, Move, Resize, Range, Seek }
    Drag drag;
    Note? grabbed;
    int grabTick, grabLane;
    bool remembered;
    double rangeFrom;

    public TimelineView()
    {
        Focusable = true;
        ClipToBounds = true;
        DataContextChanged += (_, _) => { if (Vm != null) Vm.Redraw += InvalidateVisual; };
    }

    public double VisibleSeconds => Math.Max(1, (ActualWidth - Gutter) / PixelsPerSecond);
    double X(double seconds) => Gutter + (seconds - Start) * PixelsPerSecond;
    double Seconds(double x) => Start + (x - Gutter) / PixelsPerSecond;
    double LaneHeight => Math.Max(24, (ActualHeight - LaneTop) / 4);
    int LaneAt(double y) => Math.Clamp(2 + (int)((y - LaneTop) / LaneHeight), 2, 5);

    Rect Box(Note n, Tempo tempo)
    {
        double x = X(tempo.Seconds(n.Tick)), end = X(tempo.Seconds(n.End));
        double height = Math.Min(28, LaneHeight - 8), pad = (LaneHeight - height) / 2;
        return new(x - 5, LaneTop + (n.Lane - 2) * LaneHeight + pad, Math.Max(11, end - x + 5), height + LaneHeight * (n.Width - 1));
    }

    public void Follow()
    {
        if (Vm is not { Playing: true, Follow: true }) return;
        if (Vm.Position < Start || Vm.Position > Start + VisibleSeconds * 0.8) Scroll(Vm.Position - VisibleSeconds * 0.2);
    }

    public void Scroll(double seconds)
    {
        Start = Math.Clamp(seconds, 0, Math.Max(0, (Vm?.Duration ?? 0) - VisibleSeconds * 0.5));
        ViewChanged?.Invoke();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        dc.DrawRectangle(Draw.Back, null, new(0, 0, width, height));
        if (Vm?.Project is not { } p) { Draw.Label(dc, this, "Drag a song folder here", width / 2 - 70, height / 2, Draw.Dim, 14); return; }
        var tempo = p.Tempo;
        var a = p.Analysis;
        double to = Start + VisibleSeconds, lane = LaneHeight;

        for (int i = 0; i < 4; i++) dc.DrawRectangle(i % 2 == 0 ? Draw.LaneA : Draw.LaneB, null, new(Gutter, LaneTop + i * lane, Math.Max(0, width - Gutter), lane));
        dc.PushClip(new RectangleGeometry(new(Gutter, 0, Math.Max(0, width - Gutter), height)));

        if (Vm.Range is var (r0, r1)) dc.DrawRectangle(Draw.Range, null, new(X(r0), 0, Math.Max(1, (r1 - r0) * PixelsPerSecond), height));

        if (a != null)
        {
            var beat = new Pen(Draw.Beat, 1);
            var bar = new Pen(Draw.Line, 1.5);
            for (var n = (int)Math.Floor(tempo.TickAt(Start) / 480); ; n++)
            {
                var t = tempo.Seconds(n * 480);
                if (t > to) break;
                bool isBar = ((n - a.BarShift) % 4 + 4) % 4 == 0;
                dc.DrawLine(isBar ? bar : beat, new(X(t), isBar ? 0 : LaneTop), new(X(t), height));
                if (isBar && n >= 0) Draw.Label(dc, this, $"{(n - a.BarShift) / 4 + 1}  {TimeSpan.FromSeconds(Math.Max(0, t)):m\\:ss}", X(t) + 3, 3, Draw.Dim, 10);
            }
            foreach (var s in a.Sections.Where(s => s.End > Start && s.Start < to))
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb((byte)(40 + 120 * s.Intensity), 106, 169, 255)), null, new(X(s.Start) + 1, Ruler, Math.Max(0, (s.End - s.Start) * PixelsPerSecond - 2), SectionRow - 2));
                Draw.Label(dc, this, s.Label, Math.Max(Gutter, X(s.Start)) + 4, Ruler, Draw.Text, 10);
            }
            Waveform(dc, a.VocalWave, Ruler + SectionRow, Draw.Vocal);
            Waveform(dc, a.InstrumentalWave, Ruler + SectionRow + Wave, Draw.Instrument);
            foreach (var issue in a.Issues.Where(i => i.Time >= Start && i.Time <= to))
                dc.DrawEllipse(Draw.Doubt, null, new(X(issue.Time!.Value), Ruler - 4), 3, 3);
        }
        foreach (var s in p.Syllables.Where(s => s.End > Start && s.Start < to))
        {
            dc.DrawRectangle(s.Kind == SyllableKind.Golden ? Draw.Rush : Draw.Vocal, null, new(X(s.Start), LaneTop - 4, Math.Max(2, (s.End - s.Start) * PixelsPerSecond - 1), 3));
            if (!s.Continuation) Draw.Label(dc, this, s.Text.Trim(), X(s.Start), LaneTop - Lyrics, Draw.Text);
        }

        if (Vm.Chart is { } chart)
            foreach (var n in chart.Notes)
            {
                var box = Box(n, tempo);
                if (box.Right < Gutter || box.Left > width) continue;
                var outline = Vm.Selection.Contains(n) ? new Pen(Draw.Selected, 3) : n.Manual ? new Pen(Draw.Manual, 1.5) : n.Confidence < 0.55 ? new Pen(Draw.Doubt, 1) : null;
                if (n.Kind == NoteKind.Single) dc.DrawRoundedRectangle(Draw.Note(n), outline, box, 3, 3);
                else
                {
                    dc.PushOpacity(0.55);
                    dc.DrawRoundedRectangle(Draw.Note(n), null, box, 3, 3);
                    dc.Pop();
                    dc.DrawRoundedRectangle(Draw.Note(n), outline, new(box.X, box.Y, 11, box.Height), 3, 3);
                    if (n.Kind == NoteKind.Rush) Draw.Label(dc, this, "RUSH", box.X + 14, box.Y + 2, Draw.Back);
                }
            }
        if (Vm.Position >= Start && Vm.Position <= to) dc.DrawLine(new Pen(Draw.Playhead, 2), new(X(Vm.Position), 0), new(X(Vm.Position), height));
        dc.Pop();

        foreach (var (text, y) in new[] { ("Sections", Ruler), ("Vocals", Ruler + SectionRow + 18), ("Instrumental", Ruler + SectionRow + Wave + 18), ("Lyrics", LaneTop - Lyrics) })
            Draw.Label(dc, this, text, 4, y, Draw.Dim);
        for (int i = 0; i < 4; i++) Draw.Label(dc, this, $"Lane {i + 2}  {"SDKL"[i]}", 4, LaneTop + i * lane + lane / 2 - 8, Draw.Text);
    }

    void Waveform(DrawingContext dc, byte[] peaks, double top, Brush brush)
    {
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
            for (double x = Gutter; x < ActualWidth; x += 2)
            {
                int from = Math.Max(0, (int)(Seconds(x) * Analyzer.PeaksPerSecond)), to = Math.Min(peaks.Length, (int)(Seconds(x + 2) * Analyzer.PeaksPerSecond) + 1);
                if (from >= to) continue;
                byte max = 0;
                for (int i = from; i < to; i++) max = Math.Max(max, peaks[i]);
                double half = Math.Max(0.5, max / 255.0 * (Wave / 2 - 3));
                g.BeginFigure(new(x, top + Wave / 2 - half), false, false);
                g.LineTo(new(x, top + Wave / 2 + half), true, false);
            }
        geometry.Freeze();
        dc.DrawGeometry(null, new Pen(brush, 1.4), geometry);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            var x = e.GetPosition(this).X;
            var anchor = Seconds(x);
            PixelsPerSecond = Math.Clamp(PixelsPerSecond * (e.Delta > 0 ? 1.2 : 1 / 1.2), 20, 600);
            Scroll(anchor - (x - Gutter) / PixelsPerSecond);
        }
        else Scroll(Start - e.Delta / 120.0 * VisibleSeconds / 10);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        if (Vm?.Project is not { } p) return;
        var at = e.GetPosition(this);
        var time = Seconds(at.X);
        if (at.Y < LaneTop)
        {
            // Ruler and waveforms: click seeks, Shift-drag marks a range to regenerate.
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) { drag = Drag.Range; rangeFrom = Math.Max(0, time); Vm.Range = null; }
            else { drag = Drag.Seek; Vm.Position = time; }
        }
        else if (Vm.Chart is { } chart)
        {
            var hit = chart.Notes.LastOrDefault(n => Box(n, p.Tempo).Contains(at));
            if (hit == null)
            {
                Vm.Selection.Clear();
                if (e.ClickCount == 2) Vm.AddNote(Vm.SnapTick(p.Tempo.TickAt(time)), LaneAt(at.Y));
            }
            else
            {
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { if (!Vm.Selection.Remove(hit)) Vm.Selection.Add(hit); }
                else if (!Vm.Selection.Contains(hit)) { Vm.Selection.Clear(); Vm.Selection.Add(hit); }
                grabbed = hit;
                grabTick = (int)p.Tempo.TickAt(time);
                grabLane = LaneAt(at.Y);
                remembered = false;
                drag = hit.Kind != NoteKind.Single && at.X > Box(hit, p.Tempo).Right - 8 ? Drag.Resize : Drag.Move;
            }
        }
        if (drag != Drag.None) CaptureMouse();
        Vm.Changed();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (drag == Drag.None || Vm?.Project is not { } p) return;
        var at = e.GetPosition(this);
        var time = Math.Max(0, Seconds(at.X));
        if (drag == Drag.Seek) Vm.Position = time;
        else if (drag == Drag.Range) { Vm.Range = (Math.Min(rangeFrom, time), Math.Max(rangeFrom, time)); CommandManager.InvalidateRequerySuggested(); InvalidateVisual(); }
        else if (grabbed != null && Vm.Selection.Contains(grabbed))
        {
            var tick = p.Tempo.TickAt(time);
            if (drag == Drag.Resize)
            {
                var length = Math.Max(Vm.Snap, Vm.SnapTick(tick) - grabbed.Tick);
                if (length != grabbed.Duration && Vm.Edit(n => { if (n.Kind != NoteKind.Single) n.Duration = length; }, !remembered)) remembered = true;
            }
            else
            {
                var dTick = Vm.SnapTick(grabbed.Tick + tick - grabTick) - grabbed.Tick;
                var dLane = LaneAt(at.Y) - grabLane;
                if ((dTick != 0 || dLane != 0) && Vm.Edit(n => { n.Tick += dTick; n.Lane += dLane; }, !remembered))
                {
                    remembered = true;
                    grabTick += dTick;
                    grabLane += dLane;
                }
            }
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        drag = Drag.None;
        ReleaseMouseCapture();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (Vm?.Project is not { } p || Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        var lane = e.Key switch { Key.S => 2, Key.D => 3, Key.K => 4, Key.L => 5, _ => 0 };
        if (lane != 0) Vm.AddNote(Vm.SnapTick(p.Tempo.TickAt(Vm.Position)), lane);
        else if (e.Key is Key.Left or Key.Right) { var d = e.Key == Key.Left ? -Vm.Snap : Vm.Snap; Vm.Edit(n => n.Tick += d); }
        else if (e.Key is Key.Up or Key.Down) { var d = e.Key == Key.Up ? -1 : 1; Vm.Edit(n => n.Lane += d); }
        else if (e.Key == Key.T) Vm.SetKind(NoteKind.Single);
        else if (e.Key == Key.H) Vm.SetKind(NoteKind.Hold);
        else if (e.Key == Key.R) Vm.SetKind(NoteKind.Rush);
        else return;
        e.Handled = true;
    }
}

/// <summary>Four falling lanes, the way the chart scrolls in play. It previews timing and layout, not the game's visuals.</summary>
public class PreviewView : FrameworkElement
{
    const double Lead = 1.4;
    MainViewModel? Vm => DataContext as MainViewModel;

    public PreviewView()
    {
        ClipToBounds = true;
        DataContextChanged += (_, _) => { if (Vm != null) Vm.Redraw += InvalidateVisual; };
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight, lane = width / 4, hit = height - 44;
        dc.DrawRectangle(Draw.Back, null, new(0, 0, width, height));
        for (int i = 0; i < 4; i++) dc.DrawRectangle(i % 2 == 0 ? Draw.LaneA : Draw.LaneB, null, new(i * lane, 0, lane, height));
        var now = Vm?.Position ?? 0;
        var flash = new bool[4];
        if (Vm?.Chart is { } chart && Vm.Project is { } p)
            foreach (var n in chart.Notes)
            {
                double t = p.Tempo.Seconds(n.Tick), end = p.Tempo.Seconds(n.End);
                if (end < now - 0.05 || t > now + Lead) continue;
                if (t <= now && now <= end + 0.08)
                    for (int l = n.Lane; l < n.Lane + n.Width && l <= 5; l++) flash[Math.Max(0, l - 2)] = true;
                double y = hit - Math.Max(0, t - now) / Lead * hit, top = hit - (end - now) / Lead * hit;
                double x = (n.Lane - 2) * lane + 4, w = lane * n.Width - 8;
                if (n.Kind != NoteKind.Single && end > now)
                {
                    dc.PushOpacity(0.5);
                    dc.DrawRectangle(Draw.Note(n), null, new(x + 6, top, Math.Max(0, w - 12), Math.Max(0, y - top)));
                    dc.Pop();
                }
                if (t >= now - 0.05 || n.Kind != NoteKind.Single) dc.DrawRoundedRectangle(Draw.Note(n), null, new(x, y - 7, Math.Max(0, w), 14), 6, 6);
                if (n.Kind == NoteKind.Rush) Draw.Label(dc, this, "RUSH", x + w / 2 - 14, y - 24, Draw.Rush, 12);
            }
        for (int i = 0; i < 4; i++)
        {
            if (flash[i]) dc.DrawRectangle(Draw.Range, null, new(i * lane, hit - 22, lane, 44));
            Draw.Label(dc, this, "SDKL"[i].ToString(), i * lane + lane / 2 - 4, hit + 16, Draw.Text, 14);
        }
        dc.DrawLine(new Pen(Draw.Playhead, 2), new(0, hit), new(width, hit));
    }
}
