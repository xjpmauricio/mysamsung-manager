using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace MySamsungManager;

public sealed record AudioTrack(int Index, int Order, string Codec, string? Language, string? Title, string Channels, bool IsDefault)
{
    public string Display => string.Join(" · ", new[] { Languages.Name(Language), Title, Codec.ToUpperInvariant(), Channels }
        .Where(s => !string.IsNullOrWhiteSpace(s)).Distinct());
}

public sealed record EmbeddedSubtitle(int Index, int Order, string Codec, string? Language, string? Title, bool Forced, bool HearingImpaired)
{
    /// <summary>Legendas de texto podem ir para a TV; as de imagem (PGS/VobSub) só no PC.</summary>
    public bool IsText => Codec is "subrip" or "srt" or "ass" or "ssa" or "mov_text" or "webvtt" or "text";
}

/// <summary>Informação de um ficheiro de vídeo, lida a partir do ffmpeg (sem precisar de ffprobe).</summary>
public sealed record MediaInfo(
    string Path,
    TimeSpan Duration,
    string VideoCodec,
    int Width,
    int Height,
    double Fps,
    bool Is10Bit,
    bool IsHdr,
    int DolbyVisionProfile,
    IReadOnlyList<AudioTrack> Audio,
    IReadOnlyList<EmbeddedSubtitle> Subtitles,
    int VideoIndex = -1)
{
    public string VideoSummary =>
        $"{VideoCodec.ToUpperInvariant()} {Width}×{Height}{(IsHdr ? " HDR" : "")}{(DolbyVisionProfile > 0 ? $" DV{DolbyVisionProfile}" : "")}";
}

public static partial class MediaProbe
{
    public static async Task<MediaInfo> ProbeAsync(string path, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(FfmpegTools.Path)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
        };
        var args = new List<string> { "-hide_banner", "-analyzeduration", "20M", "-probesize", "20M" };
        if (!File.Exists(path)) args.AddRange(["-rw_timeout", "15000000"]);
        args.AddRange(["-i", path]);
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi)!;
        ChildProcessKiller.Track(p);
        var text = await p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return Parse(path, text);
    }

    public static MediaInfo Parse(string path, string text)
    {
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        var inv = CultureInfo.InvariantCulture;

        TimeSpan duration = TimeSpan.Zero;
        var dm = DurationRx().Match(text);
        if (dm.Success) TimeSpan.TryParse(dm.Groups[1].Value, inv, out duration);

        string vcodec = "?"; int w = 0, h = 0; double fps = 0; bool tenBit = false, hdr = false; int dv = 0;
        var audio = new List<AudioTrack>();
        var subs = new List<EmbeddedSubtitle>();
        bool haveVideo = false; int vindex = -1;

        for (int i = 0; i < lines.Count; i++)
        {
            var m = StreamRx().Match(lines[i]);
            if (!m.Success)
            {
                var dvm = DoviRx().Match(lines[i]);
                if (dvm.Success && dv == 0) dv = int.Parse(dvm.Groups[1].Value, inv);
                continue;
            }

            int index = int.Parse(m.Groups[1].Value, inv);
            string? lang = m.Groups[2].Success ? m.Groups[2].Value : null;
            if (lang is "und") lang = null;
            string kind = m.Groups[3].Value;
            string rest = m.Groups[4].Value;

            // metadados (title) nas linhas seguintes, até ao próximo Stream
            string? title = null;
            for (int j = i + 1; j < lines.Count && !lines[j].TrimStart().StartsWith("Stream #"); j++)
            {
                var tm = TitleRx().Match(lines[j]);
                if (tm.Success && title == null) title = tm.Groups[1].Value.Trim();
                var dvm = DoviRx().Match(lines[j]);
                if (dvm.Success && dv == 0) dv = int.Parse(dvm.Groups[1].Value, inv);
                if (lines[j].TrimStart().StartsWith("Chapter") || lines[j].StartsWith("Input #") || lines[j].StartsWith("At least")) break;
            }

            string codec = rest.Split(new[] { ' ', ',', '(' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "?";
            bool isDefault = rest.Contains("(default)");

            switch (kind)
            {
                case "Video" when !haveVideo && !rest.Contains("attached pic") && !rest.Contains("mjpeg") && !rest.Contains("png"):
                    haveVideo = true;
                    vindex = index;
                    vcodec = codec;
                    var sm = SizeRx().Match(rest);
                    if (sm.Success) { w = int.Parse(sm.Groups[1].Value, inv); h = int.Parse(sm.Groups[2].Value, inv); }
                    var fm = FpsRx().Match(rest);
                    if (fm.Success) double.TryParse(fm.Groups[1].Value, NumberStyles.Float, inv, out fps);
                    tenBit = rest.Contains("10le") || rest.Contains("p010") || rest.Contains("Main 10");
                    hdr = rest.Contains("smpte2084") || rest.Contains("arib-std-b67");
                    break;
                case "Audio":
                    var ch = rest.Contains("7.1") ? "7.1" : rest.Contains("5.1") ? "5.1" : rest.Contains("stereo") ? "2.0" : rest.Contains("mono") ? "1.0" : "";
                    audio.Add(new AudioTrack(index, audio.Count, codec, lang, title, ch, isDefault));
                    break;
                case "Subtitle":
                    subs.Add(new EmbeddedSubtitle(index, subs.Count, codec, lang, title,
                        rest.Contains("(forced)") || (title?.Contains("forced", StringComparison.OrdinalIgnoreCase) ?? false),
                        rest.Contains("(hearing impaired)") || (title?.Contains("SDH", StringComparison.OrdinalIgnoreCase) ?? false)));
                    break;
            }
        }

        return new MediaInfo(path, duration, vcodec, w, h, fps, tenBit, hdr, dv, audio, subs, vindex);
    }

    [GeneratedRegex(@"Duration:\s*(\d+:\d+:\d+(?:\.\d+)?)")] private static partial Regex DurationRx();
    [GeneratedRegex(@"^\s*Stream #0:(\d+)(?:\[[^\]]*\])?(?:\(([a-z]{2,3})\))?: (Video|Audio|Subtitle|Attachment|Data): (.*)$")] private static partial Regex StreamRx();
    [GeneratedRegex(@"^\s*title\s*:\s*(.*)$")] private static partial Regex TitleRx();
    [GeneratedRegex(@"(\d{2,5})x(\d{2,5})")] private static partial Regex SizeRx();
    [GeneratedRegex(@"([\d.]+) fps")] private static partial Regex FpsRx();
    [GeneratedRegex(@"DOVI configuration record:.*profile: (\d+)")] private static partial Regex DoviRx();
}
