using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ChartForge.Core;
using Microsoft.Win32;

namespace ChartForge.App;

/// <summary>Pick a song from a USDB Syncer library, or search usdb.animux.de and download one.</summary>
public class UsdbWindow : Window
{
    static string Remembered => Path.Combine(ProjectStore.DataDirectory, "usdb-library.txt");

    readonly TextBox search = new() { Margin = new(0, 0, 0, 8) };
    readonly ListBox list = new();
    readonly TextBlock status = new() { Margin = new(0, 8, 0, 8), TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
    List<UsdbSong> songs = [];

    public string? Folder { get; private set; }

    // Kept while the app runs, so one login is enough.
    static readonly UsdbClient client = new();
    static string RememberedDownloads => Path.Combine(ProjectStore.DataDirectory, "usdb-downloads.txt");

    public UsdbWindow()
    {
        Title = "USDB";
        Width = 560;
        Height = 640;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(14, 15, 19));
        AutomationProperties.SetName(search, "Search songs");
        AutomationProperties.SetName(list, "Songs");

        var change = new Button { Content = "Library folder…", Margin = new(0, 0, 8, 0) };
        var import = new Button { Content = "Import", Margin = new(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { change, import, cancel } };

        var panel = new DockPanel { Margin = new(12) };
        DockPanel.SetDock(search, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        DockPanel.SetDock(status, Dock.Bottom);
        foreach (UIElement child in new UIElement[] { search, buttons, status, list }) panel.Children.Add(child);
        Content = new TabControl
        {
            Items =
            {
                new TabItem { Header = "My library", Content = panel },
                new TabItem { Header = "Download from USDB", Content = DownloadPanel() }
            }
        };

        search.TextChanged += (_, _) => Filter();
        search.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Down && list.Items.Count > 0) { list.SelectedIndex = Math.Max(0, list.SelectedIndex); list.Focus(); e.Handled = true; }
        };
        list.MouseDoubleClick += (_, _) => Accept();
        foreach (UIElement source in new UIElement[] { search, list })
            source.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Accept(); } };
        import.Click += (_, _) => Accept();
        change.Click += async (_, _) =>
        {
            var dialog = new OpenFolderDialog { Title = "Choose the folder USDB Syncer downloads songs into" };
            if (dialog.ShowDialog(this) != true) return;
            File.WriteAllText(Remembered, dialog.FolderName);
            await Load(dialog.FolderName);
        };
        Loaded += async (_, _) => { search.Focus(); await Load(FindLibrary()); };
    }

    UIElement DownloadPanel()
    {
        var user = new TextBox();
        var password = new PasswordBox();
        var login = new Button { Content = "Log in" };
        var artist = new TextBox();
        var title = new TextBox();
        var find = new Button { Content = "Search" };
        var results = new ListBox();
        var link = new TextBox();
        var downloads = File.Exists(RememberedDownloads) ? File.ReadAllText(RememberedDownloads).Trim()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "ChartForge Songs");
        var where = new Button { Content = "Save to…", Margin = new(0, 0, 8, 0), ToolTip = downloads };
        var get = new Button { Content = "Download and import", IsEnabled = false };
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.8, Margin = new(0, 8, 0, 8) };
        note.Text = client.User != null ? $"Logged in as {client.User}."
            : "Log in with your usdb.animux.de account. The password goes only to USDB and is not saved.";

        FrameworkElement Field(string label, Control box)
        {
            AutomationProperties.SetName(box, label);
            return new StackPanel { Margin = new(0, 0, 8, 6), Children = { new TextBlock { Text = label }, box } };
        }
        Grid Row(params FrameworkElement[] cells)
        {
            var grid = new Grid();
            for (int i = 0; i < cells.Length; i++)
            {
                grid.ColumnDefinitions.Add(new() { Width = cells[i] is Button ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
                if (cells[i] is Button) { cells[i].VerticalAlignment = VerticalAlignment.Bottom; cells[i].Margin = new(0, 0, 0, 6); }
                Grid.SetColumn(cells[i], i);
                grid.Children.Add(cells[i]);
            }
            return grid;
        }

        var top = new StackPanel { Children = { Row(Field("USDB user", user), Field("Password", password), login), Row(Field("Artist", artist), Field("Title", title), find) } };
        var bottom = new StackPanel
        {
            Children =
            {
                Field("Video link (only if the song has no working source)", link), note,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { where, get } }
            }
        };
        var panel = new DockPanel { Margin = new(12) };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        foreach (UIElement child in new UIElement[] { top, bottom, results }) panel.Children.Add(child);
        AutomationProperties.SetName(results, "Search results");

        async Task Busy(string what, Func<Task> work)
        {
            panel.IsEnabled = false;
            note.Text = what + "…";
            try { await work(); }
            catch (Exception e) { note.Text = e.Message; }
            finally { panel.IsEnabled = true; }
        }

        async Task LogIn() => await Busy("Logging in", async () =>
        {
            var ok = await client.LoginAsync(user.Text.Trim(), password.Password);
            password.Clear();
            note.Text = ok ? $"Logged in as {client.User}." : "USDB did not accept that user name and password.";
        });

        async Task Search() => await Busy("Searching", async () =>
        {
            if (artist.Text.Trim().Length + title.Text.Trim().Length == 0) { note.Text = "Type an artist or a title."; return; }
            var found = await client.SearchAsync(artist.Text, title.Text);
            results.ItemsSource = found;
            results.SelectedIndex = found.Count > 0 ? 0 : -1;
            note.Text = found.Count == 0 ? "No songs found. If you expected some, the page was saved to " + UsdbClient.UnreadPage : found.Count >= 100 ? "Showing the first 100; narrow the search." : $"{found.Count} found.";
        });

        login.Click += async (_, _) => await LogIn();
        find.Click += async (_, _) => await Search();
        password.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await LogIn(); } };
        foreach (var box in new[] { artist, title })
            box.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await Search(); } };
        // A pasted link belongs to the song it was pasted for.
        results.SelectionChanged += (_, _) => { get.IsEnabled = results.SelectedItem != null; link.Clear(); };
        where.Click += (_, _) =>
        {
            var dialog = new OpenFolderDialog { Title = "Choose where downloaded songs are saved" };
            if (dialog.ShowDialog(this) != true) return;
            downloads = dialog.FolderName;
            where.ToolTip = downloads;
            File.WriteAllText(RememberedDownloads, downloads);
        };
        get.Click += async (_, _) =>
        {
            if (results.SelectedItem is not OnlineSong song) return;
            await Busy("Downloading", async () =>
            {
                var progress = new Progress<string>(s => note.Text = s + "…");
                var folder = await client.DownloadAsync(song, downloads, link.Text, progress);
                // The window may have been closed while the download ran.
                if (!IsVisible) return;
                Folder = folder;
                DialogResult = true;
            });
        };
        return panel;
    }

    static string? FindLibrary()
    {
        if (File.Exists(Remembered) && File.ReadAllText(Remembered).Trim() is var saved && Directory.Exists(saved)) return saved;
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\bohning\usdb_syncer");
        return key?.GetValue("song_dir") is byte[] value && Usdb.LibraryFromSetting(value) is { } path && Directory.Exists(path) ? path : null;
    }

    async Task Load(string? library)
    {
        if (library == null) { status.Text = "USDB Syncer's library was not found. Choose its song folder."; return; }
        status.Text = "Reading " + library + "…";
        try { songs = await Task.Run(() => Usdb.Scan(library)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            status.Text = "Could not read the library: " + e.Message;
            return;
        }
        Filter();
    }

    void Filter()
    {
        var words = search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var shown = songs.Where(s => words.All(w => s.Name.Contains(w, StringComparison.CurrentCultureIgnoreCase))).ToList();
        list.ItemsSource = shown;
        list.SelectedIndex = shown.Count > 0 ? 0 : -1;
        status.Text = songs.Count == 0 ? "No downloaded songs with a chart and audio were found." : $"{shown.Count} of {songs.Count} songs";
    }

    void Accept()
    {
        if (list.SelectedItem is not UsdbSong song) return;
        Folder = song.Folder;
        DialogResult = true;
    }
}
