using System.IO;
using System.Text;

namespace MySamsungManager;

/// <summary>
/// Legendas (.srt) enviadas do PC para um filme da pasta Movies do disco da TV.
/// O PC lê o ficheiro, passa-o para UTF-8 e guarda-o em %LOCALAPPDATA%\MySamsungManager\subs\{token}.srt (sobrevive a
/// reabrir o PC); manda à TV a op "subs" (vid = filme, id = token, name = língua). A TV vai buscar
/// GET /subs/{token}.srt, grava-o ao lado do filme ("Filme.pt.srt") e diz como correu em /api/subsprogress.
/// Thread-safe (o servidor e a interface mexem aqui).
/// </summary>
public sealed class SubtitleUploads
{
    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MySamsungManager", "subs");

    public enum Stage { Waiting, Sending, Saving, Done, Failed }

    public sealed record Upload(string Token, string Vid, string Title, string? Lang, long Bytes, Stage Stage, double Progress, string? Message);

    private readonly object _gate = new();
    private readonly Dictionary<string, Upload> _all = [];

    /// <summary>Um envio mudou de estado (thread de quem mudou — passar para a UI).</summary>
    public event Action<Upload>? Changed;

    public Upload? Get(string token) { lock (_gate) return _all.GetValueOrDefault(token); }

    /// <summary>O .srt lido e pronto a enviar: texto em UTF-8, língua (do nome do ficheiro ou do texto).</summary>
    public sealed record Prepared(byte[] Utf8, string? Lang, string Encoding, int Cues);

    public static Prepared Prepare(string path)
    {
        var raw = File.ReadAllBytes(path);
        var (text, enc) = SubtitleFinder.Decode(raw);
        int cues = SrtParser.Parse(text, sort: false).Count;
        return new Prepared(new UTF8Encoding(false).GetBytes(text), LangOf(path, text), enc, cues);
    }

    /// <summary>Língua: do nome ("Filme.pt.srt", "Filme.English.srt") e, se não houver, do texto. Código de 2 letras.</summary>
    private static string? LangOf(string path, string text)
    {
        var parts = Path.GetFileNameWithoutExtension(path).Split('.', StringSplitOptions.RemoveEmptyEntries);
        for (int i = parts.Length - 1; i >= 1 && i >= parts.Length - 3; i--)
            if (Languages.FromFileTag(parts[i]) is { } tag) return Two(tag);
        var (code, conf) = Languages.Detect(text);
        return code != null && conf >= 0.3 ? Two(code) : null;
    }

    private static string Two(string code) { var n = Languages.Normalize(code); return n[..Math.Min(2, n.Length)]; }

    /// <summary>Guarda o texto e devolve o envio (a op para a TV fica por conta de quem chama).</summary>
    public Upload Create(string vid, string title, Prepared p, string? lang)
    {
        var token = "s" + Guid.NewGuid().ToString("N")[..16];
        Directory.CreateDirectory(Dir);
        File.WriteAllBytes(FileFor(token), p.Utf8);
        var u = new Upload(token, vid, title, lang, p.Utf8.Length, Stage.Waiting, 0, null);
        lock (_gate) _all[token] = u;
        Changed?.Invoke(u);
        return u;
    }

    public static string FileFor(string token) => Path.Combine(Dir, token + ".srt");

    private void Set(string token, Func<Upload, Upload> f)
    {
        Upload? u;
        lock (_gate)
        {
            if (!_all.TryGetValue(token, out var cur)) return;
            u = _all[token] = f(cur);
        }
        Changed?.Invoke(u);
    }

    /// <summary>O servidor está a mandar o ficheiro à TV (bytes já enviados).</summary>
    public void Sent(string token, long sent, long total) =>
        Set(token, u => sent >= total ? u with { Stage = Stage.Saving, Progress = 0.95 } : u with { Stage = Stage.Sending, Progress = 0.9 * sent / Math.Max(1, total) });

    /// <summary>A TV conta como correu: gravado (com o nome do ficheiro) ou erro.</summary>
    public void Report(string token, bool done, string? name, string? error)
    {
        if (done || error != null) { try { File.Delete(FileFor(token)); } catch { } }
        if (done) { Set(token, u => u with { Stage = Stage.Done, Progress = 1, Message = name }); Log.Write($"legendas {token} gravadas na TV: {name}"); }
        else if (error != null) { Set(token, u => u with { Stage = Stage.Failed, Message = error }); Log.Write($"legendas {token}: {error}"); }
    }
}
