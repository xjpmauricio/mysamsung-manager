using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MySamsungManager;

/// <summary>Um download feito pelo PC (guardado entre sessões).</summary>
public sealed record PcJob(string Id, string Url, string Title, string File, string Ext, string Container, long Size, double Dur,
    string? Folder, string? FolderName, long Added, string State = "queued", long Got = 0, string? Error = null, int Tries = 0);

/// <summary>
/// Downloads feitos pelo PC: o filme vem da internet para o PC (%LOCALAPPDATA%\MySamsungManager\downloads), é verificado
/// e depois passa para a TV — a TV copia-o do PC (GET /dl/{id}.{ext}) para a pasta escolhida, num só ficheiro até 2 GB,
/// em partes acima disso (a TV não grava ficheiros maiores; vê-se como um filme só). Quando a TV o tem, a cópia do PC
/// é apagada. Retoma depois de faltar a rede ou de fechar o Manager (continua de onde ia). Thread-safe.
/// Estados: queued · active · paused · waiting (tenta outra vez) · nospace · verifying · ready (à espera da TV) ·
/// failed · handed (já passado à TV: a partir daí é um download da TV, com Origin = "pc").
/// </summary>
public sealed class PcDownloads
{
    public static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MySamsungManager", "downloads");
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MySamsungManager", "pcdownloads.json");
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 10 })
    { Timeout = Timeout.InfiniteTimeSpan };

    private const int Slots = 2;
    private const long Margin = 500L << 20;

    private readonly object _gate = new();
    private static readonly object SaveGate = new();
    private readonly TvDownloads _tv;
    private readonly Func<string?> _serverBase;
    private List<PcJob> _jobs = [];
    private readonly Dictionary<string, Run> _runs = [];
    private readonly Dictionary<string, (long Speed, DateTime NextTry)> _live = [];
    private Timer? _timer;
    private DateTime _lastSave;

    /// <summary>Erro já tratado (o download já ficou "falhou").</summary>
    private sealed class Handled : Exception;

    private sealed class Run { public CancellationTokenSource Cts = new(); public string Stop = ""; }

    public event Action? Changed;

    static PcDownloads() =>
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) mysamsung");

    /// <param name="serverBase">Endereço deste PC visto da TV (ex.: http://192.168.1.246:8790), ou null sem TV.</param>
    public PcDownloads(TvDownloads tv, Func<string?> serverBase)
    {
        _tv = tv;
        _serverBase = serverBase;
    }

    public void Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var list = JsonSerializer.Deserialize<List<PcJob>>(File.ReadAllText(FilePath), Json) ?? [];
                // o que estava a meio quando o Manager fechou continua
                lock (_gate) _jobs = list.Select(j => j.State is "active" or "verifying" ? j with { State = "queued" } : j).ToList();
            }
        }
        catch (Exception ex) { Log.Write("downloads no PC: " + ex.Message); }
    }

    public void Start() => _timer = new Timer(_ => Tick(), null, 1000, 1000);

    /// <summary>Ao fechar o Manager: pára os downloads (o que já veio fica, e continua na próxima vez).</summary>
    public void Stop()
    {
        _timer?.Dispose();
        lock (_gate) foreach (var r in _runs.Values) { r.Stop = "close"; r.Cts.Cancel(); }
        Save();
    }

    private void Save()
    {
        try
        {
            List<PcJob> copy;
            lock (_gate) copy = [.. _jobs];
            // uma gravação de cada vez (o servidor, o motor e a janela gravam de threads diferentes)
            lock (SaveGate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(copy, Json));
            }
            _lastSave = DateTime.UtcNow;
        }
        catch (Exception ex) { Log.Write("downloads no PC: " + ex.Message); }
    }

    private void Set(string id, Func<PcJob, PcJob> f, bool save = true)
    {
        lock (_gate)
        {
            int i = _jobs.FindIndex(j => j.Id == id);
            if (i < 0) return;
            _jobs[i] = f(_jobs[i]);
        }
        if (save) Save();
        Changed?.Invoke();
    }

    private PcJob? Get(string id) { lock (_gate) return _jobs.FirstOrDefault(j => j.Id == id); }

    private static string PartPath(PcJob j) => Path.Combine(Dir, j.Id + "." + j.Ext + ".part");
    private static string DonePath(PcJob j) => Path.Combine(Dir, j.Id + "." + j.Ext);

    /// <summary>O ficheiro pronto para a TV copiar (GET /dl/{id}.{ext}), ou null.</summary>
    public string? FileFor(string id, string ext)
    {
        var j = Get(id);
        if (j == null || !string.Equals(j.Ext, ext, StringComparison.OrdinalIgnoreCase) || j.State is not ("ready" or "handed")) return null;
        var p = DonePath(j);
        return File.Exists(p) ? p : null;
    }

    // ================= ações =================

    public string Add(DownloadPlan p, string? folderId, string? folderName)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        var j = new PcJob(id, p.Url, p.Title, p.FileName, p.Ext, p.Container, p.Size, p.DurationSec, folderId, folderName,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        lock (_gate) _jobs.Add(j);
        Log.Write($"download no PC {id}: {p.Title} ({LinkItem.FormatSize(p.Size)}) → {folderName ?? "início"}");
        Save();
        Changed?.Invoke();
        Tick();
        return id;
    }

    public void Pause(string id)
    {
        var j = Get(id);
        if (j == null || j.State is "verifying" or "ready" or "handed" or "failed" or "paused") return;
        StopRun(id, "pause");
        Set(id, x => x with { State = "paused" });
    }

    public void Resume(string id)
    {
        if (Get(id)?.State != "paused") return;
        Set(id, x => x with { State = "queued", Error = null });
        Tick();
    }

    public void Retry(string id)
    {
        if (Get(id)?.State is not ("failed" or "waiting" or "nospace")) return;
        Set(id, x => x with { State = "queued", Error = null, Tries = 0 });
        Tick();
    }

    /// <summary>Apaga o download e o que já veio para o PC.</summary>
    public void Delete(string id)
    {
        var j = Get(id);
        if (j == null) return;
        StopRun(id, "delete");
        lock (_gate) _jobs.RemoveAll(x => x.Id == id);
        DeleteFiles(j);
        Log.Write($"download no PC {id} apagado");
        Save();
        Changed?.Invoke();
    }

    public void PauseAll() { foreach (var j in Snapshot()) Pause(j.Id); }
    public void ResumeAll() { foreach (var j in Snapshot()) Resume(j.Id); }

    /// <summary>Botão carregado na TV para um download do PC.</summary>
    public void Command(PcCmd c)
    {
        switch (c.A)
        {
            case "pause" when c.Id != null: Pause(c.Id); break;
            case "resume" when c.Id != null: Resume(c.Id); break;
            case "retry" when c.Id != null: Retry(c.Id); break;
            case "delete" when c.Id != null: Delete(c.Id); break;
            case "pauseall": PauseAll(); break;
            case "resumeall": ResumeAll(); break;
        }
    }

    private void StopRun(string id, string why)
    {
        lock (_gate) if (_runs.TryGetValue(id, out var r)) { r.Stop = why; r.Cts.Cancel(); }
    }

    private static void DeleteFiles(PcJob j)
    {
        foreach (var p in new[] { PartPath(j), DonePath(j) })
            try { if (File.Exists(p)) File.Delete(p); } catch (Exception ex) { Log.Write("downloads no PC: apagar " + p + ": " + ex.Message); }
    }

    private List<PcJob> Snapshot() { lock (_gate) return [.. _jobs]; }

    // ================= estado para mostrar =================

    /// <summary>Os downloads que ainda estão no PC (os já passados à TV aparecem como downloads da TV).</summary>
    public List<DlJob> View()
    {
        lock (_gate)
            return _jobs.Where(j => j.State != "handed").Select(j =>
            {
                _live.TryGetValue(j.Id, out var lv);
                int? retry = j.State is "waiting" or "nospace" && lv.NextTry > DateTime.UtcNow ? (int)(lv.NextTry - DateTime.UtcNow).TotalSeconds : null;
                return new DlJob(j.Id, j.Title, j.File, j.Ext, j.Folder, j.FolderName, j.Size, j.Size, j.Got, j.State, j.Error,
                    j.State == "active" ? lv.Speed : 0, Added: j.Added, RetryIn: retry, Where: "pc");
            }).ToList();
    }

    /// <summary>O que os downloads do PC ainda vão ocupar no disco da TV.</summary>
    public long ReservedOnTv { get { lock (_gate) return _jobs.Where(j => j.State is not ("handed" or "failed")).Sum(j => j.Size); } }

    /// <summary>Há downloads do PC à espera da TV (prontos para copiar).</summary>
    public bool WaitingForTv { get { lock (_gate) return _jobs.Any(j => j.State == "ready"); } }

    // ================= motor =================

    private int _ticking;

    private void Tick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
        try
        {
            var now = DateTime.UtcNow;
            List<PcJob> start = [];
            lock (_gate)
            {
                int running = _runs.Count;
                foreach (var j in _jobs.OrderBy(j => j.Added))
                {
                    if (running >= Slots) break;
                    if (_runs.ContainsKey(j.Id)) continue;
                    bool due = j.State == "queued" ||
                               (j.State is "waiting" or "nospace" && (!_live.TryGetValue(j.Id, out var lv) || lv.NextTry <= now));
                    if (!due) continue;
                    _runs[j.Id] = new Run();
                    running++;
                    start.Add(j);
                }
            }
            foreach (var j in start) _ = RunAsync(j.Id);
            HandOff();
            CleanUp();
            // progresso: grava de vez em quando (para retomar do sítio certo)
            if (DateTime.UtcNow - _lastSave > TimeSpan.FromSeconds(10) && Snapshot().Any(j => j.State == "active")) Save();
        }
        catch (Exception ex) { Log.Write("downloads no PC: " + ex); }
        finally { Interlocked.Exchange(ref _ticking, 0); }
    }

    private void Wait(string id, string error, int? seconds = null)
    {
        var j = Get(id);
        if (j == null) return;
        int s = seconds ?? Math.Min(120, 5 << Math.Min(5, j.Tries));
        lock (_gate) _live[id] = (0, DateTime.UtcNow.AddSeconds(s));
        Set(id, x => x with { State = "waiting", Error = error, Tries = x.Tries + 1 });
        Log.Write($"download no PC {id}: {error} — tenta outra vez em {s} s");
    }

    private void Fail(string id, string error)
    {
        Set(id, x => x with { State = "failed", Error = error });
        Log.Write($"download no PC {id} falhou: {error}");
    }

    private async Task RunAsync(string id)
    {
        Run run;
        lock (_gate) run = _runs[id];
        try
        {
            var j = Get(id);
            if (j == null) return;
            Directory.CreateDirectory(Dir);

            // espaço no disco do PC
            long have = File.Exists(PartPath(j)) ? new FileInfo(PartPath(j)).Length : 0;
            long free = new DriveInfo(Path.GetPathRoot(Dir)!).AvailableFreeSpace;
            if (j.Size - have + Margin > free)
            {
                lock (_gate) _live[id] = (0, DateTime.UtcNow.AddSeconds(60));
                Set(id, x => x with { State = "nospace", Error = $"Sem espaço no disco do PC: faltam {LinkItem.FormatSize(j.Size - have + Margin - free)}" });
                return;
            }

            Set(id, x => x with { State = "active", Got = have, Error = null }, save: false);
            if (have < j.Size) await DownloadAsync(j, have, run.Cts.Token);
            if (run.Cts.IsCancellationRequested) return;
            await VerifyAsync(id, run.Cts.Token);
        }
        catch (Handled) { }
        catch (OperationCanceledException) when (run.Cts.IsCancellationRequested) { }
        catch (HttpRequestException ex) { Wait(id, "Sem ligação ao servidor (" + ex.Message + ")"); }
        catch (IOException ex) { Wait(id, "Ligação interrompida (" + ex.Message + ")"); }
        catch (OperationCanceledException) { Wait(id, "O servidor deixou de responder"); }
        catch (Exception ex) { Fail(id, "Erro: " + ex.Message); Log.Write("download no PC " + id + ": " + ex); }
        finally
        {
            lock (_gate) { _runs.Remove(id); if (_live.TryGetValue(id, out var lv)) _live[id] = (0, lv.NextTry); }
            if (run.Stop is "pause" or "close") Save();
            Changed?.Invoke();
            if (run.Stop != "close") Tick();
        }
    }

    private async Task DownloadAsync(PcJob j, long have, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, j.Url);
        if (have > 0) req.Headers.Range = new RangeHeaderValue(have, null);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30)); // só para os cabeçalhos
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        cts.CancelAfter(Timeout.Infinite);

        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && have >= j.Size) return;
        if (!resp.IsSuccessStatusCode)
        {
            int code = (int)resp.StatusCode;
            if (code is 404 or 410) { Fail(j.Id, "O ficheiro já não existe no servidor (o link pode ter expirado)."); throw new Handled(); }
            if (code is 401 or 403) { Fail(j.Id, "O servidor recusou o acesso (link expirado?)."); throw new Handled(); }
            throw new HttpRequestException($"erro {code}");
        }
        bool partial = resp.StatusCode == HttpStatusCode.PartialContent;
        if (have > 0 && !partial) have = 0; // o servidor não retoma: recomeça
        if (partial && resp.Content.Headers.ContentRange?.From is long from && from != have)
            throw new HttpRequestException("o servidor respondeu com outro bocado do ficheiro");
        long total = partial ? resp.Content.Headers.ContentRange?.Length ?? j.Size : resp.Content.Headers.ContentLength ?? j.Size;
        if (total != j.Size) { Fail(j.Id, $"O ficheiro mudou no servidor ({LinkItem.FormatSize(total)} em vez de {LinkItem.FormatSize(j.Size)})."); throw new Handled(); }

        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = new FileStream(PartPath(j), have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20, true);
        var buf = new byte[1 << 20];
        long got = have, mark = have;
        var t0 = DateTime.UtcNow;
        double speed = 0;
        var lastPaint = DateTime.MinValue;
        while (got < j.Size)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            idle.CancelAfter(TimeSpan.FromSeconds(45)); // sem dados há 45 s: a ligação morreu
            int n;
            try { n = await src.ReadAsync(buf, idle.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("sem dados há 45 s", new TimeoutException()); }
            if (n <= 0) break;
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
            got += n;
            var now = DateTime.UtcNow;
            if ((now - t0).TotalSeconds >= 1)
            {
                double s = (got - mark) / (now - t0).TotalSeconds;
                speed = speed == 0 ? s : speed * 0.7 + s * 0.3;
                mark = got; t0 = now;
            }
            if ((now - lastPaint).TotalMilliseconds >= 500)
            {
                lastPaint = now;
                lock (_gate) _live[j.Id] = ((long)speed, DateTime.MinValue);
                Set(j.Id, x => x with { Got = got, Tries = 0 }, save: false);
            }
        }
        await dst.FlushAsync(ct);
        Set(j.Id, x => x with { Got = got }, save: true);
        if (got < j.Size) throw new IOException($"a ligação fechou aos {LinkItem.FormatSize(got)}", new EndOfStreamException());
    }

    /// <summary>Tamanho, tipo pelo conteúdo e (MKV) duração; depois fica pronto para a TV.</summary>
    private async Task VerifyAsync(string id, CancellationToken ct)
    {
        var j = Get(id)!;
        Set(id, x => x with { State = "verifying" });
        var part = PartPath(j);
        if (File.Exists(part))
        {
            if (new FileInfo(part).Length != j.Size) { DeleteFiles(j); Fail(id, "O ficheiro chegou com outro tamanho (danificado). Tenta outra vez."); return; }
            File.Move(part, DonePath(j), true);
        }
        var path = DonePath(j);
        if (!File.Exists(path)) { Set(id, x => x with { Got = 0 }); Wait(id, "O ficheiro desapareceu do PC — volta a descarregar", 2); return; }

        var head = await new FileRangeSource(path).ReadAsync(0, 64, ct);
        bool ok = j.Container switch
        {
            "mkv" or "webm" => head.Length >= 4 && head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3,
            "mp4" => head.Length >= 8 && head[4] == 'f' && head[5] == 't' && head[6] == 'y' && head[7] == 'p',
            _ => head.Length > 0,
        };
        if (ok && j.Container is "mkv" or "webm")
        {
            var (plan, err) = await MkvSplitter.PlanAsync(new FileRangeSource(path), ct, long.MaxValue / 4);
            if (plan == null) { ok = false; Log.Write($"download no PC {id}: MKV inválido: {err}"); }
            else if (j.Dur > 0 && plan.DurationSec > 0 && Math.Abs(plan.DurationSec - j.Dur) > 5) ok = false;
        }
        if (!ok) { DeleteFiles(j); Fail(id, "O ficheiro descarregado está danificado. Tenta outra vez."); return; }
        Set(id, x => x with { State = "ready", Got = x.Size, Error = null });
        Log.Write($"download no PC {id} concluído e verificado: {j.Title}");
        HandOff();
    }

    // ================= passar para a TV =================

    private int _handing;

    /// <summary>Prontos → download da TV a partir do PC (num só ficheiro até 2 GB; em partes acima disso).</summary>
    private void HandOff()
    {
        if (Interlocked.Exchange(ref _handing, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var j in Snapshot().Where(x => x.State == "ready"))
                {
                    var bas = _serverBase();
                    if (bas == null)
                    {
                        if (j.Error == null) Set(j.Id, x => x with { Error = "À espera de encontrar a TV na rede" });
                        continue;
                    }
                    var path = DonePath(j);
                    if (!File.Exists(path)) { Set(j.Id, x => x with { State = "queued", Got = 0 }); continue; }
                    List<MkvPart>? parts = null;
                    double dur = j.Dur;
                    if (j.Size > MkvSplitter.MaxPartBytes)
                    {
                        var (plan, err) = await MkvSplitter.PlanAsync(new FileRangeSource(path), CancellationToken.None);
                        if (plan == null) { Fail(j.Id, "Não deu para preparar as partes para a TV: " + err); continue; }
                        parts = plan.Parts;
                        if (plan.DurationSec > 0) dur = plan.DurationSec;
                    }
                    var p = new DownloadPlan($"{bas}/dl/{j.Id}.{j.Ext}", j.Title, j.File, j.Ext, j.Size, j.Container, dur, parts);
                    _tv.Add(p, j.Folder, j.FolderName, j.Id, "pc");
                    Set(j.Id, x => x with { State = "handed", Error = null });
                    Log.Write($"download no PC {j.Id}: passa para a TV ({(parts == null ? "um ficheiro" : parts.Count + " partes")})");
                }
            }
            catch (Exception ex) { Log.Write("downloads no PC: passar para a TV: " + ex); }
            finally { Interlocked.Exchange(ref _handing, 0); }
        });
    }

    /// <summary>A TV já tem o filme (ou o download foi apagado lá): apaga a cópia do PC.</summary>
    private void CleanUp()
    {
        var handed = Snapshot().Where(j => j.State == "handed").ToList();
        if (handed.Count == 0) return;
        var tv = _tv.View();
        foreach (var j in handed)
        {
            var t = tv.FirstOrDefault(x => x.Id == j.Id);
            if (t != null && t.State != "done") continue;
            DeleteFiles(j);
            lock (_gate) _jobs.RemoveAll(x => x.Id == j.Id);
            Log.Write($"download no PC {j.Id}: {(t == null ? "apagado na TV" : "já está na TV")} — cópia do PC apagada");
            Save();
            Changed?.Invoke();
        }
    }
}
