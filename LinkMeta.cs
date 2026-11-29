using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MySamsungManager;

/// <summary>Classifica um link (YouTube / vídeo direto / site) e obtém o nome e a imagem de pré-visualização.</summary>
public static partial class LinkMeta
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
        { Timeout = TimeSpan.FromSeconds(8) };
        // alguns sites só devolvem og:title / og:image a "browsers"
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
        c.DefaultRequestHeaders.AcceptLanguage.ParseAdd("pt-PT,pt;q=0.9,en;q=0.8");
        return c;
    }

    private static readonly string[] VideoExtensions = [".mp4", ".m4v", ".webm", ".mov", ".m3u8", ".mpd", ".ts", ".mkv", ".ogv"];

    /// <summary>Normaliza o texto colado (espaços, falta de https://). null se não for um link http(s).</summary>
    public static Uri? Parse(string text)
    {
        var t = text.Trim().Trim('"', '\'', '<', '>');
        if (t.Length == 0) return null;
        if (!t.Contains("://")) t = "https://" + t;
        return Uri.TryCreate(t, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https") && u.Host.Contains('.')
            ? u : null;
    }

    public static string? YouTubeId(Uri u)
    {
        var host = u.Host.ToLowerInvariant().Replace("www.", "").Replace("m.", "");
        if (host == "youtu.be") return Clean(u.AbsolutePath.Trim('/').Split('/')[0]);
        if (host is "youtube.com" or "music.youtube.com" or "youtube-nocookie.com")
        {
            var q = System.Web.HttpUtility.ParseQueryString(u.Query);
            if (q["v"] is string v) return Clean(v);
            var m = YtPathRx().Match(u.AbsolutePath); // /shorts/ID, /live/ID, /embed/ID
            if (m.Success) return Clean(m.Groups[1].Value);
        }
        return null;
        static string? Clean(string s) => YtIdRx().IsMatch(s) ? s : null;
    }

    public static async Task<VideoLink> BuildAsync(Uri url, CancellationToken ct)
    {
        string id = Guid.NewGuid().ToString("N")[..10];
        string source = url.Host.ToLowerInvariant().Replace("www.", "");

        // YouTube: oEmbed dá o título e o canal; a imagem vem do próprio YouTube
        if (YouTubeId(url) is string vid)
        {
            string title = "Vídeo do YouTube", channel = "YouTube";
            try
            {
                var json = await Http.GetStringAsync($"https://www.youtube.com/oembed?format=json&url={Uri.EscapeDataString($"https://www.youtube.com/watch?v={vid}")}", ct);
                using var doc = JsonDocument.Parse(json);
                title = doc.RootElement.GetProperty("title").GetString() ?? title;
                if (doc.RootElement.TryGetProperty("author_name", out var a)) channel = "YouTube · " + a.GetString();
            }
            catch (Exception ex) { Log.Write("oEmbed YouTube: " + ex.Message); }
            return new VideoLink(id, url.ToString(), LinkKind.YouTube, title, $"https://i.ytimg.com/vi/{vid}/hqdefault.jpg", channel, vid, DateTime.UtcNow);
        }

        // Ficheiro de vídeo direto
        var ext = System.IO.Path.GetExtension(url.AbsolutePath).ToLowerInvariant();
        if (VideoExtensions.Contains(ext))
        {
            var name = Uri.UnescapeDataString(System.IO.Path.GetFileNameWithoutExtension(url.AbsolutePath)).Replace('.', ' ').Replace('_', ' ');
            var basic = new VideoLink(id, url.ToString(), LinkKind.Video, string.IsNullOrWhiteSpace(name) ? "Vídeo" : name, null,
                $"{source} · {ext.TrimStart('.').ToUpperInvariant()}", null, DateTime.UtcNow);
            return await WithFormatAsync(basic, ct);
        }

        // Outro site: lê a página (og:title / og:image / <title>)
        string? pageTitle = null, image = null;
        try
        {
            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            var type = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (type.StartsWith("video/") || type.Contains("mpegurl"))
                return await WithFormatAsync(new VideoLink(id, url.ToString(), LinkKind.Video, source, null, source, null, DateTime.UtcNow), ct);
            if (type.Contains("html"))
            {
                var html = await ReadLimitedAsync(resp, 600_000, ct);
                var tm = TitleRx().Match(html);
                pageTitle = Meta(html, "og:title") ?? Meta(html, "twitter:title")
                            ?? (tm.Success ? WebUtility.HtmlDecode(tm.Groups[1].Value.Trim()) : null);
                image = Meta(html, "og:image") ?? Meta(html, "twitter:image");
                if (image != null && Uri.TryCreate(url, image, out var abs)) image = abs.ToString();
            }
        }
        catch (Exception ex) { Log.Write($"metadados de {url}: {ex.Message}"); }

        return new VideoLink(id, url.ToString(), LinkKind.Web, string.IsNullOrWhiteSpace(pageTitle) ? source : pageTitle!,
            image, source + " · abre no browser", null, DateTime.UtcNow);
    }

    /// <summary>
    /// Lê o formato de um vídeo direto; se a TV não o conseguir ler (ex.: AV1), marca-o para o PC converter.
    /// O nome de ficheiros genéricos de streams ("index", "master", "playlist"…) passa a incluir o formato.
    /// </summary>
    public static async Task<VideoLink> WithFormatAsync(VideoLink link, CancellationToken ct)
    {
        var f = await FfmpegTools.ProbeAsync(link.Url, ct);
        if (f == null) return link with { Codec = "?" };
        var title = link.Title;
        if (GenericNameRx().IsMatch(title))
            title = $"Vídeo {f.VideoCodec?.ToUpperInvariant()}" + (f.DurationSec > 0 ? $" · {TimeSpan.FromSeconds(f.DurationSec):h\\:mm\\:ss}".Replace(" 0:", " ") : "");
        var source = link.Source + (f.NeedsConversion ? $" · {f.Describe} → convertido pelo PC" : $" · {f.Describe}");
        return link with { Title = title, Source = source, Convert = f.NeedsConversion, Codec = f.VideoCodec, DurationSec = f.DurationSec };
    }

    private static async Task<string> ReadLimitedAsync(HttpResponseMessage resp, int max, CancellationToken ct)
    {
        await using var s = await resp.Content.ReadAsStreamAsync(ct);
        var buf = new byte[max];
        int total = 0, n;
        while (total < max && (n = await s.ReadAsync(buf.AsMemory(total, max - total), ct)) > 0) total += n;
        return System.Text.Encoding.UTF8.GetString(buf, 0, total);
    }

    private static string? Meta(string html, string name)
    {
        foreach (Match m in MetaRx().Matches(html))
        {
            var tag = m.Value;
            var key = AttrRx("property").Match(tag) is { Success: true } p ? p.Groups[1].Value : AttrRx("name").Match(tag) is { Success: true } q ? q.Groups[1].Value : null;
            if (!string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) continue;
            var content = AttrRx("content").Match(tag);
            if (content.Success && content.Groups[1].Value.Trim().Length > 0) return WebUtility.HtmlDecode(content.Groups[1].Value.Trim());
        }
        return null;
    }

    private static Regex AttrRx(string attr) => new($@"{attr}\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase);

    [GeneratedRegex(@"<meta\b[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex MetaRx();
    [GeneratedRegex(@"<title[^>]*>([^<]{1,300})</title>", RegexOptions.IgnoreCase)] private static partial Regex TitleRx();
    [GeneratedRegex(@"^/(?:shorts|live|embed|v)/([^/?#]+)")] private static partial Regex YtPathRx();
    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}$")] private static partial Regex YtIdRx();
    [GeneratedRegex(@"^(index|master|playlist|manifest|chunklist|video|stream|output)([\s-]|$)", RegexOptions.IgnoreCase)] private static partial Regex GenericNameRx();
}
