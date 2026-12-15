using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace MySamsungManager;

/// <summary>Um download como a TV o conta (POST /api/downloads).</summary>
public sealed record DlJob(string Id, string Title, string File, string Ext, string? Folder, string? FolderName, long Size, long Total, long Got,
    string State, string? Error = null, long Speed = 0, int Parts = 1, int PartsDone = 0, long Added = 0, long? DoneAt = null,
    string? Final = null, string? MovieId = null, int? RetryIn = null, string? Origin = null, string? Where = null)
{
    /// <summary>Download feito pelo PC (ainda no PC: Where = "pc"; já a passar para a TV: Origin = "pc").</summary>
    [JsonIgnore] public bool OnPc => Where == "pc";
    /// <summary>Ainda vai ocupar espaço no disco (não acabou nem falhou).</summary>
    [JsonIgnore] public bool Pending => State is not ("done" or "failed");
}

/// <summary>Estado dos downloads que a app da TV manda, com o espaço livre no disco.</summary>
public sealed record DlState(long Ack, string? Drive, long? Free, List<DlJob> Jobs, List<PcCmd>? PcCmds = null);

/// <summary>Comando carregado na TV para um download feito pelo PC (pause · resume · retry · delete · pauseall · resumeall).</summary>
public sealed record PcCmd(string A, string? Id = null);

/// <summary>Comando do PC para a TV: add · pause · resume · retry · delete · pauseall · resumeall · clear.</summary>
public sealed record DlCmd(long Seq, string A, string? Id = null, JsonNode? Job = null)
{
    public DateTime Utc { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Os downloads feitos pela TV, vistos e comandados no PC. A TV é a dona (faz os downloads e guarda o estado);
/// o PC guarda a última cópia que recebeu e os comandos ainda por entregar (com a app da TV fechada, ficam à espera
/// e são entregues quando abrir). O que o PC mostra é o estado da TV com esses comandos já aplicados. Thread-safe.
/// </summary>
public sealed class TvDownloads
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MySamsungManager", "downloads.json");
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _gate = new();
    private static readonly object SaveGate = new();
    private DlState? _state;
    private List<DlCmd> _cmds = [];
    private long _lastSeq;

    /// <summary>Estado ou comandos mudaram (thread de quem mudou).</summary>
    public event Action? Changed;

    /// <summary>Os downloads feitos pelo PC, para a TV os mostrar (vai na resposta a cada POST da TV).</summary>
    public Func<List<DlJob>>? PcJobs { get; set; }
    /// <summary>A TV carregou num botão de um download feito pelo PC.</summary>
    public Action<PcCmd>? PcCommand { get; set; }

    /// <summary>Quando a TV mandou o estado pela última vez (nesta sessão).</summary>
    public DateTime ReceivedUtc { get; private set; }

    /// <summary>Quando a TV mandou o estado pela última vez (guardado entre sessões).</summary>
    public DateTime LastKnownUtc { get; private set; }

    public void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var f = JsonSerializer.Deserialize<Saved>(File.ReadAllText(FilePath), Json);
            if (f == null) return;
            lock (_gate)
            {
                _state = f.State;
                _cmds = f.Cmds ?? [];
                _lastSeq = Math.Max(f.LastSeq, _cmds.Count > 0 ? _cmds.Max(c => c.Seq) : 0);
                LastKnownUtc = f.StateUtc;
            }
        }
        catch (Exception ex) { Log.Write("downloads: " + ex.Message); }
    }

    private sealed record Saved(DlState? State, List<DlCmd>? Cmds, long LastSeq, DateTime StateUtc);

    private void Save()
    {
        try
        {
            Saved s;
            lock (_gate) s = new Saved(_state, [.. _cmds], _lastSeq, LastKnownUtc);
            // uma gravação de cada vez (o servidor, o motor e a janela gravam de threads diferentes)
            lock (SaveGate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(s, Json));
            }
        }
        catch (Exception ex) { Log.Write("downloads: " + ex.Message); }
    }

    // ---------- servidor ----------

    /// <summary>A TV mandou o estado: os comandos que ela já aplicou saem da fila; devolve os que faltam.</summary>
    public string Receive(string body)
    {
        DlState? st = null;
        try { st = JsonSerializer.Deserialize<DlState>(body, Json); }
        catch (Exception ex) { Log.Write("downloads: estado inválido: " + ex.Message); }
        bool changed = false;
        object[] cmds;
        // botões carregados na TV para downloads do PC: aplicam-se já, e não fazem parte do estado guardado
        if (st?.PcCmds is { Count: > 0 } pcc)
            foreach (var c in pcc) try { PcCommand?.Invoke(c); } catch (Exception ex) { Log.Write("downloads: comando da TV: " + ex.Message); }
        if (st != null) st = st with { PcCmds = null };
        lock (_gate)
        {
            if (st != null)
            {
                st = st with { Jobs = st.Jobs ?? [] };
                changed = _state == null || JsonSerializer.Serialize(_state, Json) != JsonSerializer.Serialize(st, Json);
                int before = _cmds.Count;
                _cmds.RemoveAll(c => c.Seq <= st.Ack);
                changed |= before != _cmds.Count;
                _state = st;
            }
            cmds = _cmds.Select(c => (object)new { seq = c.Seq, a = c.A, id = c.Id, job = c.Job }).ToArray();
        }
        ReceivedUtc = LastKnownUtc = DateTime.UtcNow;
        if (changed)
        {
            // o progresso muda a cada segundo: só se grava em disco quando muda algo além dos números
            if (StateSig(st) != _savedSig) { _savedSig = StateSig(st); Save(); }
            Changed?.Invoke();
        }
        return JsonSerializer.Serialize(new { cmds, pc = PcJobs?.Invoke() ?? [] }, Json);
    }

    private string _savedSig = "";
    private static string StateSig(DlState? s) => s == null ? "" : string.Join("|", s.Jobs.Select(j => j.Id + j.State + j.PartsDone + j.Error));

    // ---------- comandos do PC ----------

    public void Enqueue(string a, string? id = null, JsonNode? job = null)
    {
        lock (_gate)
        {
            // apagar um que ainda não chegou à TV: basta não o mandar
            if (a == "delete" && _cmds.RemoveAll(c => c.A == "add" && c.Id == id) > 0)
            {
                _cmds.RemoveAll(c => c.Id == id);
                goto saved;
            }
            // número crescente mesmo entre sessões (a TV guarda o último que aplicou)
            long seq = Math.Max(_lastSeq + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            _lastSeq = seq;
            _cmds.Add(new DlCmd(seq, a, id, job));
        }
        saved:
        Save();
        Changed?.Invoke();
    }

    /// <summary>Um link verificado → comando "add" (com as partes, se for um MKV grande).</summary>
    /// <param name="id">Para um download feito pelo PC: o mesmo id (o PC passa-o à TV quando acaba).</param>
    /// <param name="origin">"pc": a TV copia-o do PC (não da internet).</param>
    public string Add(DownloadPlan p, string? folderId, string? folderName, string? id = null, string? origin = null)
    {
        id ??= Guid.NewGuid().ToString("N")[..12];
        var job = new JsonObject
        {
            ["id"] = id, ["url"] = p.Url, ["title"] = p.Title, ["file"] = p.FileName, ["ext"] = p.Ext, ["container"] = p.Container,
            ["size"] = p.Size, ["dur"] = Math.Round(p.DurationSec, 3), ["folder"] = folderId, ["folderName"] = folderName,
        };
        if (origin != null) job["origin"] = origin;
        if (p.Parts is { Count: > 0 } parts)
            job["parts"] = new JsonArray(parts.Select(x => (JsonNode)new JsonObject
            {
                ["from"] = x.From, ["to"] = x.To, ["head"] = Convert.ToBase64String(x.Head), ["cues"] = Convert.ToBase64String(x.Cues),
                ["hl"] = x.Head.Length, ["bytes"] = x.Bytes, ["start"] = Math.Round(x.Start, 3), ["dur"] = Math.Round(x.Dur, 3),
            }).ToArray());
        Enqueue("add", id, job);
        Log.Write($"download para a TV {id}: {p.Title} ({LinkItem.FormatSize(p.Size)}{(p.Parts is { Count: > 1 } ps ? $", {ps.Count} partes" : "")}) → {folderName ?? "início"}");
        return id;
    }

    public int PendingCommands { get { lock (_gate) return _cmds.Count; } }

    /// <summary>Espaço livre no disco da TV, como a TV o disse com os downloads.</summary>
    public long? Free { get { lock (_gate) return _state?.Free; } }

    /// <summary>
    /// O que o PC mostra: o estado da TV com os comandos por entregar já aplicados (como a TV os vai fazer).
    /// Os acabados de adicionar aparecem com o estado "sending" (à espera da TV).
    /// </summary>
    public List<DlJob> View()
    {
        lock (_gate)
        {
            var jobs = (_state?.Jobs ?? []).ToList();
            foreach (var c in _cmds)
            {
                int i = c.Id == null ? -1 : jobs.FindIndex(j => j.Id == c.Id);
                switch (c.A)
                {
                    case "add" when i < 0 && c.Job is JsonObject o:
                        long size = o["size"]?.GetValue<long>() ?? 0;
                        int parts = o["parts"] is JsonArray pa ? pa.Count : 1;
                        jobs.Add(new DlJob(c.Id!, o["title"]?.GetValue<string>() ?? "Filme", o["file"]?.GetValue<string>() ?? "", o["ext"]?.GetValue<string>() ?? "",
                            o["folder"]?.GetValue<string?>(), o["folderName"]?.GetValue<string?>(), size, size, 0, "sending", Parts: parts,
                            Added: new DateTimeOffset(c.Utc).ToUnixTimeMilliseconds(), Origin: o["origin"]?.GetValue<string?>()));
                        break;
                    case "pause" when i >= 0 && jobs[i].Pending: jobs[i] = jobs[i] with { State = "paused", Speed = 0 }; break;
                    case "resume" when i >= 0 && jobs[i].State == "paused": jobs[i] = jobs[i] with { State = "queued" }; break;
                    case "retry" when i >= 0 && jobs[i].State is "failed" or "waiting" or "nospace": jobs[i] = jobs[i] with { State = "queued", Error = null }; break;
                    case "delete" when i >= 0: jobs.RemoveAt(i); break;
                    case "pauseall":
                        for (int k = 0; k < jobs.Count; k++) if (jobs[k].Pending && jobs[k].State != "sending") jobs[k] = jobs[k] with { State = "paused", Speed = 0 };
                        break;
                    case "resumeall":
                        for (int k = 0; k < jobs.Count; k++) if (jobs[k].State == "paused") jobs[k] = jobs[k] with { State = "queued" };
                        break;
                    case "clear": jobs.RemoveAll(j => j.State == "done"); break;
                }
            }
            return jobs;
        }
    }
}
