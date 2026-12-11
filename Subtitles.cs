using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace MySamsungManager;

public sealed record SubtitleCue(TimeSpan Start, TimeSpan End, string Text);

public enum SubtitleSource { None, External, Embedded }

/// <summary>Uma opção de legendas (ficheiro .srt externo ou faixa dentro do .mkv).</summary>
public sealed class SubtitleOption
{
    public static readonly SubtitleOption Off = new() { Source = SubtitleSource.None, Title = "Desligadas" };

    public SubtitleSource Source { get; init; }
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public string? Language { get; init; }

    /// <summary>Ficheiro .srt original (externo).</summary>
    public string? FilePath { get; init; }
    /// <summary>Faixa dentro do contentor (embutida).</summary>
    public EmbeddedSubtitle? Embedded { get; init; }
    /// <summary>Faz parte das "encontradas para este vídeo" (e não apenas outro .srt da pasta).</summary>
    public bool IsMatch { get; init; } = true;

    /// <summary>Cópia normalizada em UTF-8 (para o VLC, o ffmpeg e a TV).</summary>
    public string? Utf8Path { get; set; }
    public IReadOnlyList<SubtitleCue>? Cues { get; set; }

    public bool CanCast => Source == SubtitleSource.External || (Embedded?.IsText ?? false);
    public override string ToString() => Title;
}

public static partial class SubtitleFinder
{
    // Etiquetas de release que não fazem parte do título.
    private static readonly HashSet<string> Noise = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an", "l", "le", "la", "les", "o", "os", "as", "el", "der", "die", "das", "de", "of", "and", "et", "e",
        "1080p", "2160p", "720p", "480p", "4k", "uhd", "hd", "web", "dl", "webdl", "webrip", "web-dl", "bluray", "blu", "ray",
        "remux", "bdrip", "brrip", "hdrip", "dvdrip", "x264", "x265", "h264", "h265", "hevc", "avc", "10bit", "8bit",
        "hdr", "hdr10", "hdr10plus", "dv", "dovi", "sdr", "imax", "multi", "vf", "vf2", "vff", "vfq", "vo", "vost",
        "ddp", "ddp5", "dd5", "dd", "eac3", "ac3", "aac", "dts", "ma", "truehd", "atmos", "flac", "1", "5", "7", "2",
        "atvp", "amzn", "nf", "dsnp", "hmax", "max", "hulu", "pcok", "uhdrdv", "4klight", "light", "proper", "repack",
        "extended", "cz", "en", "pt", "srt", "sub", "subs", "mkv",
    };

    /// <summary>
    /// Procura legendas para o vídeo: primeiro os .srt com o mesmo nome (ex.: Filme.srt, Filme.pt.srt),
    /// depois os da pasta com título parecido; os restantes .srt da pasta vêm no fim, como "outros".
    /// </summary>
    public static List<SubtitleOption> Find(string videoPath)
    {
        var dir = Path.GetDirectoryName(videoPath)!;
        var baseName = Path.GetFileNameWithoutExtension(videoPath);
        var result = new List<SubtitleOption>();
        string[] files;
        try
        {
            files = Directory.GetFiles(dir, "*.srt")
                .Concat(Directory.Exists(Path.Combine(dir, "Subs")) ? Directory.GetFiles(Path.Combine(dir, "Subs"), "*.srt") : [])
                .ToArray();
        }
        catch { return result; }

        var videoTokens = Tokens(baseName);
        foreach (var f in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileNameWithoutExtension(f);
            bool exact = name.Equals(baseName, StringComparison.OrdinalIgnoreCase)
                         || name.StartsWith(baseName + ".", StringComparison.OrdinalIgnoreCase)
                         || name.StartsWith(baseName + "_", StringComparison.OrdinalIgnoreCase);
            double sim = exact ? 1 : Similarity(videoTokens, Tokens(name));
            result.AddRange(Analyze(f, isMatch: exact || sim >= 0.5));
        }
        return result.OrderByDescending(o => o.IsMatch).ToList();
    }

    /// <summary>
    /// Lê e analisa um .srt: codificação, língua (pelo nome e pelo conteúdo), nº de falas, SDH/forçadas.
    /// Um ficheiro com várias línguas dá uma opção por língua.
    /// </summary>
    public static List<SubtitleOption> Analyze(string path, bool isMatch = true)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            var (text, encName) = Decode(bytes);
            var raw = SrtParser.Parse(text, sort: false);
            if (raw.Count == 0) return [];

            var tracks = SrtLanguageSplitter.Split(raw);
            if (tracks != null)
            {
                Log.Write($"{Path.GetFileName(path)}: {tracks.Count} línguas ({string.Join(", ", tracks.Select(t => $"{t.Language}={t.Cues.Count}"))})");
                return tracks.Select(t => Build(path, t.Cues, t.Language, null, 0, encName, isMatch,
                    $"{tracks.Count} línguas no ficheiro")).ToList();
            }

            var cues = raw.OrderBy(c => c.Start).ToList();

            // língua: etiqueta no nome do ficheiro tem prioridade; senão o conteúdo
            string? tagLang = null;
            var parts = Path.GetFileNameWithoutExtension(path).Split('.', ' ', '_', '[', ']', '(', ')');
            for (int i = parts.Length - 1; i >= Math.Max(0, parts.Length - 3) && tagLang == null; i--)
            {
                tagLang = Languages.FromFileTag(parts[i]);
                if (tagLang == null && i > 0) tagLang = Languages.FromFileTag(parts[i - 1] + "-" + parts[i]);
            }
            var sample = string.Join("\n", cues.Where((_, i) => i % Math.Max(1, cues.Count / 400) == 0).Select(c => c.Text));
            var (detected, conf) = Languages.Detect(sample);

            string? lang = tagLang;
            if (lang == null || (lang == "pt" && detected is "pt-pt" or "pt-br")) lang = detected ?? tagLang;
            return [Build(path, cues, lang, tagLang, conf, encName, isMatch, null)];
        }
        catch { return []; }
    }

    private static SubtitleOption Build(string path, List<SubtitleCue> cues, string? lang, string? tagLang, double conf,
        string encName, bool isMatch, string? extraTag)
    {
        bool sdh = cues.Count(c => c.Text.Contains('[') || c.Text.Contains('♪') || SdhRx().IsMatch(c.Text)) > cues.Count * 0.08;
        var span = cues[^1].End;
        bool forced = cues.Count < 150 && span.TotalMinutes > 30;

        var tags = new List<string> { $"{cues.Count} falas", encName };
        if (forced) tags.Insert(0, "forçadas");
        if (sdh) tags.Insert(0, "SDH");
        if (extraTag != null) tags.Insert(0, extraTag);
        else if (tagLang == null && lang != null) tags.Add(conf > 0.4 ? "língua detetada" : "língua provável");

        return new SubtitleOption
        {
            Source = SubtitleSource.External,
            Title = lang != null ? Languages.Name(lang) : "Língua desconhecida",
            Language = lang,
            Detail = $"{Path.GetFileName(path)}\n{string.Join(" · ", tags)}",
            FilePath = path,
            IsMatch = isMatch,
            Cues = cues,
        };
    }
    public static SubtitleOption FromEmbedded(EmbeddedSubtitle s)
    {
        var tags = new List<string>();
        if (s.Forced) tags.Add("forçadas");
        if (s.HearingImpaired) tags.Add("SDH");
        tags.Add(s.IsText ? "texto" : "imagem · só no PC");
        var name = Languages.Name(s.Language);
        return new SubtitleOption
        {
            Source = SubtitleSource.Embedded,
            Title = string.IsNullOrEmpty(name) ? $"Faixa {s.Order + 1}" : name,
            Language = s.Language,
            Detail = $"No ficheiro{(string.IsNullOrWhiteSpace(s.Title) ? "" : " · " + s.Title)}\n{string.Join(" · ", tags)}",
            Embedded = s,
        };
    }

    /// <summary>UTF-8 (com/sem BOM) ou UTF-16; senão Windows-1252 (o mais comum em .srt antigos).</summary>
    public static (string Text, string Encoding) Decode(byte[] b)
    {
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) return (Encoding.UTF8.GetString(b, 3, b.Length - 3), "UTF-8");
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return (Encoding.Unicode.GetString(b, 2, b.Length - 2), "UTF-16");
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) return (Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2), "UTF-16");
        try { return (new UTF8Encoding(false, true).GetString(b), "UTF-8"); }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return (Encoding.GetEncoding(1252).GetString(b), "Windows-1252");
        }
    }

    private static List<string> Tokens(string name) =>
        TokenRx().Split(name.ToLowerInvariant())
            .Where(t => t.Length > 0 && !Noise.Contains(t) && !(t.StartsWith('[') || t.StartsWith('-')))
            .Select(RemoveAccents)
            .ToList();

    /// <summary>Semelhança entre títulos: palavras iguais (ou quase), episódio SxxEyy tem de bater, o ano sozinho não chega.</summary>
    private static double Similarity(List<string> a, List<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        string? epA = a.FirstOrDefault(t => EpisodeRx().IsMatch(t)), epB = b.FirstOrDefault(t => EpisodeRx().IsMatch(t));
        if (epA != null && epB != null && epA != epB) return 0;

        static bool Year(string t) => t.Length == 4 && t.All(char.IsDigit) && t[0] is '1' or '2';
        int titleHits = 0, hits = 0;
        foreach (var t in a.Distinct())
        {
            if (!b.Any(u => u == t || (t.Length >= 5 && u.Length >= 5 && Levenshtein(t, u) <= 1))) continue;
            hits++;
            if (!Year(t)) titleHits++;
        }
        if (titleHits == 0) return 0;
        // proporção sobre as palavras do título mais curto (o resto costuma ser lixo de release)
        int aTitle = a.Count(t => !Year(t)), bTitle = b.Count(t => !Year(t));
        return Math.Min(1, (double)titleHits / Math.Max(1, Math.Min(Math.Min(aTitle, bTitle), 3)) + (epA != null && epA == epB ? 0.5 : 0));
    }

    private static int Levenshtein(string s, string t)
    {
        var d = new int[s.Length + 1, t.Length + 1];
        for (int i = 0; i <= s.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= t.Length; j++) d[0, j] = j;
        for (int i = 1; i <= s.Length; i++)
            for (int j = 1; j <= t.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (s[i - 1] == t[j - 1] ? 0 : 1));
        return d[s.Length, t.Length];
    }

    private static string RemoveAccents(string s)
    {
        var n = s.Normalize(NormalizationForm.FormD);
        return new string(n.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());
    }

    [GeneratedRegex(@"[\s._\-()\[\]{}+,]+")] private static partial Regex TokenRx();
    [GeneratedRegex(@"^s\d{1,2}e\d{1,3}$")] private static partial Regex EpisodeRx();
    [GeneratedRegex(@"^[A-Z][A-Z ]{2,}:")] private static partial Regex SdhRx();
}

public static partial class SrtParser
{
    public static List<SubtitleCue> Parse(string text, bool sort = true)
    {
        var cues = new List<SubtitleCue>();
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var m = TimeRx().Match(lines[i]);
            if (!m.Success) continue;
            var start = Time(m, 1); var end = Time(m, 5);
            var sb = new StringBuilder();
            for (i++; i < lines.Length && lines[i].Trim().Length > 0; i++)
            {
                if (TimeRx().IsMatch(lines[i])) { i--; break; }
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(lines[i].Trim());
            }
            if (sb.Length > 0 && end > start) cues.Add(new SubtitleCue(start, end, sb.ToString()));
        }
        if (sort) cues.Sort((a, b) => a.Start.CompareTo(b.Start));
        return cues;
    }

    private static TimeSpan Time(Match m, int g) => new(0,
        int.Parse(m.Groups[g].Value), int.Parse(m.Groups[g + 1].Value), int.Parse(m.Groups[g + 2].Value),
        int.Parse(m.Groups[g + 3].Value.PadRight(3, '0')[..3]));

    /// <summary>Escreve um .srt em UTF-8, deslocado de <paramref name="offset"/> (para quando a TV começa a meio do filme).</summary>
    public static string Write(IEnumerable<SubtitleCue> cues, TimeSpan offset = default)
    {
        var sb = new StringBuilder();
        int n = 1;
        foreach (var c in cues)
        {
            var s = c.Start - offset; var e = c.End - offset;
            if (e <= TimeSpan.Zero) continue;
            if (s < TimeSpan.Zero) s = TimeSpan.Zero;
            sb.Append(n++).Append('\n')
              .Append(Fmt(s)).Append(" --> ").Append(Fmt(e)).Append('\n')
              .Append(c.Text).Append("\n\n");
        }
        return sb.ToString();
    }

    private static string Fmt(TimeSpan t) => $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";

    [GeneratedRegex(@"(\d{1,2}):(\d{2}):(\d{2})[,.](\d{1,3})\s*-->\s*(\d{1,2}):(\d{2}):(\d{2})[,.](\d{1,3})")] private static partial Regex TimeRx();
}
