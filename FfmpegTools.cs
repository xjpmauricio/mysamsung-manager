using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace MySamsungManager;

/// <summary>Formato de um vídeo (lido pelo ffmpeg) e se a TV o consegue reproduzir sozinha.</summary>
public sealed record MediaFormat(string? VideoCodec, string? AudioCodec, double DurationSec, int BitrateKbps, MediaInfo Info)
{
    // TV Samsung de 2018 (Tizen 4): H.264 (8 bits), HEVC, VP9, MPEG-4; sem AV1, VC-1, nem H.264 de 10 bits.
    private static readonly string[] TvVideo = ["h264", "hevc", "vp9", "mpeg4"];
    // áudio que pode ir tal como está (MP4/MKV) e que a TV lê; DTS e TrueHD não (Samsung 2018+)
    public static readonly string[] Mp4Audio = ["aac", "mp3", "ac3", "eac3"];

    public bool NeedsConversion => VideoCodec != null && (!TvVideo.Contains(VideoCodec) || (VideoCodec == "h264" && Info.Is10Bit));

    public string Describe => string.Join(" / ", new[] { VideoCodec, AudioCodec }.Where(c => c != null)).ToUpperInvariant();
}

/// <summary>Faixa de áudio do ficheiro que vai para a TV (pela mesma ordem do ficheiro).</summary>
public sealed record AudioInfo(string? Lang, string Name, string Detail, bool Default);

/// <summary>Legendas (.srt UTF-8 em /files/{id}.s{N}.srt). Group: "file" = .srt ao lado do filme; "embedded" = dentro do ficheiro.</summary>
public sealed record SubInfo(int N, string? Lang, string Name, string Detail, string Group, bool Forced);

/// <summary>Uma parte de um vídeo grande (/files/{id}.p{NN}.mkv): a TV não grava ficheiros com mais de 2 GB.</summary>
public sealed record PartInfo(int N, long Bytes, double Start, double Duration);

/// <summary>Resultado da preparação.</summary>
public sealed record PrepareResult(bool Ok, string? Error, string Ext = "mp4", string? DirectPath = null, string? VideoInfo = null,
    IReadOnlyList<AudioInfo>? Audio = null, IReadOnlyList<SubInfo>? Subs = null, int Width = 0, int Height = 0,
    IReadOnlyList<PartInfo>? Parts = null);

public static partial class FfmpegTools
{
    /// <summary>Bitrate de vídeo usado ao converter (H.264 até 1080p).</summary>
    public const int ConvertVideoBitrate = 5_000_000;

    /// <summary>Tamanho máximo de cada ficheiro na pen (a TV falha aos 2 GiB = 2 147 483 648 bytes).</summary>
    public const long MaxPartBytes = 1_900_000_000;

    public static string Path => System.IO.Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg.exe");
    public static bool Available => File.Exists(Path);

    private static readonly Lazy<Task<string>> EncoderProbe = new(PickEncoderAsync, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Lê os codecs, a duração e o bitrate de um vídeo (local ou na internet, incluindo HLS).</summary>
    public static async Task<MediaFormat?> ProbeAsync(string url, CancellationToken ct)
    {
        if (!Available) return null;
        bool local = File.Exists(url);
        var (code, _, err) = await RunAsync(local ? ["-hide_banner", "-i", url] : ["-hide_banner", "-rw_timeout", "15000000", "-i", url], TimeSpan.FromSeconds(30), ct);
        string? v = VideoRx().Match(err) is { Success: true } vm ? vm.Groups[1].Value : null;
        string? a = AudioRx().Match(err) is { Success: true } am ? am.Groups[1].Value : null;
        double dur = DurRx().Match(err) is { Success: true } dm && TimeSpan.TryParse(dm.Groups[1].Value, CultureInfo.InvariantCulture, out var d) ? d.TotalSeconds : 0;
        int br = BitrateRx().Match(err) is { Success: true } bm ? int.Parse(bm.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        return v == null && a == null ? null : new MediaFormat(v, a, dur, br, MediaProbe.Parse(url, err));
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
    /// Prepara o vídeo que vai para a pen da TV:
    ///  • ficheiro do PC (.mkv/.mp4/.mov) que a TV já lê → vai tal como está (só se extraem as legendas);
    ///  • senão um MP4: vídeo copiado (sem perda) ou convertido para H.264 (placa gráfica); todas as faixas de áudio
    ///    (AAC/MP3/AC3/E-AC3 tal como estão, as outras em AAC); legendas de texto à parte, em .srt UTF-8.
    /// As legendas vêm dos .srt ao lado do filme (mesmos critérios do TV Player) e das faixas de texto do ficheiro.
    /// </summary>
    public static async Task<PrepareResult> PrepareAsync(VideoLink link, string outFile, Action<double> progress, CancellationToken ct)
    {
        bool local = File.Exists(link.Url);
        var fmt = await ProbeAsync(link.Url, ct);
        if (fmt?.VideoCodec == null)
            return new(false, local ? "O ficheiro já não existe no PC (ou não é um vídeo)." : "O vídeo deixou de estar acessível (o link pode ter expirado).");
        var info = fmt.Info;
        var dir = System.IO.Path.GetDirectoryName(outFile)!;

        // áudio: todas as faixas (sem repetidas — as listas HLS repetem a mesma faixa em cada variante)
        var audio = info.Audio.GroupBy(x => (x.Language, x.Title, x.Codec, x.Channels)).Select(g => g.First()).ToList();
        bool audioOk = audio.All(x => MediaFormat.Mp4Audio.Contains(x.Codec));
        var ext = System.IO.Path.GetExtension(link.Url).ToLowerInvariant();
        bool direct = local && !fmt.NeedsConversion && audioOk && audio.Count == info.Audio.Count && ext is ".mkv" or ".mp4" or ".m4v" or ".mov";

        // A TV (Tizen 4) não consegue gravar ficheiros com mais de 2 GB: os vídeos maiores vão em partes .mkv
        // (cortadas em imagens-chave, sem perda); o leitor da TV junta-as num só filme.
        long estOut = fmt.NeedsConversion && fmt.DurationSec > 0 ? (long)((ConvertVideoBitrate + 192_000 * Math.Max(1, audio.Count)) * fmt.DurationSec / 8)
                    : local ? new FileInfo(link.Url).Length : link.SizeBytes;
        double totalDur = fmt.DurationSec > 0 ? fmt.DurationSec : link.DurationSec;
        bool split = estOut > MaxPartBytes && totalDur > 0;
        if (split) direct = false;
        double segTime = split ? Math.Max(60, Math.Floor(totalDur * (MaxPartBytes * 0.8) / estOut)) : 0;
        string PartFile(int n) => System.IO.Path.Combine(dir, $"{link.Id}.p{n:00}.mkv");
        var partList = System.IO.Path.Combine(dir, $"{link.Id}.parts.csv");

        var textSubs = info.Subtitles.Where(x => x.IsText).ToList();
        var imageSubs = info.Subtitles.Count - textSubs.Count;
        string SubTmp(EmbeddedSubtitle x) => System.IO.Path.Combine(dir, $"{link.Id}.e{x.Order}.srt");
        string? enc = !direct && fmt.NeedsConversion ? await EncoderProbe.Value : null;

        List<string> BuildArgs()
        {
            var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error" };
            if (!local) args.AddRange(["-rw_timeout", "30000000"]);
            if (!direct && fmt.NeedsConversion) args.AddRange(["-hwaccel", "cuda"]);
            args.AddRange(["-progress", "pipe:1", "-nostats", "-i", link.Url]);
            if (!direct)
            {
                args.AddRange(["-map", $"0:{VideoIndex(info)}"]);
                foreach (var x in audio) args.AddRange(["-map", $"0:{x.Index}"]);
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
                    if (fmt.VideoCodec == "hevc" && !split) args.AddRange(["-tag:v", "hvc1"]);
                    if (fmt.VideoCodec == "mpeg4") args.AddRange(["-bsf:v", "mpeg4_unpack_bframes"]); // DivX/Xvid de .avi
                }
                for (int k = 0; k < audio.Count; k++)
                {
                    var x = audio[k];
                    if (MediaFormat.Mp4Audio.Contains(x.Codec)) args.AddRange([$"-c:a:{k}", "copy"]);
                    else
                    {
                        bool multi = x.Channels is "5.1" or "7.1";
                        args.AddRange([$"-c:a:{k}", "aac", $"-b:a:{k}", multi ? "384k" : "192k", $"-ac:a:{k}", multi ? "6" : "2"]);
                    }
                    args.AddRange([$"-disposition:a:{k}", k == 0 ? "default" : "0"]);
                }
                if (split)
                    args.AddRange(["-f", "segment", "-segment_time", segTime.ToString(CultureInfo.InvariantCulture), "-reset_timestamps", "1",
                                   "-segment_format", "matroska", "-segment_list", partList, "-segment_list_type", "csv", "-y",
                                   System.IO.Path.Combine(dir, $"{link.Id}.p%02d.mkv")]);
                else args.AddRange(["-movflags", "+faststart", "-f", "mp4", "-y", outFile]);
            }
            foreach (var x in textSubs) args.AddRange(["-map", $"0:{x.Index}", "-c:s", "srt", "-f", "srt", "-y", SubTmp(x)]);
            return args;
        }

        bool run = !direct || textSubs.Count > 0;
        if (!direct)
        {
            // a cópia/conversão fica no disco do PC até a TV a receber
            try
            {
                var drive = new DriveInfo(System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(outFile))!);
                if (estOut > 0 && drive.AvailableFreeSpace < estOut + (500L << 20))
                    return new(false, $"Sem espaço no disco do PC ({drive.Name.TrimEnd('\\')}) para preparar o vídeo: precisa de ≈ {LinkItem.FormatSize(estOut)}, há {LinkItem.FormatSize(drive.AvailableFreeSpace)} livres.");
            }
            catch { }
        }
        Log.Write($"preparar {link.Id}: {(direct ? "ficheiro tal como está" : fmt.NeedsConversion ? $"converter ({enc})" : split ? "copiar em partes" : "copiar para MP4")} {fmt.Describe} · " +
                  $"{audio.Count} áudio · {textSubs.Count} legendas de texto{(imageSubs > 0 ? $" · {imageSubs} de imagem ignoradas" : "")}" +
                  (split ? $" · partes de {segTime / 60:0} min (≈ {LinkItem.FormatSize(estOut)} no total)" : ""));

        List<PartInfo>? parts = null;
        for (int attempt = 0; run; attempt++)
        {
            var psi = new ProcessStartInfo(Path) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var x in BuildArgs()) psi.ArgumentList.Add(x);
            using var p = Process.Start(psi)!;
            ChildProcessKiller.Track(p);
            var errTask = p.StandardError.ReadToEndAsync();
            using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } });
            string? line;
            while ((line = await p.StandardOutput.ReadLineAsync()) != null)
            {
                if (line.StartsWith("out_time_us=") && totalDur > 0 && long.TryParse(line[12..], out var us) && us > 0)
                    progress(Math.Min(0.99, us / 1e6 / totalDur));
            }
            await p.WaitForExitAsync(CancellationToken.None);
            var err = await errTask;
            if (ct.IsCancellationRequested) { DeleteTemp(textSubs.Select(SubTmp)); return new(false, "cancelado"); }
            if (p.ExitCode != 0)
            {
                Log.Write($"preparar {link.Id} falhou: {err}");
                DeleteTemp(textSubs.Select(SubTmp));
                var last = err.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim();
                return new(false, "Não foi possível preparar o vídeo" + (last != null ? $": {last}" : "."));
            }
            if (!split) break;

            // partes: início/duração de cada uma (lista do ffmpeg) e tamanho; uma parte grande demais → partes mais curtas
            parts = [];
            foreach (var row in File.ReadAllLines(partList))
            {
                var c = row.Split(',');
                if (c.Length < 3) continue;
                int n = parts.Count;
                double st = double.Parse(c[1], CultureInfo.InvariantCulture), en = double.Parse(c[2], CultureInfo.InvariantCulture);
                parts.Add(new PartInfo(n, new FileInfo(PartFile(n)).Length, st, en - st));
            }
            DeleteTemp([partList]);
            if (parts.Count > 0 && parts.All(x => x.Bytes <= MaxPartBytes * 1.08)) break;
            Log.Write($"preparar {link.Id}: parte grande demais ({LinkItem.FormatSize(parts.Count > 0 ? parts.Max(x => x.Bytes) : 0)}) — a cortar em partes mais curtas");
            for (int n = 0; n < Math.Max(parts.Count, 100); n++) DeleteTemp([PartFile(n)]);
            if (attempt >= 3) return new(false, "Não foi possível dividir o vídeo em partes de menos de 2 GB.");
            segTime = Math.Max(30, Math.Floor(segTime * 0.65));
            parts = null;
        }
        if (parts != null) Log.Write($"preparar {link.Id}: {parts.Count} partes ({string.Join(", ", parts.Select(x => LinkItem.FormatSize(x.Bytes)))})");

        // ---- legendas: .srt do filme (no PC) + faixas de texto do ficheiro → /files/{id}.s{N}.srt ----
        var subs = new List<SubInfo>();
        void AddSub(IReadOnlyList<SubtitleCue> cues, string? lang, string name, string detail, string group, bool forced)
        {
            if (cues.Count == 0) return;
            int n = subs.Count;
            File.WriteAllText(System.IO.Path.Combine(dir, $"{link.Id}.s{n}.srt"), SrtParser.Write(cues), new System.Text.UTF8Encoding(false));
            subs.Add(new SubInfo(n, lang == null ? null : Languages.Normalize(lang), name, detail, group, forced));
        }
        if (local)
            foreach (var o in SubtitleFinder.Find(link.Url).Where(o => o.IsMatch && o.Cues != null))
                AddSub(o.Cues!, o.Language, o.Title, o.Detail.Replace("\n", " · "), "file", o.Detail.Contains("forçadas"));
        foreach (var x in textSubs)
        {
            var tmp = SubTmp(x);
            try
            {
                if (!File.Exists(tmp)) continue;
                var cues = SrtParser.Parse(File.ReadAllText(tmp));
                if (cues.Count == 0) continue;
                var lang = x.Language ?? Languages.Detect(string.Join("\n", cues.Take(600).Select(c => c.Text))).Code;
                var o = SubtitleFinder.FromEmbedded(x with { Language = lang });
                var detail = o.Detail.Replace("\n", " · ").Replace(" · texto", "") + $" · {cues.Count} falas";
                AddSub(cues, lang, o.Title, detail, "embedded", x.Forced);
            }
            catch (Exception ex) { Log.Write($"legendas {link.Id}/{x.Order}: {ex.Message}"); }
            finally { DeleteTemp([tmp]); }
        }

        var audioOut = new List<AudioInfo>();
        for (int k = 0; k < audio.Count; k++)
        {
            var x = audio[k];
            var codec = direct || MediaFormat.Mp4Audio.Contains(x.Codec) ? x.Codec.ToUpperInvariant() : "AAC";
            var name = Languages.Name(x.Language);
            audioOut.Add(new AudioInfo(x.Language == null ? null : Languages.Normalize(x.Language),
                string.IsNullOrEmpty(name) ? $"Faixa {k + 1}" : name,
                string.Join(" · ", new[] { x.Title, codec, x.Channels }.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct()),
                direct ? x.IsDefault : k == 0));
        }
        if (direct && !audioOut.Any(x => x.Default) && audioOut.Count > 0) audioOut[0] = audioOut[0] with { Default = true };

        var summary = fmt.NeedsConversion ? $"H.264 {Math.Min(info.Width, info.Width * 1080 / Math.Max(1, info.Height))}×{Math.Min(1080, info.Height)}" : info.VideoSummary;
        progress(1);
        return new(true, null, direct ? ext.TrimStart('.') : parts != null ? "mkv" : "mp4", direct ? link.Url : null, summary, audioOut, subs, info.Width, info.Height, parts);
    }

    /// <summary>Índice (no ficheiro) da faixa de vídeo principal (não a capa/imagem anexada).</summary>
    private static int VideoIndex(MediaInfo info) => info.VideoIndex >= 0 ? info.VideoIndex : 0;

    private static void DeleteTemp(IEnumerable<string> files) { foreach (var f in files) try { File.Delete(f); } catch { } }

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
    internal static async Task<(int Code, byte[] Out, string Err)> RunAsync(IEnumerable<string> args, TimeSpan timeout, CancellationToken ct, bool binaryOut = false)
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
