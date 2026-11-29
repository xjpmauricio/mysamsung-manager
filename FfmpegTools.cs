using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace MySamsungManager;

/// <summary>Formato de um vídeo (lido pelo ffmpeg) e se a TV o consegue reproduzir sozinha.</summary>
public sealed record MediaFormat(string? VideoCodec, string? AudioCodec, double DurationSec, int BitrateKbps)
{
    // TV Samsung de 2018 (Tizen 4): H.264, HEVC, VP8/VP9; sem AV1.
    private static readonly string[] TvVideo = ["h264", "hevc", "vp8", "vp9", "mpeg4", "mpeg2video"];
    // áudio que pode ir tal como está dentro de um MP4 e que a TV lê
    public static readonly string[] Mp4Audio = ["aac", "mp3", "ac3", "eac3"];

    public bool NeedsConversion => VideoCodec != null && !TvVideo.Contains(VideoCodec);

    public string Describe => string.Join(" / ", new[] { VideoCodec, AudioCodec }.Where(c => c != null)).ToUpperInvariant();
}

public static partial class FfmpegTools
{
    /// <summary>Bitrate de vídeo usado ao converter (H.264 até 1080p).</summary>
    public const int ConvertVideoBitrate = 5_000_000;

    public static string Path => System.IO.Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg.exe");
    public static bool Available => File.Exists(Path);

    private static readonly Lazy<Task<string>> EncoderProbe = new(PickEncoderAsync, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Lê os codecs, a duração e o bitrate de um vídeo (local ou na internet, incluindo HLS).</summary>
    public static async Task<MediaFormat?> ProbeAsync(string url, CancellationToken ct)
    {
        if (!Available) return null;
        var (code, _, err) = await RunAsync(["-hide_banner", "-rw_timeout", "15000000", "-i", url], TimeSpan.FromSeconds(30), ct);
        string? v = VideoRx().Match(err) is { Success: true } vm ? vm.Groups[1].Value : null;
        string? a = AudioRx().Match(err) is { Success: true } am ? am.Groups[1].Value : null;
        double dur = DurRx().Match(err) is { Success: true } dm && TimeSpan.TryParse(dm.Groups[1].Value, CultureInfo.InvariantCulture, out var d) ? d.TotalSeconds : 0;
        int br = BitrateRx().Match(err) is { Success: true } bm ? int.Parse(bm.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        return v == null && a == null ? null : new MediaFormat(v, a, dur, br);
    }

    /// <summary>
    /// Instante para a imagem de pré-visualização: alguns minutos dentro do vídeo, para não apanhar
    /// o genérico/títulos do início (≈15% da duração, entre 1,5 e 10 min; vídeos curtos: a 30%).
    /// </summary>
    public static double ThumbnailTime(double durationSec) =>
        durationSec <= 0 ? 90 : durationSec < 120 ? durationSec * 0.3 : Math.Clamp(durationSec * 0.15, 90, 600);

    /// <summary>
    /// Imagem de pré-visualização (JPEG 480 px) como data: URI, tirada a <see cref="ThumbnailTime"/>. null se falhar.
    /// Funciona melhor com o MP4 já preparado (local, H.264); com links HLS não tenta (saltar é muito lento).
    /// </summary>
    public static async Task<string?> ThumbnailAsync(string source, double durationSec, CancellationToken ct)
    {
        if (!Available) return null;
        bool local = File.Exists(source);
        double at = ThumbnailTime(durationSec);
        if (!local && new Uri(source).AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            return await HlsThumbnailAsync(source, at, ct);
        var args = new List<string> { "-hide_banner", "-loglevel", "error" };
        if (!local) args.AddRange(["-hwaccel", "cuda", "-rw_timeout", "15000000"]);
        args.AddRange(["-ss", at.ToString("0.##", CultureInfo.InvariantCulture), "-i", source,
                       "-frames:v", "1", "-vf", "scale=480:-2,format=yuvj420p", "-q:v", "5", "-f", "image2", "-c:v", "mjpeg", "pipe:1"]);
        var (code, jpg, err) = await RunAsync(args, TimeSpan.FromSeconds(local ? 20 : 40), ct, binaryOut: true);
        if (code != 0 || jpg.Length < 500) { Log.Write($"imagem de pré-visualização falhou ({code}): {err.Trim()}"); return null; }
        return "data:image/jpeg;base64," + Convert.ToBase64String(jpg);
    }

    /// <summary>
    /// Prepara o MP4 que vai para a pen da TV: copia o vídeo se a TV o lê (rápido, sem perda) ou converte para H.264
    /// (placa gráfica). O áudio vai como está se for AAC/MP3/AC3/E-AC3; senão AAC. "faststart" para tocar de imediato.
    /// </summary>
    public static async Task<(bool Ok, string? Error)> PrepareAsync(VideoLink link, string outFile, Action<double> progress, CancellationToken ct)
    {
        var fmt = await ProbeAsync(link.Url, ct);
        if (fmt?.VideoCodec == null) return (false, "O vídeo deixou de estar acessível (o link pode ter expirado).");
        var enc = fmt.NeedsConversion ? await EncoderProbe.Value : null;

        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error", "-rw_timeout", "30000000" };
        if (fmt.NeedsConversion) args.AddRange(["-hwaccel", "cuda"]);
        args.AddRange(["-i", link.Url, "-map", "0:v:0", "-map", "0:a:0?", "-sn", "-dn"]);
        if (fmt.NeedsConversion)
        {
            args.AddRange(["-vf", "scale=-2:'min(1080,ih)':flags=bicubic,format=yuv420p"]);
            args.AddRange(enc switch
            {
                "h264_nvenc" => ["-c:v", "h264_nvenc", "-preset", "p5", "-rc", "vbr", "-b:v", "5M", "-maxrate", "8M", "-bufsize", "10M"],
                "h264_qsv" => ["-c:v", "h264_qsv", "-preset", "medium", "-b:v", "5M"],
                "h264_amf" => ["-c:v", "h264_amf", "-quality", "balanced", "-b:v", "5M"],
                _ => ["-c:v", "libx264", "-preset", "fast", "-crf", "21"],
            });
            args.AddRange(["-g", "48", "-profile:v", "high"]);
        }
        else
        {
            args.AddRange(["-c:v", "copy"]);
            if (fmt.VideoCodec == "hevc") args.AddRange(["-tag:v", "hvc1"]);
        }
        if (fmt.AudioCodec != null && MediaFormat.Mp4Audio.Contains(fmt.AudioCodec)) args.AddRange(["-c:a", "copy"]);
        else args.AddRange(["-c:a", "aac", "-b:a", "160k", "-ac", "2"]);
        args.AddRange(["-movflags", "+faststart", "-progress", "pipe:1", "-nostats", "-f", "mp4", "-y", outFile]);

        Log.Write($"preparar {link.Id}: {(fmt.NeedsConversion ? $"converter ({enc})" : "copiar")} {fmt.Describe}");
        var psi = new ProcessStartInfo(Path) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        ChildProcessKiller.Track(p);
        var errTask = p.StandardError.ReadToEndAsync();
        using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } });
        string? line;
        double dur = fmt.DurationSec > 0 ? fmt.DurationSec : link.DurationSec;
        while ((line = await p.StandardOutput.ReadLineAsync()) != null)
        {
            if (line.StartsWith("out_time_us=") && dur > 0 && long.TryParse(line[12..], out var us) && us > 0)
                progress(Math.Min(0.99, us / 1e6 / dur));
        }
        await p.WaitForExitAsync(CancellationToken.None);
        var err = await errTask;
        if (ct.IsCancellationRequested) return (false, "cancelado");
        if (p.ExitCode != 0)
        {
            Log.Write($"preparar {link.Id} falhou: {err}");
            var last = err.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
            return (false, "Não foi possível preparar o vídeo" + (last != null ? $": {last}" : "."));
        }
        progress(1);
        return (true, null);
    }

    private static readonly System.Net.Http.HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>
    /// Imagem de um link HLS sem descarregar o vídeo todo: lê a lista, descarrega só o segmento que contém
    /// <paramref name="at"/> (e o "init" dos segmentos fMP4), junta-os num ficheiro e tira a imagem daí.
    /// </summary>
    private static async Task<string?> HlsThumbnailAsync(string url, double at, CancellationToken ct)
    {
        string? tmp = null;
        try
        {
            var baseUri = new Uri(url);
            var text = await Http.GetStringAsync(baseUri, ct);
            if (text.Contains("#EXT-X-STREAM-INF")) // lista "mestre": primeira variante
            {
                var variant = text.Split('\n').Select(l => l.Trim()).First(l => l.Length > 0 && !l.StartsWith('#'));
                baseUri = new Uri(baseUri, variant);
                text = await Http.GetStringAsync(baseUri, ct);
            }
            string? init = null, seg = null;
            double t = 0, segStart = 0;
            double? inf = null;
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("#EXT-X-MAP") && MapUriRx().Match(line) is { Success: true } m) init = new Uri(baseUri, m.Groups[1].Value).ToString();
                else if (line.StartsWith("#EXTINF:"))
                    inf = double.TryParse(line[8..].Split(',')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
                else if (line.Length > 0 && !line.StartsWith('#') && inf != null)
                {
                    seg = new Uri(baseUri, line).ToString();
                    segStart = t;
                    t += inf.Value;
                    inf = null;
                    if (t > at) break; // este segmento contém o instante pedido
                }
            }
            if (seg == null) return null;
            tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"mysamsung-thumb-{Guid.NewGuid():N}.mp4");
            await using (var fs = File.Create(tmp))
            {
                if (init != null) await fs.WriteAsync(await Http.GetByteArrayAsync(init, ct), ct);
                await fs.WriteAsync(await Http.GetByteArrayAsync(seg, ct), ct);
            }
            var (code, jpg, err) = await RunAsync(
                ["-hide_banner", "-loglevel", "error", "-hwaccel", "cuda", "-ss", Math.Max(0, at - segStart).ToString("0.##", CultureInfo.InvariantCulture),
                 "-i", tmp, "-frames:v", "1", "-vf", "scale=480:-2,format=yuvj420p", "-q:v", "5", "-f", "image2", "-c:v", "mjpeg", "pipe:1"],
                TimeSpan.FromSeconds(20), ct, binaryOut: true);
            if (code != 0 || jpg.Length < 500)
            {
                // segmento MPEG-TS ou sem "init": tenta do início do segmento
                (code, jpg, err) = await RunAsync(
                    ["-hide_banner", "-loglevel", "error", "-hwaccel", "cuda", "-i", tmp, "-frames:v", "1",
                     "-vf", "scale=480:-2,format=yuvj420p", "-q:v", "5", "-f", "image2", "-c:v", "mjpeg", "pipe:1"],
                    TimeSpan.FromSeconds(20), ct, binaryOut: true);
            }
            if (code != 0 || jpg.Length < 500) { Log.Write($"imagem HLS falhou ({code}): {err.Trim()}"); return null; }
            return "data:image/jpeg;base64," + Convert.ToBase64String(jpg);
        }
        catch (Exception ex) { Log.Write("imagem HLS: " + ex.Message); return null; }
        finally { if (tmp != null) try { File.Delete(tmp); } catch { } }
    }

    [GeneratedRegex(@"URI=""([^""]+)""")] private static partial Regex MapUriRx();

    /// <summary>Corre o ffmpeg e devolve (código, stdout, stderr).</summary>
    private static async Task<(int Code, byte[] Out, string Err)> RunAsync(IEnumerable<string> args, TimeSpan timeout, CancellationToken ct, bool binaryOut = false)
    {
        var psi = new ProcessStartInfo(Path) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        ChildProcessKiller.Track(p);
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(timeout);
        try
        {
            var outTask = Task.Run(async () => { using var ms = new MemoryStream(); await p.StandardOutput.BaseStream.CopyToAsync(ms, t.Token); return ms.ToArray(); });
            var err = await p.StandardError.ReadToEndAsync(t.Token);
            var bytes = await outTask;
            await p.WaitForExitAsync(t.Token);
            return (p.ExitCode, bytes, err);
        }
        catch (OperationCanceledException) { return (-1, [], ""); }
        finally { try { if (!p.HasExited) p.Kill(true); } catch { } }
    }

    private static async Task<string> PickEncoderAsync()
    {
        foreach (var enc in new[] { "h264_nvenc", "h264_qsv", "h264_amf" })
        {
            var (code, _, _) = await RunAsync(["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=1280x720:d=0.2",
                                               "-c:v", enc, "-f", "null", "-"], TimeSpan.FromSeconds(8), CancellationToken.None);
            if (code == 0) return enc;
        }
        return "libx264";
    }

    [GeneratedRegex(@"Stream #\d+:\d+[^:]*: Video: (\w+)")] private static partial Regex VideoRx();
    [GeneratedRegex(@"Stream #\d+:\d+[^:]*: Audio: (\w+)")] private static partial Regex AudioRx();
    [GeneratedRegex(@"Duration:\s*(\d+:\d+:\d+(?:\.\d+)?)")] private static partial Regex DurRx();
    [GeneratedRegex(@"Duration:[^\n]*bitrate:\s*(\d+) kb/s")] private static partial Regex BitrateRx();
}
