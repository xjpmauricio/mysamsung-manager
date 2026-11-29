using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace MySamsungManager;

/// <summary>Formato de um vídeo (lido pelo ffmpeg) e se a TV o consegue reproduzir sozinha.</summary>
public sealed record MediaFormat(string? VideoCodec, string? AudioCodec, double DurationSec)
{
    // TV Samsung de 2018 (Tizen 4): H.264, HEVC, VP8/VP9; sem AV1.
    private static readonly string[] TvVideo = ["h264", "hevc", "vp8", "vp9", "mpeg4", "mpeg2video"];
    private static readonly string[] TvAudio = ["aac", "mp3", "ac3", "eac3", "opus", "vorbis", "mp2"];

    public bool NeedsConversion =>
        (VideoCodec != null && !TvVideo.Contains(VideoCodec)) || (AudioCodec != null && !TvAudio.Contains(AudioCodec));

    public string Describe => string.Join(" / ", new[] { VideoCodec, AudioCodec }.Where(c => c != null)).ToUpperInvariant();
}

public static partial class FfmpegTools
{
    public static string Path => System.IO.Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg.exe");
    public static bool Available => File.Exists(Path);

    private static readonly Lazy<Task<string>> EncoderProbe = new(PickEncoderAsync, LazyThreadSafetyMode.ExecutionAndPublication);
    public static Task<string> H264EncoderAsync() => EncoderProbe.Value;

    /// <summary>Lê os codecs e a duração de um vídeo (local ou na internet, incluindo HLS).</summary>
    public static async Task<MediaFormat?> ProbeAsync(string url, CancellationToken ct)
    {
        if (!Available) return null;
        var psi = new ProcessStartInfo(Path) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in new[] { "-hide_banner", "-rw_timeout", "15000000", "-i", url }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var text = await p.StandardError.ReadToEndAsync(t.Token);
            string? v = VideoRx().Match(text) is { Success: true } vm ? vm.Groups[1].Value : null;
            string? a = AudioRx().Match(text) is { Success: true } am ? am.Groups[1].Value : null;
            double dur = DurRx().Match(text) is { Success: true } dm && TimeSpan.TryParse(dm.Groups[1].Value, CultureInfo.InvariantCulture, out var d) ? d.TotalSeconds : 0;
            return v == null && a == null ? null : new MediaFormat(v, a, dur);
        }
        catch (OperationCanceledException) { return null; }
        finally { try { if (!p.HasExited) p.Kill(true); } catch { } }
    }

    /// <summary>
    /// Arranca a conversão para H.264/AAC em MP4 fragmentado (reproduzível em streaming pelo &lt;video&gt; da TV),
    /// a partir do instante <paramref name="startSec"/>. A saída sai pelo stdout.
    /// </summary>
    /// <param name="hlsDir">Se indicado, escreve HLS nessa pasta (index.m3u8 + seg*.ts) em vez de MP4 no stdout.</param>
    public static async Task<Process> StartConversionAsync(string url, double startSec, string? hlsDir = null)
    {
        var enc = await H264EncoderAsync();
        var inv = CultureInfo.InvariantCulture;
        var psi = new ProcessStartInfo(Path)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin", "-rw_timeout", "15000000",
                                      "-hwaccel", "cuda" }; // AV1/HEVC descodificados pela placa gráfica (se não houver, o ffmpeg usa o CPU)
        // em HLS não há "travão" da rede: limita a 3× o tempo real para não converter o filme inteiro para o disco
        if (hlsDir != null) args.AddRange(["-readrate", "3"]);
        // HLS: o "-ss" do ffmpeg descarrega todos os segmentos até lá — em vez disso, uma lista que já começa no segmento certo.
        var hls = startSec > 0.5 ? await HlsFromAsync(url, startSec, hlsDir) : null;
        if (hls != null)
        {
            args.AddRange(["-protocol_whitelist", "file,http,https,tcp,tls,crypto", "-i", hls.Value.Path]);
            if (startSec - hls.Value.SegmentStart > 0.3) args.AddRange(["-ss", (startSec - hls.Value.SegmentStart).ToString("0.###", inv)]);
        }
        else
        {
            if (startSec > 0.5) args.AddRange(["-ss", startSec.ToString("0.###", inv)]);
            args.AddRange(["-i", url]);
        }
        args.AddRange(["-map", "0:v:0", "-map", "0:a:0?", "-sn", "-dn",
                       "-vf", "scale=-2:'min(1080,ih)':flags=bicubic,format=yuv420p"]);
        args.AddRange(enc switch
        {
            "h264_nvenc" => ["-c:v", "h264_nvenc", "-preset", "p4", "-rc", "vbr", "-b:v", "6M", "-maxrate", "9M", "-bufsize", "12M"],
            "h264_qsv" => ["-c:v", "h264_qsv", "-preset", "medium", "-b:v", "6M"],
            "h264_amf" => ["-c:v", "h264_amf", "-quality", "balanced", "-b:v", "6M"],
            _ => ["-c:v", "libx264", "-preset", "veryfast", "-crf", "21"],
        });
        args.AddRange(["-g", "48", "-keyint_min", "48", "-profile:v", "high", "-c:a", "aac", "-b:a", "160k", "-ac", "2"]);
        if (hlsDir == null)
            args.AddRange(["-movflags", "frag_keyframe+empty_moov+default_base_moof", "-f", "mp4", "pipe:1"]);
        else
            // HLS (o que o leitor da TV Samsung aceita bem): segmentos de 2 s, a lista vai crescendo enquanto converte
            args.AddRange(["-f", "hls", "-hls_time", "2", "-hls_list_size", "0", "-hls_playlist_type", "event",
                           "-hls_segment_filename", System.IO.Path.Combine(hlsDir, "seg%05d.ts"), System.IO.Path.Combine(hlsDir, "index.m3u8")]);
        foreach (var a in args) psi.ArgumentList.Add(a);
        Log.Write($"conversão ({enc}) desde {startSec:0}s: {url[..Math.Min(80, url.Length)]}…");
        var p = Process.Start(psi)!;
        if (hlsDir != null) _ = p.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        _ = Task.Run(async () =>
        {
            string? line;
            while ((line = await p.StandardError.ReadLineAsync()) != null) Log.Write("ffmpeg: " + line);
        });
        return p;
    }

    private static readonly System.Net.Http.HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    /// <summary>
    /// Se <paramref name="url"/> for HLS, escreve uma lista local com os segmentos a partir do que contém <paramref name="startSec"/>.
    /// Devolve o ficheiro e o instante em que esse segmento começa; null se não for HLS (ou não der).
    /// </summary>
    private static async Task<(string Path, double SegmentStart)?> HlsFromAsync(string url, double startSec, string? dir)
    {
        if (!new Uri(url).AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var baseUri = new Uri(url);
            var text = await Http.GetStringAsync(baseUri);
            if (text.Contains("#EXT-X-STREAM-INF")) // lista "mestre": usa a primeira variante
            {
                var variant = text.Split('\n').Select(l => l.Trim()).First(l => l.Length > 0 && !l.StartsWith('#'));
                baseUri = new Uri(baseUri, variant);
                text = await Http.GetStringAsync(baseUri);
            }

            var header = new List<string>();
            var segments = new List<(double Start, string Inf, string Uri)>();
            double t = 0;
            string? inf = null;
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line == "#EXT-X-ENDLIST") continue;
                if (line.StartsWith("#EXTINF:")) { inf = line; continue; }
                if (line.StartsWith('#'))
                {
                    if (segments.Count == 0 && !line.StartsWith("#EXT-X-MEDIA-SEQUENCE"))
                        header.Add(MapUriRx().Replace(line, m => $"URI=\"{new Uri(baseUri, m.Groups[1].Value)}\"")); // EXT-X-MAP / chaves
                    continue;
                }
                if (inf == null) continue;
                double d = double.TryParse(inf[8..].Split(',')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ? x : 0;
                segments.Add((t, inf, new Uri(baseUri, line).ToString()));
                t += d;
                inf = null;
            }
            int k = segments.FindLastIndex(s => s.Start <= startSec);
            if (k <= 0) return null;

            var sb = new System.Text.StringBuilder();
            foreach (var h in header) sb.Append(h).Append('\n');
            sb.Append("#EXT-X-MEDIA-SEQUENCE:").Append(k + 1).Append('\n');
            foreach (var s in segments.Skip(k)) sb.Append(s.Inf).Append('\n').Append(s.Uri).Append('\n');
            sb.Append("#EXT-X-ENDLIST\n");
            // na pasta da sessão (apagada no fim); sem sessão, na pasta temporária
            var file = System.IO.Path.Combine(dir ?? System.IO.Path.GetTempPath(), dir != null ? "source.m3u8" : $"mysamsung-{Guid.NewGuid():N}.m3u8");
            await File.WriteAllTextAsync(file, sb.ToString());
            Log.Write($"HLS: começa no segmento {k + 1}/{segments.Count} ({segments[k].Start:0}s) para {startSec:0}s");
            return (file, segments[k].Start);
        }
        catch (Exception ex)
        {
            Log.Write("HLS: " + ex.Message);
            return null;
        }
    }

    [GeneratedRegex(@"URI=""([^""]+)""")] private static partial Regex MapUriRx();

    private static async Task<string> PickEncoderAsync()
    {
        foreach (var enc in new[] { "h264_nvenc", "h264_qsv", "h264_amf" })
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo(Path,
                    $"-hide_banner -loglevel error -f lavfi -i color=c=black:s=1280x720:d=0.2 -c:v {enc} -f null -")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true })!;
                _ = p.StandardError.ReadToEndAsync();
                using var t = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await p.WaitForExitAsync(t.Token);
                if (p.ExitCode == 0) return enc;
            }
            catch { }
        }
        return "libx264";
    }

    [GeneratedRegex(@"Stream #\d+:\d+[^:]*: Video: (\w+)")] private static partial Regex VideoRx();
    [GeneratedRegex(@"Stream #\d+:\d+[^:]*: Audio: (\w+)")] private static partial Regex AudioRx();
    [GeneratedRegex(@"Duration:\s*(\d+:\d+:\d+(?:\.\d+)?)")] private static partial Regex DurRx();
}
