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

    /// <summary>Extensões de vídeo aceites ao escolher ficheiros do PC.</summary>
    public static readonly string[] VideoExtensions =
        [".mkv", ".mp4", ".m4v", ".mov", ".avi", ".wmv", ".ts", ".m2ts", ".mts", ".webm", ".mpg", ".mpeg", ".vob", ".flv", ".ogv", ".3gp", ".divx", ".asf"];

    public static bool IsVideoFile(string path) => VideoExtensions.Contains(System.IO.Path.GetExtension(path).ToLowerInvariant());

    /// <summary>
    /// Vídeo escolhido no PC: o mesmo que um link, mas o "url" é o caminho do ficheiro.
    /// Plan: o que vai acontecer (tal como está / converter) e as faixas encontradas.
    /// </summary>
    public static async Task<(VideoLink? Link, string? Error, string? Plan)> BuildFromFileAsync(string path, CancellationToken ct)
    {
        var name0 = System.IO.Path.GetFileName(path);
        if (!System.IO.File.Exists(path)) return (null, $"O ficheiro já não existe: {name0}", null);
        var f = await FfmpegTools.ProbeAsync(path, ct);
        if (f?.VideoCodec == null) return (null, "Não é um vídeo que se consiga ler.", null);

        string id = Guid.NewGuid().ToString("N")[..10];
        var extLower = System.IO.Path.GetExtension(path).ToLowerInvariant();
        var ext = extLower.TrimStart('.').ToUpperInvariant();
        var title = System.IO.Path.GetFileNameWithoutExtension(path).Replace('.', ' ').Replace('_', ' ').Trim();
        long fileSize = new System.IO.FileInfo(path).Length;

        // mesmas regras do FfmpegTools.PrepareAsync
        var audio = f.Info.Audio;
        var badAudio = audio.Where(a => !MediaFormat.Mp4Audio.Contains(a.Codec)).Select(a => a.Codec.ToUpperInvariant()).Distinct().ToList();
        bool direct = !f.NeedsConversion && badAudio.Count == 0 && extLower is ".mkv" or ".mp4" or ".m4v" or ".mov";
        long estOut0 = f.NeedsConversion && f.DurationSec > 0 ? (long)((FfmpegTools.ConvertVideoBitrate + 192_000 * Math.Max(1, audio.Count)) * f.DurationSec / 8) : fileSize;
        int partsCount = estOut0 > FfmpegTools.MaxPartBytes ? (int)Math.Ceiling(estOut0 / (FfmpegTools.MaxPartBytes * 0.8)) : 1;
        if (partsCount > 1) direct = false;
        int subs = await Task.Run(() => SubtitleFinder.Find(path).Count(o => o.IsMatch), ct) + f.Info.Subtitles.Count(x => x.IsText);
        string plan = f.NeedsConversion ? $"Converte o vídeo ({f.VideoCodec!.ToUpperInvariant()}{(f.Info.Is10Bit && f.VideoCodec == "h264" ? " 10 bits" : "")} → H.264)"
                    : direct ? "Vai tal como está"
                    : badAudio.Count > 0 ? $"Converte o áudio ({string.Join(", ", badAudio)} → AAC)"
                    : partsCount > 1 ? "Copiado sem perda"
                    : "Passa a MP4 sem perda";
        if (partsCount > 1) plan += $" · em ≈ {partsCount} partes (a TV não grava ficheiros com mais de 2 GB)";
        plan += $" · {f.Info.VideoSummary} · {audio.Count} {(audio.Count == 1 ? "áudio" : "áudios")} · " +
                (subs == 0 ? "sem legendas" : subs == 1 ? "1 legenda" : $"{subs} legendas");

        long estimate = estOut0;
        var thumb = await FfmpegTools.ThumbnailAsync(path, f.DurationSec, ct);
        var link = new VideoLink(id, path, LinkKind.Video, title, thumb,
            $"PC · {ext} · {f.Describe}{(f.NeedsConversion ? " → H.264" : "")}",
            null, DateTime.UtcNow, f.NeedsConversion, f.VideoCodec, f.DurationSec,
            Status: LinkStatus.Preparing, SizeBytes: estimate, SizeIsEstimate: !direct);
        return (link, null, plan);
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
