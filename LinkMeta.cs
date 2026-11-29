using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace MySamsungManager;

/// <summary>
/// Valida um link (só ficheiros/streams de vídeo: .mp4, .mkv, .m3u8…) e obtém nome, formato, duração,
/// tamanho estimado e uma imagem de pré-visualização tirada do próprio vídeo.
/// </summary>
public static partial class LinkMeta
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
    { Timeout = TimeSpan.FromSeconds(8) };

    /// <summary>Normaliza o texto colado (espaços, falta de https://). null se não for um link http(s).</summary>
    public static Uri? Parse(string text)
    {
        var t = text.Trim().Trim('"', '\'', '<', '>');
        if (t.Length == 0) return null;
        if (!t.Contains("://")) t = "https://" + t;
        return Uri.TryCreate(t, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https") && u.Host.Contains('.')
            ? u : null;
    }

    public static bool IsYouTube(Uri u)
    {
        var h = u.Host.ToLowerInvariant();
        return h == "youtu.be" || h.EndsWith("youtube.com") || h.EndsWith("youtube-nocookie.com") || h.EndsWith("googlevideo.com");
    }

    /// <summary>Devolve o vídeo pronto a guardar, ou uma mensagem de erro (para mostrar e não adicionar).</summary>
    public static async Task<(VideoLink? Link, string? Error)> BuildAsync(Uri url, CancellationToken ct)
    {
        if (IsYouTube(url))
            return (null, "Os vídeos do YouTube não são suportados. Envia um link para um ficheiro de vídeo (.mp4, .mkv, .m3u8…).");

        var f = await FfmpegTools.ProbeAsync(url.ToString(), ct);
        if (f?.VideoCodec == null)
            return (null, "Este link não é um ficheiro de vídeo (ou não está acessível). Usa links diretos para .mp4, .mkv, .m3u8…");

        string id = Guid.NewGuid().ToString("N")[..10];
        string source = url.Host.ToLowerInvariant().Replace("www.", "");
        var ext = System.IO.Path.GetExtension(url.AbsolutePath).TrimStart('.').ToUpperInvariant();

        // nome: o do ficheiro; nomes genéricos de streams ("index", "master"…) passam a "Vídeo AV1 · 49:49"
        var name = Uri.UnescapeDataString(System.IO.Path.GetFileNameWithoutExtension(url.AbsolutePath)).Replace('.', ' ').Replace('_', ' ').Trim();
        string dur = f.DurationSec > 0 ? TimeSpan.FromSeconds(f.DurationSec).ToString(f.DurationSec >= 3600 ? @"h\:mm\:ss" : @"m\:ss") : "";
        string title = string.IsNullOrWhiteSpace(name) || GenericNameRx().IsMatch(name)
            ? $"Vídeo {f.VideoCodec.ToUpperInvariant()}" + (dur.Length > 0 ? " · " + dur : "")
            : name;

        long estimate = await EstimateSizeAsync(url, f, ct);
        var thumb = await FfmpegTools.ThumbnailAsync(url.ToString(), f.DurationSec, ct);

        var link = new VideoLink(id, url.ToString(), LinkKind.Video, title, thumb,
            $"{source}{(ext.Length is > 0 and <= 5 ? " · " + ext : "")} · {f.Describe}{(f.NeedsConversion ? " → H.264" : "")}",
            null, DateTime.UtcNow, f.NeedsConversion, f.VideoCodec, f.DurationSec,
            Status: LinkStatus.Preparing, SizeBytes: estimate, SizeIsEstimate: true);
        return (link, null);
    }

    /// <summary>Tamanho aproximado do MP4 final (antes de o preparar).</summary>
    private static async Task<long> EstimateSizeAsync(Uri url, MediaFormat f, CancellationToken ct)
    {
        if (f.NeedsConversion && f.DurationSec > 0)
            return (long)((FfmpegTools.ConvertVideoBitrate + 160_000) * f.DurationSec / 8);
        if (f.BitrateKbps > 0 && f.DurationSec > 0)
            return (long)(f.BitrateKbps * 1000.0 * f.DurationSec / 8);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            using var resp = await Http.SendAsync(req, ct);
            return resp.Content.Headers.ContentLength ?? 0;
        }
        catch { return 0; }
    }

    [GeneratedRegex(@"^(index|master|playlist|manifest|chunklist|video|stream|output)([\s-]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex GenericNameRx();
}
