// Searching and downloading from https://usdb.animux.de, the job USDB Syncer does. Written from the
// site's own forms and page structure; no Syncer code is used. Media is fetched with yt-dlp.
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace ChartForge.Core;

public record OnlineSong(int Id, string Artist, string Title, string Language, string Creator)
{
    public override string ToString() => $"{Artist} – {Title}" + (Language.Length > 0 ? $"  ·  {Language}" : "") + (Creator.Length > 0 ? $"  ·  by {Creator}" : "");
}

public sealed partial class UsdbClient : IDisposable
{
    const string Site = "https://usdb.animux.de/";
    readonly HttpClient http;

    public UsdbClient(HttpMessageHandler? handler = null)
    {
        // The session cookie lives only in memory; the password is never stored.
        http = new HttpClient(handler ?? new HttpClientHandler { CookieContainer = new CookieContainer() })
        { BaseAddress = new Uri(Site), Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 20_000_000 };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("YunYunChartForge/1.0");
    }

    public string? User { get; private set; }

    public async Task<bool> LoginAsync(string user, string password)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["user"] = user, ["pass"] = password, ["login"] = "Login" });
        (await http.PostAsync("index.php", form)).EnsureSuccessStatusCode();
        var profile = await Page(HttpMethod.Get, "index.php?link=profil", null, requireLogin: false);
        var welcome = Welcome().Match(profile);
        User = welcome.Success ? WebUtility.HtmlDecode(welcome.Groups[1].Value) : null;
        return User != null;
    }

    /// <summary>Where the last result page that yielded no songs is kept, to diagnose layout changes.</summary>
    public static string UnreadPage => Path.Combine(ProjectStore.DataDirectory, "usdb-last-page.html");

    public async Task<List<OnlineSong>> SearchAsync(string artist, string title)
    {
        // USDB calls the artist "interpret". An unknown sort key still reports a result count but lists no rows.
        var html = await Page(HttpMethod.Post, "index.php?link=list", new()
        {
            ["interpret"] = artist.Trim(), ["title"] = title.Trim(), ["order"] = "interpret", ["ud"] = "asc", ["limit"] = "100", ["details"] = "1"
        });
        var songs = ParseList(html);
        if (songs.Count == 0 && html.Contains("results on")) await File.WriteAllTextAsync(UnreadPage, html);
        return songs;
    }

    public async Task<string> TxtAsync(int id) =>
        ParseTxt(await Page(HttpMethod.Post, $"index.php?link=gettxt&id={id}", new() { ["wd"] = "1" }));

    async Task<string> Page(HttpMethod method, string url, Dictionary<string, string>? form, bool requireLogin = true)
    {
        using var request = new HttpRequestMessage(method, url) { Content = form == null ? null : new FormUrlEncodedContent(form) };
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var html = Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync());
        if (requireLogin && html.Contains("You are not logged in", StringComparison.OrdinalIgnoreCase))
        {
            User = null;
            throw new InvalidOperationException("USDB says you are not logged in. Log in and try again.");
        }
        return html;
    }

    /// <summary>Rows are &lt;tr class="list_trN" data-songid="…"&gt; with sample, cover, artist, title, genre, year,
    /// edition, golden notes, language, creator, rating and views cells.</summary>
    public static List<OnlineSong> ParseList(string html)
    {
        var songs = new List<OnlineSong>();
        foreach (Match row in Row().Matches(html))
        {
            var cells = Cell().Matches(row.Groups[2].Value)
                .Select(c => WebUtility.HtmlDecode(Tag().Replace(c.Groups[1].Value, "")).Trim()).ToList();
            if (cells.Count >= 10 && int.TryParse(row.Groups[1].Value, out var id))
                songs.Add(new(id, cells[2], cells[3], cells[8], cells[9]));
        }
        return songs;
    }

    public static string ParseTxt(string html)
    {
        var area = TextArea().Match(html);
        var text = area.Success ? WebUtility.HtmlDecode(area.Groups[1].Value).Trim() : "";
        if (!text.Contains("#BPM", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("USDB did not return a song file; the page layout may have changed.");
        return text;
    }

    /// <summary>Uploaders put sources in #VIDEO as "v=…,a=…,co=…,bg=…".</summary>
    public static Dictionary<string, string> MetaTags(string videoHeader)
    {
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in videoHeader.Split(','))
            if (part.Split('=', 2) is [var key, var value] && value.Length > 0)
                tags[key.Trim()] = Uri.UnescapeDataString(value.Trim());
        return tags;
    }

    static readonly string[] MediaHosts = ["youtube.com", "youtu.be", "youtube-nocookie.com", "vimeo.com", "dailymotion.com", "soundcloud.com"];

    /// <summary>
    /// Turns an uploader's video id or link into a URL, or null. This text is untrusted and is handed to
    /// yt-dlp, so only https links to known media sites pass.
    /// </summary>
    public static string? MediaUrl(string? value)
    {
        value = value?.Trim() ?? "";
        if (YouTubeId().IsMatch(value)) return "https://www.youtube.com/watch?v=" + value;
        if (value.Length == 0) return null;
        if (!value.Contains("://")) value = "https://" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme is not ("https" or "http")) return null;
        return MediaHosts.Any(h => url.Host == h || url.Host.EndsWith("." + h)) ? "https://" + url.Host + url.PathAndQuery : null;
    }

    static string? ImageUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Replace("http://", "https://");
        if (value.StartsWith("https://")) return value;
        return value.Contains('/') ? "https://" + value : "https://assets.fanart.tv/fanart/" + value;
    }

    public static string SafeName(string name)
    {
        var clean = new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        if (clean.Length > 120) clean = clean[..120].Trim();
        return clean.Length == 0 || clean.StartsWith('.') ? "song" : clean;
    }

    /// <summary>Points the file headers at the downloaded files; everything else stays as the uploader wrote it.</summary>
    public static string WithFiles(string txt, string audio, string? cover, string? background, string? video)
    {
        var lines = txt.Replace("\r\n", "\n").Split('\n')
            .Where(l => !FileHeader().IsMatch(l)).ToList();
        var headers = new List<string> { "#MP3:" + audio };
        if (cover != null) headers.Add("#COVER:" + cover);
        if (background != null) headers.Add("#BACKGROUND:" + background);
        if (video != null) headers.Add("#VIDEO:" + video);
        var at = lines.FindIndex(l => !l.StartsWith('#'));
        lines.InsertRange(at < 0 ? lines.Count : at, headers);
        return string.Join("\n", lines) + "\n";
    }

    public static string? FindYtDlp() =>
        new[] { AppContext.BaseDirectory, ProjectStore.DataDirectory }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            .Where(d => Path.IsPathFullyQualified(d))
            .Select(d => Path.Combine(d, "yt-dlp.exe")).FirstOrDefault(File.Exists);

    static async Task FetchAudio(string url, string folder, string name)
    {
        var tool = FindYtDlp() ?? throw new InvalidOperationException(
            "yt-dlp is needed to download audio. Install it with:  winget install yt-dlp.yt-dlp  then restart Chart Forge.");
        var info = new ProcessStartInfo(tool) { RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var arg in new[] { "--ignore-config", "--no-playlist", "-f", "bestaudio[ext=m4a]/bestaudio/best", "-x", "--audio-format", "m4a",
                     "-P", folder, "-o", name.Replace("%", "%%") + ".%(ext)s", "--", url })
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) { process.Kill(true); throw new InvalidOperationException("yt-dlp took too long and was stopped."); }
        await output;
        if (process.ExitCode != 0) throw new InvalidOperationException("yt-dlp failed: " + (await error).Trim());
    }

    async Task<string?> FetchImage(string? url, string folder, string name)
    {
        if (url == null) return null;
        try
        {
            using var response = await http.GetAsync(url);
            response.EnsureSuccessStatusCode();
            var type = response.Content.Headers.ContentType?.MediaType;
            if (type is not ("image/jpeg" or "image/png")) return null;
            var file = name + (type == "image/png" ? ".png" : ".jpg");
            await File.WriteAllBytesAsync(Path.Combine(folder, file), await response.Content.ReadAsByteArrayAsync());
            return file;
        }
        // Artwork is optional.
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException) { return null; }
    }

    /// <summary>Downloads chart, audio and artwork into a new folder in the library and returns it.</summary>
    /// <param name="videoLink">Replaces the uploader's source, for songs that have none or a dead one.</param>
    public async Task<string> DownloadAsync(OnlineSong song, string library, string? videoLink = null,
        IProgress<string>? progress = null, Func<string, string, string, Task>? fetchAudio = null)
    {
        var name = SafeName($"{song.Artist} - {song.Title}");
        var target = Path.Combine(Path.GetFullPath(library), name);
        if (Directory.Exists(target))
            throw new IOException($"'{target}' already exists. Open that folder, or remove it to download again.");

        progress?.Report("Getting the chart");
        var txt = await TxtAsync(song.Id);
        var tags = MetaTags(UltraStar.Parse(txt).Header("VIDEO"));
        var url = string.IsNullOrWhiteSpace(videoLink)
            ? MediaUrl(tags.GetValueOrDefault("a") ?? tags.GetValueOrDefault("v"))
            : MediaUrl(videoLink);
        if (url == null)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(videoLink)
                ? "This song lists no audio source. Paste a YouTube link in the video link box and try again."
                : "That link is not a YouTube, Vimeo, Dailymotion or SoundCloud address.");

        Directory.CreateDirectory(library);
        // Build in a side folder so a failed download never leaves a half song behind.
        var staging = Directory.CreateDirectory(Path.Combine(library, $".partial-{Guid.NewGuid():N}")).FullName;
        try
        {
            progress?.Report("Downloading audio");
            await (fetchAudio ?? FetchAudio)(url, staging, name);
            var audio = name + ".m4a";
            if (!File.Exists(Path.Combine(staging, audio))) throw new InvalidOperationException("The download produced no audio file.");
            progress?.Report("Downloading artwork");
            var cover = await FetchImage(ImageUrl(tags.GetValueOrDefault("co")) ?? $"{Site}data/cover/{song.Id}.jpg", staging, name + " [CO]");
            var background = await FetchImage(ImageUrl(tags.GetValueOrDefault("bg")), staging, name + " [BG]");
            await File.WriteAllTextAsync(Path.Combine(staging, name + ".txt"), WithFiles(txt, audio, cover, background, null), new UTF8Encoding(false));
            Directory.Move(staging, target);
            return target;
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
    }

    public void Dispose() => http.Dispose();

    [GeneratedRegex(@"<span class='gen'>[^<]+ <b>([^<]+)</b>")]
    private static partial Regex Welcome();
    // USDB's table markup is loose: rows and cells need not be closed, so each ends where the next begins.
    [GeneratedRegex(@"<tr\b[^>]*?\bdata-songid\s*=\s*[""']?(\d+)[^>]*>(.*?)(?=<tr\b[^>]*?\bdata-songid|</table|\z)", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Row();
    [GeneratedRegex(@"<td\b[^>]*>(.*?)(?=</td|<td\b|</tr|\z)", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex Cell();
    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex Tag();
    [GeneratedRegex(@"<textarea[^>]*>(.*?)</textarea>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex TextArea();
    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}$")]
    private static partial Regex YouTubeId();
    [GeneratedRegex(@"^#(MP3|AUDIO|COVER|BACKGROUND|VIDEO|VOCALS|INSTRUMENTAL)\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex FileHeader();
}
