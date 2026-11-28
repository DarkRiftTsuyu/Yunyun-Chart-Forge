using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ChartForge.App;

public class Not : IValueConverter
{
    public static Not Instance { get; } = new();
    public object Convert(object value, Type t, object p, CultureInfo c) => !(bool)value;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => !(bool)value;
}

public class Visible : IValueConverter
{
    public static Visible Instance { get; } = new();
    public object Convert(object value, Type t, object p, CultureInfo c) => (bool)value ? Visibility.Visible : Visibility.Hidden;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => throw new NotSupportedException();
}

public partial class MainWindow : Window
{
    readonly MainViewModel vm = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = vm;

        Scroll.ValueChanged += (_, e) => { if (Math.Abs(e.NewValue - Timeline.Start) > 0.001) Timeline.Scroll(e.NewValue); };
        Timeline.ViewChanged += SyncScroll;
        Timeline.SizeChanged += (_, _) => SyncScroll();
        vm.Redraw += SyncScroll;
        CompositionTarget.Rendering += (_, _) => { if (vm.Playing) { vm.Tick(); Timeline.Follow(); } };

        DragOver += (_, e) =>
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        Drop += async (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } dropped) return;
            var folder = Directory.Exists(dropped[0]) ? dropped[0] : Path.GetDirectoryName(dropped[0]);
            if (folder != null) await vm.Open(folder);
        };
        PreviewKeyDown += (_, e) =>
        {
            // Space is play/pause everywhere except while typing.
            if (e.Key != Key.Space || Keyboard.FocusedElement is TextBoxBase || !vm.PlayCommand.CanExecute(null)) return;
            vm.TogglePlay();
            e.Handled = true;
        };
        Closed += (_, _) => vm.Dispose();
        Loaded += async (_, _) =>
        {
            var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
            if (args is ["--usdb-screenshot", var picture])
            {
                var picker = new UsdbWindow { Owner = this };
                picker.Show();
                await Task.Delay(1500);
                ((System.Windows.Controls.TabControl)picker.Content).SelectedIndex = 1;
                await Task.Delay(1500);
                Save((FrameworkElement)picker.Content, picker.Background, picture);
                picker.Close();
                Close();
                return;
            }
            if (args is [var folder, ..] && Directory.Exists(folder))
            {
                await vm.Open(folder);
                if (args is [_, "--screenshot", var file]) await Screenshot(file);
            }
        };
    }

    void SyncScroll()
    {
        Scroll.Maximum = Math.Max(0, vm.Duration - Timeline.VisibleSeconds * 0.5);
        Scroll.ViewportSize = Timeline.VisibleSeconds;
        Scroll.LargeChange = Timeline.VisibleSeconds * 0.8;
        Scroll.SmallChange = 1;
        Scroll.Value = Timeline.Start;
    }

    /// <summary>Smoke check: drives analyse, generate and edit through the view model, then saves a picture of the window.</summary>
    async Task Screenshot(string file)
    {
        var log = new List<string>();
        try
        {
            await vm.Analyse();
            vm.Generate();
            var chart = vm.Chart ?? throw new InvalidOperationException("no chart: " + vm.Status);
            int count = chart.Notes.Count;
            var free = Enumerable.Range(0, 4000).Select(i => i * 120).First(t => !chart.Notes.Any(n => n.Covers(3) && t >= n.Tick && t <= n.End));
            vm.AddNote(free, 3);
            Check(vm.Chart!.Notes.Count == count + 1, "add note");
            vm.SetKind(ChartForge.Core.NoteKind.Single);
            vm.DeleteSelection();
            Check(vm.Chart!.Notes.Count == count, "delete");
            vm.UndoCommand.Execute(null);
            Check(vm.Chart!.Notes.Count == count + 1, "undo");
            vm.RedoCommand.Execute(null);
            Check(vm.Chart!.Notes.Count == count, "redo");
            vm.Position = 62;
            Timeline.Scroll(60);
            await Task.Delay(1500);
            vm.TogglePlay();
            await Task.Delay(1500);
            Check(vm.Position > 62.8, $"playback advances (at {vm.Position:0.00}; {vm.Status})");
            vm.TogglePlay();
            vm.Position = 62;
            await Task.Delay(300);

            Save((FrameworkElement)Content, Background, file);
            log.Add("ok");
        }
        catch (Exception e) { log.Add("FAILED: " + e.Message); }
        File.WriteAllLines(file + ".txt", log);
        Close();

        void Check(bool condition, string what)
        {
            if (!condition) throw new InvalidOperationException(what);
            log.Add("pass " + what);
        }
    }

    static void Save(FrameworkElement root, Brush background, string file)
    {
            var picture = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                var area = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
                dc.DrawRectangle(background, null, area);
                dc.DrawRectangle(new VisualBrush(root), null, area);
            }
            picture.Render(visual);
            var png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(picture) } };
            using (var stream = File.Create(file)) png.Save(stream);
    }
}
