using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace MySamsungManager;

/// <summary>
/// Um link verificado no PC, pronto a mandar à TV para ela o descarregar. O PC não descarrega o filme:
/// só lê o tamanho, o tipo e (para MKV com mais de 2 GB) o cabeçalho e o índice, para planear as partes.
/// </summary>
public sealed record DownloadPlan(string Url, string Title, string FileName, string Ext, long Size, string Container,
    double DurationSec, List<MkvPart>? Parts)
{
    public string Describe => Container.ToUpperInvariant()
        + (DurationSec > 0 ? " · " + TimeSpan.FromSeconds(DurationSec).ToString(DurationSec >= 3600 ? @"h\:mm\:ss" : @"m\:ss") : "");
}

public static partial class DownloadProbe
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.None,
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 10,
    }) { Timeout = TimeSpan.FromSeconds(20) };

    static DownloadProbe() =>
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (SMART-TV; Linux; Tizen 4.0) mysamsung");

    /// <summary>Links colados (um por linha, ou separados por espaços): só os http(s), sem repetidos.</summary>
    public static List<Uri> ParseMany(string text) =>
        LinkRx().Matches(text).Select(m => LinkMeta.Parse(m.Value.TrimEnd('.', ',', ';', ')')))
            .Where(u => u != null).Select(u => u!).DistinctBy(u => u.AbsoluteUri).ToList();

    public static async Task<(DownloadPlan? Plan, string? Error)> ProbeAsync(Uri url, CancellationToken ct)
    {
        if (LinkMeta.IsYouTube(url)) return (null, "Os vídeos do YouTube não são suportados: usa um link direto para o ficheiro.");
        HttpResponseMessage resp;
        byte[] first;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(0, 65535);
            resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
                return (null, resp.StatusCode switch
                {
                    HttpStatusCode.NotFound or HttpStatusCode.Gone => "O ficheiro não existe (o link pode ter expirado).",
                    HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => "O servidor recusou o acesso (link expirado ou precisa de sessão iniciada).",
                    _ => $"O servidor respondeu com erro {(int)resp.StatusCode}.",
                });
            first = await ReadSomeAsync(resp, 65536, ct);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return (null, "O servidor não respondeu a tempo."); }
        catch (HttpRequestException ex) { return (null, "Não foi possível ligar ao servidor (" + ex.Message + ")."); }

        using (resp)
        {
            var type = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (type.StartsWith("text/html") || type.StartsWith("application/xhtml") || LooksLikeHtml(first))
                return (null, "Este link abre uma página web, não um ficheiro de vídeo. Usa o link direto para o ficheiro.");
            if (type is "application/vnd.apple.mpegurl" or "application/x-mpegurl" || first.Length > 7 && System.Text.Encoding.ASCII.GetString(first, 0, 7) == "#EXTM3U")
                return (null, "Streams .m3u8 não podem ser descarregados pela TV (são centenas de bocados). Usa o separador Enviar.");

            bool ranges = resp.StatusCode == HttpStatusCode.PartialContent;
            long size = ranges ? resp.Content.Headers.ContentRange?.Length ?? -1 : resp.Content.Headers.ContentLength ?? -1;
            var finalUrl = resp.RequestMessage?.RequestUri ?? url;

            string container = Sniff(first);
            if (container == "") return (null, "O link não é um ficheiro de vídeo que a TV leia (.mkv, .mp4, .ts, .avi…).");

            // nome do ficheiro: Content-Disposition, senão o fim do link (o final, depois de redireções)
            string? fn = resp.Content.Headers.ContentDisposition?.FileNameStar ?? resp.Content.Headers.ContentDisposition?.FileName;
            fn = fn?.Trim('"');
            if (string.IsNullOrWhiteSpace(fn)) fn = Uri.UnescapeDataString(Path.GetFileName(finalUrl.AbsolutePath));
            if (string.IsNullOrWhiteSpace(fn) || !fn.Contains('.')) fn = Uri.UnescapeDataString(Path.GetFileName(url.AbsolutePath));
            string ext = container switch { "mkv" => "mkv", "webm" => "webm", "mp4" => "mp4", "ts" => "ts", "avi" => "avi", _ => container };
            var stem = Path.GetFileNameWithoutExtension(fn ?? "");
            if (string.IsNullOrWhiteSpace(stem) || GenericRx().IsMatch(stem)) stem = "Filme " + DateTime.Now.ToString("yyyy-MM-dd HHmm");
            string fileName = SafeName(stem);
            string title = Regex.Replace(stem, @"[._]+", " ").Trim();

            if (size <= 0)
                return (null, "O servidor não diz o tamanho do ficheiro: não dá para confirmar o espaço nem retomar o download.");

            double dur = 0;
            List<MkvPart>? parts = null;
            if (size > MkvSplitter.MaxPartBytes)
            {
                if (container != "mkv" && container != "webm")
                    return (null, $"Tem {LinkItem.FormatSize(size)}: a TV não grava ficheiros com mais de 2 GB e só consegue partir ficheiros MKV. " +
                                  $"Este é {container.ToUpperInvariant()}.");
                if (!ranges)
                    return (null, $"Tem {LinkItem.FormatSize(size)} e o servidor não deixa descarregar por partes: a TV não grava ficheiros com mais de 2 GB.");
                var src = new HttpRangeSource(url, size);
                var (plan, err) = await MkvSplitter.PlanAsync(src, ct);
                if (plan == null) return (null, err);
                parts = plan.Parts;
                dur = plan.DurationSec;
            }
            else if (container is "mkv" or "webm")
            {
                try { dur = await MkvDurationAsync(new HttpRangeSource(url, size), first, ct); } catch { }
            }
            return (new DownloadPlan(url.AbsoluteUri, title, fileName, ext, size, container, dur, parts), null);
        }
    }

    /// <summary>Nome de ficheiro aceite pela TV e pelo Windows (sem / \ : * ? " &lt; &gt; |).</summary>
    public static string SafeName(string s)
    {
        s = Regex.Replace(s, @"[\\/:*?""<>|\x00-\x1F]+", " ").Trim().Trim('.');
        s = Regex.Replace(s, @"\s{2,}", " ");
        if (s.Length > 120) s = s[..120].Trim();
        return s.Length == 0 ? "Filme" : s;
    }

    private static async Task<byte[]> ReadSomeAsync(HttpResponseMessage resp, int max, CancellationToken ct)
    {
        await using var s = await resp.Content.ReadAsStreamAsync(ct);
        var buf = new byte[max];
        int got = 0;
        while (got < max)
        {
            int n = await s.ReadAsync(buf.AsMemory(got), ct);
            if (n <= 0) break;
            got += n;
        }
        return buf[..got];
    }

    private static bool LooksLikeHtml(byte[] b)
    {
        var t = System.Text.Encoding.ASCII.GetString(b, 0, Math.Min(b.Length, 512)).TrimStart().ToLowerInvariant();
        return t.StartsWith("<!doctype html") || t.StartsWith("<html") || t.StartsWith("<?xml") || t.StartsWith("{");
    }

    /// <summary>Tipo pelo conteúdo (não pela extensão do link).</summary>
    private static string Sniff(byte[] b)
    {
        if (b.Length >= 4 && b[0] == 0x1A && b[1] == 0x45 && b[2] == 0xDF && b[3] == 0xA3)
            return System.Text.Encoding.ASCII.GetString(b, 0, Math.Min(b.Length, 64)).Contains("webm") ? "webm" : "mkv";
        if (b.Length >= 12 && b[4] == 'f' && b[5] == 't' && b[6] == 'y' && b[7] == 'p') return "mp4";
        if (b.Length >= 377 && b[0] == 0x47 && b[188] == 0x47 && b[376] == 0x47) return "ts";
        if (b.Length >= 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'A' && b[9] == 'V' && b[10] == 'I') return "avi";
        return "";
    }

    private static async Task<double> MkvDurationAsync(IRangeSource src, byte[] first, CancellationToken ct)
    {
        // a duração está no Info, logo no início (o planeador sabe lê-la; aqui basta um plano "falso" sem cortes)
        var (plan, _) = await MkvSplitter.PlanAsync(src, ct, long.MaxValue / 4);
        return plan?.DurationSec ?? 0;
    }

    [GeneratedRegex(@"(https?://|www\.)[^\s""'<>]+", RegexOptions.IgnoreCase)] private static partial Regex LinkRx();
    [GeneratedRegex(@"^(index|download|video|file|stream|get|dl|watch|play)$", RegexOptions.IgnoreCase)] private static partial Regex GenericRx();
}

/// <summary>Leitura por HTTP Range (exige "206 Partial Content").</summary>
public sealed class HttpRangeSource(Uri url, long length) : IRangeSource
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };
    public long Length => length;

    public async Task<byte[]> ReadAsync(long offset, int count, CancellationToken ct)
    {
        if (count <= 0) return [];
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Range = new RangeHeaderValue(offset, offset + count - 1);
                req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (SMART-TV; Linux; Tizen 4.0) mysamsung");
                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (resp.StatusCode != HttpStatusCode.PartialContent) throw new IOException("o servidor não aceita pedidos por partes");
                var data = await resp.Content.ReadAsByteArrayAsync(ct);
                return data.Length > count ? data[..count] : data;
            }
            catch (Exception) when (attempt < 2 && !ct.IsCancellationRequested) { await Task.Delay(500, ct); }
        }
    }
}

/// <summary>Um ficheiro local como fonte (testes do planeador).</summary>
public sealed class FileRangeSource(string path) : IRangeSource
{
    public long Length { get; } = new FileInfo(path).Length;

    public async Task<byte[]> ReadAsync(long offset, int count, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        fs.Seek(offset, SeekOrigin.Begin);
        var b = new byte[(int)Math.Min(count, Math.Max(0, Length - offset))];
        int got = 0;
        while (got < b.Length) { int n = await fs.ReadAsync(b.AsMemory(got), ct); if (n <= 0) break; got += n; }
        return b;
    }
}
