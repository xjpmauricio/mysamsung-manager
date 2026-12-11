namespace MySamsungManager;

/// <summary>Nomes de línguas (em português) e deteção da língua de um texto.</summary>
public static class Languages
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pt"] = "Português", ["por"] = "Português", ["pt-pt"] = "Português (Portugal)", ["pt-br"] = "Português (Brasil)",
        ["pob"] = "Português (Brasil)", ["en"] = "Inglês", ["eng"] = "Inglês", ["es"] = "Espanhol", ["spa"] = "Espanhol",
        ["fr"] = "Francês", ["fre"] = "Francês", ["fra"] = "Francês", ["de"] = "Alemão", ["ger"] = "Alemão", ["deu"] = "Alemão",
        ["it"] = "Italiano", ["ita"] = "Italiano", ["nl"] = "Neerlandês", ["dut"] = "Neerlandês", ["nld"] = "Neerlandês",
        ["cs"] = "Checo", ["cze"] = "Checo", ["ces"] = "Checo", ["cz"] = "Checo", ["pl"] = "Polaco", ["pol"] = "Polaco",
        ["ro"] = "Romeno", ["rum"] = "Romeno", ["ron"] = "Romeno", ["tr"] = "Turco", ["tur"] = "Turco",
        ["sv"] = "Sueco", ["swe"] = "Sueco", ["da"] = "Dinamarquês", ["dan"] = "Dinamarquês", ["no"] = "Norueguês",
        ["nor"] = "Norueguês", ["nob"] = "Norueguês", ["fi"] = "Finlandês", ["fin"] = "Finlandês", ["el"] = "Grego",
        ["gre"] = "Grego", ["ell"] = "Grego", ["hu"] = "Húngaro", ["hun"] = "Húngaro", ["ru"] = "Russo", ["rus"] = "Russo",
        ["uk"] = "Ucraniano", ["ukr"] = "Ucraniano", ["bg"] = "Búlgaro", ["bul"] = "Búlgaro", ["ar"] = "Árabe", ["ara"] = "Árabe",
        ["he"] = "Hebraico", ["heb"] = "Hebraico", ["zh"] = "Chinês", ["chi"] = "Chinês", ["zho"] = "Chinês",
        ["ja"] = "Japonês", ["jpn"] = "Japonês", ["ko"] = "Coreano", ["kor"] = "Coreano", ["hr"] = "Croata", ["hrv"] = "Croata",
        ["sk"] = "Eslovaco", ["slo"] = "Eslovaco", ["slk"] = "Eslovaco", ["sl"] = "Esloveno", ["slv"] = "Esloveno",
        ["sr"] = "Sérvio", ["srp"] = "Sérvio", ["th"] = "Tailandês", ["tha"] = "Tailandês", ["vi"] = "Vietnamita",
        ["vie"] = "Vietnamita", ["id"] = "Indonésio", ["ind"] = "Indonésio", ["ms"] = "Malaio", ["may"] = "Malaio",
        ["hi"] = "Hindi", ["hin"] = "Hindi", ["et"] = "Estónio", ["est"] = "Estónio", ["lv"] = "Letão", ["lav"] = "Letão",
        ["lt"] = "Lituano", ["lit"] = "Lituano", ["is"] = "Islandês", ["ice"] = "Islandês", ["ca"] = "Catalão", ["cat"] = "Catalão",
        ["eu"] = "Basco", ["baq"] = "Basco", ["gl"] = "Galego", ["glg"] = "Galego", ["fil"] = "Filipino", ["tam"] = "Tâmil",
        ["tel"] = "Telugu", ["kan"] = "Canarês", ["mal"] = "Malaiala", ["fa"] = "Persa", ["per"] = "Persa",
    };

    /// <summary>Etiquetas comuns em nomes de ficheiros (ex.: "Filme.pt-PT.srt", "Filme.English.srt").</summary>
    private static readonly Dictionary<string, string> FileTags = new(StringComparer.OrdinalIgnoreCase)
    {
        ["portuguese"] = "pt", ["português"] = "pt", ["portugues"] = "pt", ["ptpt"] = "pt-pt", ["ptbr"] = "pt-br",
        ["brazilian"] = "pt-br", ["english"] = "en", ["spanish"] = "es", ["español"] = "es", ["french"] = "fr",
        ["français"] = "fr", ["german"] = "de", ["deutsch"] = "de", ["italian"] = "it", ["dutch"] = "nl",
        ["czech"] = "cs", ["polish"] = "pl", ["romanian"] = "ro", ["turkish"] = "tr", ["swedish"] = "sv",
        ["danish"] = "da", ["norwegian"] = "no", ["finnish"] = "fi", ["greek"] = "el", ["hungarian"] = "hu",
        ["russian"] = "ru", ["arabic"] = "ar", ["chinese"] = "zh", ["japanese"] = "ja", ["korean"] = "ko",
    };

    public static string Name(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "";
        return Names.TryGetValue(code, out var n) ? n : code.ToUpperInvariant();
    }

    /// <summary>Código de língua presente num pedaço do nome do ficheiro, ou null.</summary>
    public static string? FromFileTag(string tag)
    {
        var t = tag.Trim().Replace("_", "-");
        if (FileTags.TryGetValue(t.Replace("-", ""), out var c)) return c;
        if (t.Equals("pt-pt", StringComparison.OrdinalIgnoreCase)) return "pt-pt";
        if (t.Equals("pt-br", StringComparison.OrdinalIgnoreCase)) return "pt-br";
        if (t.Length is 2 or 3 && Names.ContainsKey(t)) return Normalize(t);
        return null;
    }

    /// <summary>Converte códigos de 3 letras para 2 quando possível (para comparar).</summary>
    public static string Normalize(string code) => code.ToLowerInvariant() switch
    {
        "por" => "pt", "eng" => "en", "spa" => "es", "fre" or "fra" => "fr", "ger" or "deu" => "de", "ita" => "it",
        "dut" or "nld" => "nl", "cze" or "ces" or "cz" => "cs", "pol" => "pl", "rum" or "ron" => "ro", "tur" => "tr",
        "swe" => "sv", "dan" => "da", "nor" or "nob" => "no", "fin" => "fi", "gre" or "ell" => "el", "hun" => "hu",
        "rus" => "ru", "ukr" => "uk", "bul" => "bg", "ara" => "ar", "heb" => "he", "chi" or "zho" => "zh", "jpn" => "ja",
        "kor" => "ko", "hrv" => "hr", "slo" or "slk" => "sk", "slv" => "sl", "srp" => "sr", "pob" => "pt-br",
        var c => c,
    };

    // Palavras muito frequentes e (quase) exclusivas de cada língua.
    private static readonly Dictionary<string, string[]> StopWords = new()
    {
        ["pt"] = ["não", "que", "é", "você", "isso", "está", "uma", "para", "com", "mas", "eu", "ele", "já", "muito", "aqui", "então", "também", "estou", "foi", "são", "bem", "obrigado", "nós", "vocês", "coisa", "porque", "agora", "sim"],
        ["en"] = ["the", "you", "and", "is", "what", "that", "it", "to", "i'm", "don't", "this", "have", "was", "of", "your", "we", "know", "can", "just", "right", "with", "not", "are", "it's", "be", "all", "here", "yeah"],
        ["es"] = ["que", "no", "es", "el", "los", "está", "qué", "por", "una", "pero", "yo", "eso", "aquí", "muy", "esto", "bien", "usted", "señor", "también", "ahora", "sí", "nada", "tengo", "puedo", "gracias", "hay", "estoy", "vamos"],
        ["fr"] = ["je", "vous", "est", "le", "les", "pas", "c'est", "et", "un", "une", "qui", "il", "ne", "ça", "de", "des", "nous", "mais", "pour", "avec", "tu", "suis", "très", "oui", "bien", "qu'il", "j'ai", "moi"],
        ["de"] = ["ich", "nicht", "und", "ist", "das", "sie", "die", "der", "du", "es", "was", "wir", "ein", "mit", "zu", "auf", "habe", "aber", "ja", "mir", "hier", "noch", "sind", "nein", "jetzt", "eine", "dich", "kann"],
        ["it"] = ["che", "non", "è", "di", "il", "un", "per", "sono", "mi", "ho", "una", "ma", "lo", "cosa", "questo", "ti", "bene", "della", "come", "sei", "qui", "anche", "molto", "grazie", "perché", "io", "lei", "allora"],
        ["nl"] = ["het", "ik", "je", "niet", "een", "is", "dat", "de", "en", "wat", "van", "we", "zijn", "maar", "hij", "heb", "jij", "ze", "met", "voor", "naar", "hier", "goed", "ja", "nee", "dit", "wel", "nu"],
        ["cs"] = ["je", "to", "se", "na", "že", "jsem", "ne", "co", "jsi", "tak", "ale", "mě", "tady", "jak", "už", "být", "musíme", "proč", "děkuji", "vím", "není", "jsme", "taky", "který", "bylo", "něco", "ano", "dobře"],
        ["pl"] = ["nie", "się", "jest", "to", "że", "co", "jak", "mnie", "tak", "ale", "jestem", "już", "czy", "wiem", "tylko", "dobrze", "proszę", "dlaczego", "może", "być", "tu", "było", "jesteś", "tego", "mam", "teraz", "ty", "cię"],
        ["ro"] = ["și", "nu", "este", "că", "am", "în", "ce", "sunt", "pe", "mai", "să", "la", "cu", "ești", "foarte", "bine", "aici", "acum", "doar", "dacă", "asta", "ai", "un", "o", "eu", "tu", "mulțumesc", "vreau"],
        ["sv"] = ["jag", "det", "är", "inte", "du", "och", "att", "en", "vi", "har", "på", "med", "för", "som", "han", "vad", "kan", "här", "så", "ska", "nu", "mig", "dig", "bra", "ja", "nej", "hon", "var"],
        ["tr"] = ["bir", "ve", "bu", "ne", "ben", "sen", "için", "mi", "değil", "çok", "da", "de", "var", "o", "evet", "hayır", "şey", "ama", "gibi", "seni", "beni", "nasıl", "neden", "şimdi", "burada", "olarak", "tamam", "sana"],
    };

    private static readonly Lazy<ILookup<string, string>> WordToLangs = new(() =>
        StopWords.SelectMany(kv => kv.Value.Select(w => (w, kv.Key))).ToLookup(x => x.w, x => x.Key));

    /// <summary>Línguas para as quais a palavra é muito frequente (pode ser mais do que uma, ex.: "que").</summary>
    public static IEnumerable<string> StopWordLanguages(string word) => WordToLangs.Value[word];

    /// <summary>Deteta a língua de um texto (legendas). Devolve (código, confiança 0–1).</summary>
    public static (string? Code, double Confidence) Detect(string text)
    {
        var words = text.ToLowerInvariant()
            .Split([' ', '\n', '\r', '\t', '.', ',', '!', '?', '"', '-', ':', ';', '(', ')', '[', ']', '…', '¿', '¡', '«', '»', '♪'],
                StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 30) return (null, 0);

        var freq = new Dictionary<string, int>();
        foreach (var w in words) freq[w] = freq.GetValueOrDefault(w) + 1;

        var scores = StopWords.ToDictionary(kv => kv.Key, kv => kv.Value.Sum(w => freq.GetValueOrDefault(w)) / (double)words.Length);

        // Alfabetos não latinos
        int cyr = text.Count(c => c is >= 'Ѐ' and <= 'ӿ'), ara = text.Count(c => c is >= '؀' and <= 'ۿ'),
            gre = text.Count(c => c is >= 'Ͱ' and <= 'Ͽ'), cjk = text.Count(c => c is >= '一' and <= '鿿'),
            heb = text.Count(c => c is >= '֐' and <= '׿'), letters = Math.Max(1, text.Count(char.IsLetter));
        if (cyr > letters * 0.3) return (cyr > 0 && text.Contains('ї') || text.Contains('є') ? "uk" : text.Contains('ъ') && !text.Contains('ы') ? "bg" : "ru", 0.8);
        if (ara > letters * 0.3) return ("ar", 0.9);
        if (gre > letters * 0.3) return ("el", 0.9);
        if (heb > letters * 0.3) return ("he", 0.9);
        if (cjk > letters * 0.3) return (text.Any(c => c is >= 'ぁ' and <= 'ヿ') ? "ja" : "zh", 0.8);
        if (text.Count(c => c is >= '가' and <= '힣') > letters * 0.3) return ("ko", 0.9);

        var best = scores.OrderByDescending(kv => kv.Value).ToList();
        if (best[0].Value < 0.05) return (null, 0);
        double conf = Math.Clamp((best[0].Value - best[1].Value) / best[0].Value * 1.5, 0, 1);
        var code = best[0].Key;

        // Português: distinguir Portugal / Brasil
        if (code == "pt")
        {
            int br = Count(freq, "você", "vocês", "pra", "tá", "cara", "legal", "ônibus", "trem", "banheiro", "celular", "garota", "moça")
                     + CountSuffix(words, "ndo"); // gerúndio ("estou fazendo")
            int pt = Count(freq, "tu", "estás", "connosco", "facto", "autocarro", "comboio", "telemóvel", "rapariga", "casa-de-banho", "ecrã", "miúdo", "miúda", "fixe", "contigo")
                     + CountPattern(words, "a", w => w.EndsWith("ar") || w.EndsWith("er") || w.EndsWith("ir")); // "estou a fazer"
            if (pt > br * 1.3) code = "pt-pt";
            else if (br > pt * 1.3) code = "pt-br";
        }
        return (code, conf);
    }

    private static int Count(Dictionary<string, int> f, params string[] w) => w.Sum(x => f.GetValueOrDefault(x));
    private static int CountSuffix(string[] words, string suffix) => words.Count(w => w.Length > 5 && w.EndsWith(suffix)) / 3;
    private static int CountPattern(string[] words, string first, Func<string, bool> next)
    {
        int n = 0;
        for (int i = 1; i + 1 < words.Length; i++)
            if (words[i] == first && next(words[i + 1]) && words[i - 1] is "estou" or "está" or "estás" or "estava" or "estamos" or "estão" or "esteve" or "começar" or "continua")
                n++;
        return n * 2;
    }
}
