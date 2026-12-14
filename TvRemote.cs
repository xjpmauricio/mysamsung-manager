using System.Text.Json;

namespace MySamsungManager;

/// <summary>Faixa de áudio ou de legendas, como o menu do leitor da TV a mostra.</summary>
public sealed record TvTrack(string Name, string Detail, string? Group = null, string? Lang = null);

/// <summary>Opção do menu "Rácio da imagem" do leitor da TV.</summary>
public sealed record TvAspect(string Id, string Title, string Detail);

/// <summary>O leitor da TV neste instante (Player.remote() em player.js).</summary>
public sealed record TvPlayerState(
    string Id, string Title, bool Started, bool Paused, double Time, double Dur, int Vol, bool Remaining, string? Error, string? Info,
    List<TvTrack>? Audio, int AudioSel, List<TvTrack>? Subs, int SubSel, string? Aspect, List<TvAspect>? Aspects, string? Loop);

/// <summary>
/// O leitor da TV comandado pelo PC. Com o leitor aberto, a app da TV faz POST /api/player de ~0,5 em 0,5 s com o estado
/// dele e o número do último comando que já fez; a resposta leva os comandos por fazer (botões carregados no PC).
/// Thread-safe.
/// </summary>
public sealed class TvRemote
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private readonly object _gate = new();
    private readonly List<(long Seq, DateTime Utc, Dictionary<string, object> Cmd)> _cmds = [];
    private long _seq = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>O estado mudou (thread do servidor — passar para a UI).</summary>
    public event Action? Changed;

    /// <summary>O que a TV está a dar (null: leitor fechado).</summary>
    public TvPlayerState? State { get; private set; }

    /// <summary>Quando a TV mandou o estado pela última vez.</summary>
    public DateTime ReceivedUtc { get; private set; }

    /// <summary>Leitor aberto na TV, com notícias dela há pouco (a app pode ter fechado sem avisar).</summary>
    public TvPlayerState? Live => DateTime.UtcNow - ReceivedUtc < TimeSpan.FromSeconds(4) ? State : null;

    /// <summary>A TV mandou o estado; devolve os comandos que ela ainda não fez.</summary>
    public object[] Receive(string body)
    {
        TvPlayerState? st = null;
        long ack = 0;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("ack", out var a) && a.ValueKind == JsonValueKind.Number) ack = a.GetInt64();
            if (doc.RootElement.TryGetProperty("player", out var p) && p.ValueKind == JsonValueKind.Object)
                st = p.Deserialize<TvPlayerState>(Json);
        }
        catch (Exception ex) { Log.Write("leitor: estado inválido: " + ex.Message); }
        object[] pending;
        lock (_gate)
        {
            // feitos, ou velhos demais (um clique de há muito já não faz sentido)
            _cmds.RemoveAll(c => c.Seq <= ack || DateTime.UtcNow - c.Utc > TimeSpan.FromSeconds(8));
            pending = _cmds.Select(c => (object)c.Cmd).ToArray();
        }
        State = st;
        ReceivedUtc = DateTime.UtcNow;
        Changed?.Invoke();
        return pending;
    }

    /// <summary>
    /// Um botão do leitor (a: toggle · back · fwd · seek · stop · close · start · mute · vol · sub · audio · aspect · remaining).
    /// </summary>
    public void Send(string a, double? t = null, int? v = null, int? i = null, string? id = null)
    {
        var c = new Dictionary<string, object> { ["a"] = a };
        if (t != null) c["t"] = Math.Round(t.Value, 1);
        if (v != null) c["v"] = v.Value;
        if (i != null) c["i"] = i.Value;
        if (id != null) c["id"] = id;
        lock (_gate)
        {
            long seq = ++_seq;
            c["seq"] = seq;
            // o volume e o salto só contam o último
            if (a is "vol" or "seek") _cmds.RemoveAll(x => (string)x.Cmd["a"] == a);
            _cmds.Add((seq, DateTime.UtcNow, c));
        }
    }
}
