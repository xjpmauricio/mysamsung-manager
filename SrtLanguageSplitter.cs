using System.Text.RegularExpressions;

namespace MySamsungManager;

/// <summary>
/// Separa um .srt com várias línguas numa faixa por língua. Formatos suportados:
///  • secções: o ficheiro tem o filme inteiro numa língua e depois noutra (os tempos recomeçam);
///  • falas duplicadas: a mesma fala aparece duas vezes (mesmo tempo), uma por língua;
///  • bilingue na mesma fala: uma linha (ou cor &lt;font&gt;) por língua.
/// A língua de cada linha é detetada por palavras frequentes e depois "aprendida" do próprio ficheiro,
/// para conseguir classificar também as falas curtas.
/// </summary>
public static partial class SrtLanguageSplitter
{
    public sealed record Track(string? Language, List<SubtitleCue> Cues);

    /// <summary>Devolve null se o ficheiro só tiver uma língua.</summary>
    public static List<Track>? Split(IReadOnlyList<SubtitleCue> cuesInFileOrder)
    {
        if (cuesInFileOrder.Count < 40) return null;
        return SplitSections(cuesInFileOrder) ?? SplitLines(cuesInFileOrder);
    }

    // ---------- secções (tempos recomeçam) ----------

    private static List<Track>? SplitSections(IReadOnlyList<SubtitleCue> cues)
    {
        var sections = new List<List<SubtitleCue>> { new() };
        for (int i = 0; i < cues.Count; i++)
        {
            if (i > 0 && cues[i].Start < cues[i - 1].Start - TimeSpan.FromMinutes(2)) sections.Add([]);
            sections[^1].Add(cues[i]);
        }
        if (sections.Count < 2) return null;

        var byLang = new Dictionary<string, List<SubtitleCue>>();
        foreach (var s in sections.Where(s => s.Count >= 20))
        {
            var (lang, _) = Languages.Detect(string.Join("\n", s.Select(c => c.Text)));
            if (lang == null) continue;
            if (!byLang.TryGetValue(lang, out var list)) byLang[lang] = list = [];
            list.AddRange(s);
        }
        if (byLang.Count < 2) return null;
        return byLang.OrderByDescending(kv => kv.Value.Count)
            .Select(kv => new Track(kv.Key, kv.Value.OrderBy(c => c.Start).ToList())).ToList();
    }

    // ---------- linha a linha ----------

    private sealed class Line
    {
        public required int Cue;
        public required string Raw;
        public required string Clean;
        public required string[] Words;
        public string? Color;
        public string? Lang;
    }

    private static List<Track>? SplitLines(IReadOnlyList<SubtitleCue> cues)
    {
        var lines = new List<Line>();
        for (int c = 0; c < cues.Count; c++)
            foreach (var raw in cues[c].Text.Split('\n'))
            {
                var clean = TagRx().Replace(raw, "").Trim();
                if (clean.Length == 0) continue;
                var color = ColorRx().Match(raw) is { Success: true } m ? m.Groups[1].Value.ToLowerInvariant() : null;
                lines.Add(new Line { Cue = c, Raw = raw, Clean = clean, Words = Words(clean), Color = color });
            }
        if (lines.Count < 60) return null;

        // 1.ª passagem: palavras frequentes + letras típicas
        foreach (var l in lines) l.Lang = Classify(l.Words, l.Clean, null);

        // aprende vocabulário do próprio ficheiro e volta a classificar (3 voltas: cada volta classifica mais linhas)
        for (int iter = 0; iter < 3; iter++)
        {
            var vocab = new Dictionary<string, Dictionary<string, int>>();
            foreach (var l in lines.Where(l => l.Lang != null))
                foreach (var w in l.Words.Where(w => w.Length >= 2).Distinct())
                {
                    if (!vocab.TryGetValue(w, out var d)) vocab[w] = d = [];
                    d[l.Lang!] = d.GetValueOrDefault(l.Lang!) + 1;
                }
            var learned = vocab
                .Select(kv => (Word: kv.Key, Best: kv.Value.MaxBy(x => x.Value), Total: kv.Value.Values.Sum()))
                .Where(x => x.Best.Value >= 2 && x.Best.Value >= x.Total * 0.85)
                .ToDictionary(x => x.Word, x => x.Best.Key);
            foreach (var l in lines.Where(l => l.Lang == null)) l.Lang = Classify(l.Words, l.Clean, learned);
        }
        // cores <font color>: uma cor = uma língua
        foreach (var g in lines.Where(l => l.Color != null).GroupBy(l => l.Color))
        {
            var top = g.Where(l => l.Lang != null).GroupBy(l => l.Lang).OrderByDescending(x => x.Count()).FirstOrDefault();
            if (top != null && top.Count() >= g.Count(l => l.Lang != null) * 0.8)
                foreach (var l in g) l.Lang = top.Key;
        }

        // línguas realmente presentes
        int labeled = lines.Count(l => l.Lang != null);
        var langs = lines.Where(l => l.Lang != null).GroupBy(l => l.Lang!)
            .Select(g => (Lang: g.Key, Count: g.Count()))
            .Where(x => x.Count >= Math.Max(30, labeled * 0.15))
            .OrderByDescending(x => x.Count).Select(x => x.Lang).ToList();
        if (langs.Count < 2) return null;
        foreach (var l in lines) if (l.Lang != null && !langs.Contains(l.Lang)) l.Lang = null;

        // ordem habitual dentro de uma fala (qual língua vem primeiro)
        var firstCount = langs.ToDictionary(x => x, _ => 0);
        foreach (var g in lines.GroupBy(l => l.Cue))
            if (g.FirstOrDefault(l => l.Lang != null)?.Lang is string f) firstCount[f]++;
        var order = langs.OrderByDescending(x => firstCount[x]).ToList();

        var perCue = lines.GroupBy(l => l.Cue).ToDictionary(g => g.Key, g => g.ToList());
        var cueLang = perCue.ToDictionary(kv => kv.Key, kv =>
            kv.Value.Where(l => l.Lang != null).GroupBy(l => l.Lang).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key);

        // muitas falas com as duas línguas lá dentro → formato empilhado
        int multi = perCue.Count(kv => kv.Value.Count >= 2);
        int mixed = perCue.Count(kv => kv.Value.Select(l => l.Lang).Where(x => x != null).Distinct().Count() >= 2);
        bool stacked = multi > 0 && mixed >= multi * 0.3;

        var result = langs.ToDictionary(x => x, _ => new List<SubtitleCue>());
        foreach (var (c, cl) in perCue)
        {
            var cue = cues[c];
            if (cl.All(l => l.Lang == null))
            {
                // fala sem pistas: se outra fala ao mesmo tempo é da língua A, esta é da outra
                var partner = Overlapping(cues, c).Select(o => cueLang.GetValueOrDefault(o)).FirstOrDefault(x => x != null);
                if (partner != null && langs.Count == 2)
                    result[langs.First(x => x != partner)].Add(cue);
                else if (cl.Count == langs.Count)
                    for (int i = 0; i < cl.Count; i++) result[order[i]].Add(cue with { Text = cl[i].Raw });
                else
                    foreach (var l in langs) result[l].Add(cue); // nomes, "Ok!", etc.: serve para todas
                continue;
            }

            // Formato "empilhado" (uma língua em cima, outra em baixo): escolhe o ponto de corte que mais concorda
            if (stacked && langs.Count == 2 && cl.Count >= 2)
            {
                int bestK = -1, bestScore = int.MinValue;
                for (int k = 1; k < cl.Count; k++)
                {
                    int score = 0;
                    for (int i = 0; i < cl.Count; i++)
                        if (cl[i].Lang != null) score += cl[i].Lang == (i < k ? order[0] : order[1]) ? 1 : -1;
                    score = score * 10 - Math.Abs(k * 2 - cl.Count); // empate → corte a meio
                    if (score > bestScore) { bestScore = score; bestK = k; }
                }
                if (bestScore >= 0)
                {
                    result[order[0]].Add(cue with { Text = string.Join("\n", cl.Take(bestK).Select(l => l.Raw)) });
                    result[order[1]].Add(cue with { Text = string.Join("\n", cl.Skip(bestK).Select(l => l.Raw)) });
                    continue;
                }
            }

            // linhas sem pista ficam com a língua da linha classificada mais próxima (de cima, senão de baixo)
            for (int i = 0; i < cl.Count; i++)
                cl[i].Lang ??= cl.Take(i).LastOrDefault(l => l.Lang != null)?.Lang ?? cl.Skip(i + 1).First(l => l.Lang != null).Lang;
            foreach (var g in cl.GroupBy(l => l.Lang!))
                result[g.Key].Add(cue with { Text = string.Join("\n", g.Select(l => l.Raw)) });
        }
        return langs.Select(l =>
        {
            var list = result[l].OrderBy(c => c.Start).ToList();
            // refina (ex.: pt → pt-pt / pt-br) com o texto já separado
            var (refined, _) = Languages.Detect(string.Join("\n", list.Select(c => c.Text)));
            return new Track(refined != null && refined.StartsWith(l[..2]) ? refined : l, list);
        }).ToList();
    }

    private static IEnumerable<int> Overlapping(IReadOnlyList<SubtitleCue> cues, int c)
    {
        var x = cues[c];
        for (int i = Math.Max(0, c - 3); i <= Math.Min(cues.Count - 1, c + 3); i++)
            if (i != c && cues[i].Start < x.End && x.Start < cues[i].End
                && Math.Abs((cues[i].Start - x.Start).TotalSeconds) < 0.5)
                yield return i;
    }

    private static string? Classify(string[] words, string text, Dictionary<string, string>? learned)
    {
        var scores = new Dictionary<string, double>();
        foreach (var w in words)
        {
            foreach (var lang in Languages.StopWordLanguages(w)) scores[lang] = scores.GetValueOrDefault(lang) + 1;
            if (learned != null && learned.TryGetValue(w, out var ll)) scores[ll] = scores.GetValueOrDefault(ll) + 0.8;
        }
        foreach (var (lang, chars) in Letters)
            if (text.IndexOfAny(chars) >= 0) scores[lang] = scores.GetValueOrDefault(lang) + 1.5;
        if (scores.Count == 0) return null;
        var top = scores.OrderByDescending(kv => kv.Value).Take(2).ToList();
        if (top[0].Value < 1 || (top.Count > 1 && top[1].Value >= top[0].Value)) return null;
        return top[0].Key;
    }

    private static readonly (string Lang, char[] Chars)[] Letters =
    [
        ("pt", ['ã', 'õ', 'ç', 'ê', 'Ã', 'Õ', 'Ç']),
        ("es", ['ñ', '¿', '¡', 'Ñ']),
        ("de", ['ß', 'ä', 'ö', 'ü', 'Ä', 'Ö', 'Ü']),
        ("fr", ['è', 'ù', 'œ', 'ë', 'î', 'û', 'È']),
        ("cs", ['ř', 'ě', 'ů', 'č', 'Ř', 'Č', 'Ě']),
        ("pl", ['ł', 'ś', 'ż', 'ź', 'ą', 'ę', 'Ł']),
        ("ro", ['ș', 'ț', 'ă', 'Ș', 'Ț']),
        ("tr", ['ğ', 'ı', 'ş', 'İ', 'Ş']),
        ("sv", ['å', 'Å']),
    ];

    private static string[] Words(string s) =>
        s.ToLowerInvariant().Split([' ', '\t', '.', ',', '!', '?', '"', '-', ':', ';', '(', ')', '…', '¿', '¡', '«', '»', '♪', '—'],
            StringSplitOptions.RemoveEmptyEntries);

    [GeneratedRegex(@"<[^>]+>|\{\\[^}]*\}")] private static partial Regex TagRx();
    [GeneratedRegex(@"<font[^>]*color\s*=\s*""?([#\w]+)", RegexOptions.IgnoreCase)] private static partial Regex ColorRx();
}
