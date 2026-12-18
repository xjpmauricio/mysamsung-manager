using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MySamsungManager;

/// <summary>Pasta na app da TV. <see cref="Pin"/> é o hash do PIN (nunca o PIN) — ver <see cref="TvLibrary.PinHash"/>.</summary>
public sealed record TvFolder(string Id, string Name, string? Pin);

/// <summary>Playlist: só aparece onde foi criada (<see cref="Folder"/> null = início); os vídeos são desse sítio.</summary>
public sealed record TvPlaylist(string Id, string Name, string? Folder, List<string> Ids);

/// <summary>Um vídeo como a TV o mostra (do PC ou da pasta Movies do disco ligado à TV).</summary>
public sealed record TvItem(string Id, string Title, bool Disk, string Source, long Size, string State, bool Ok, string Cls, bool Thumb, int Dur, string? Ext = null,
    /// <summary>Filme do disco: o nome do ficheiro (com a extensão), como está no disco.</summary>
    string? File = null,
    /// <summary>Filme do disco: os .srt que a TV lhe associou (nomes dos ficheiros).</summary>
    List<string>? Subs = null,
    /// <summary>Línguas das legendas que o vídeo tem na TV ("" = desconhecida); vazio = sem legendas.</summary>
    List<string>? SubLangs = null,
    /// <summary>Filme do disco: línguas das legendas embutidas no MKV; [] = não tem; null = a TV ainda não leu o ficheiro.</summary>
    List<string>? EmbSubs = null,
    /// <summary>Filme do disco em partes (descarregado pela TV): tamanho da 1.ª parte, a que se lê para a imagem.</summary>
    long? ReadSize = null);

/// <summary>O que a TV está a dar: id, em pausa, e "2 de 5" quando é a reprodução em loop.</summary>
public sealed record TvNow(string Id, bool Paused, string? Loop);

/// <summary>Estado que a app da TV manda (POST /api/library): pastas da pen ligada, vídeos e o que está a dar.</summary>
public sealed record TvState(
    int Rev, long OpSeq, string? Drive,
    List<TvFolder> Folders, Dictionary<string, string> FolderOf, List<TvItem> Items, TvNow? Now, List<TvPlaylist>? Playlists = null,
    /// <summary>Ids antigos dos filmes do disco → novos (a TV deixou de pôr o nome do disco no id).</summary>
    Dictionary<string, string>? DiskIdMap = null,
    /// <summary>Vídeos do PC que a TV já passou para a pasta Movies: id do link → id do filme do disco.</summary>
    Dictionary<string, string>? Moved = null);

/// <summary>
/// Mudança pedida no PC; a TV aplica-a (uma só vez, pelo número) na próxima consulta (~3 s) e devolve o estado novo.
/// Tipos: create · rename · pin · move · delfolder · delete · plcreate · plrename · plset · pldelete · plplay ·
/// loop · pause · resume · stop.
/// </summary>
public sealed record TvOp(long Seq, string Type, string? Id = null, string? Name = null, string? Pin = null,
                          List<string>? Ids = null, string? Folder = null, string? Vid = null,
                          bool Replace = false)
{
    public DateTime Utc { get; init; } = DateTime.UtcNow;
    [JsonIgnore] public bool IsPlayer => Type is "loop" or "pause" or "resume" or "stop" or "plplay";
}

/// <summary>
/// As pastas da app da TV, vistas e mudadas no PC. A TV é a dona (as pastas ficam na pen ligada à TV, em
/// mysamsung/library.json); o PC guarda a última cópia que recebeu e as ops ainda por aplicar, para mostrar
/// logo o resultado (mesmo com a app da TV fechada: são aplicadas quando abrir). Thread-safe.
/// </summary>
public sealed class TvLibrary
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MySamsungManager", "tvlibrary.json");
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true, PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _gate = new();
    private TvState? _state;
    private List<TvOp> _ops = [];
    private long _lastSeq;

    /// <summary>Estado ou ops mudaram (thread de quem mudou — passar para a UI).</summary>
    public event Action? Changed;

    /// <summary>Último estado recebido da TV (null: a TV ainda não o mandou).</summary>
    public TvState? State { get { lock (_gate) return _state; } }

    /// <summary>Quando a TV mandou o estado pela última vez.</summary>
    public DateTime ReceivedUtc { get; private set; }

    // ---------- várias TVs com a app aberta ----------
    // O PC segue uma só TV (a "ativa"): a que tem a pen/disco ligado. As outras (ex.: a drive passou para outra TV e a
    // app ficou aberta na antiga) não mudam o que o PC mostra nem recebem as ops — senão o estado saltava entre as duas.
    private string? _activeIp;
    private bool _activeHasDrive;
    private DateTime _activeSeenUtc;
    private static readonly TimeSpan ActiveTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Uma TV fez um pedido (qualquer um): mantém a ativa como "viva".</summary>
    public void Seen(string ip) { lock (_gate) if (ip == _activeIp) _activeSeenUtc = DateTime.UtcNow; }

    /// <summary>Esta TV é a que o PC segue? (sem nenhuma ativa, ou a ativa calada há 20 s: qualquer uma serve)</summary>
    public bool IsActive(string ip)
    {
        lock (_gate) return _activeIp == null || ip == _activeIp || DateTime.UtcNow - _activeSeenUtc > ActiveTimeout;
    }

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
                // ops de leitor (loop, pausa…) só valem na hora; as outras ficam até a TV as aplicar
                _ops = (f.Ops ?? []).Where(o => !o.IsPlayer).ToList();
                _lastSeq = Math.Max(f.LastSeq, _ops.Count > 0 ? _ops.Max(o => o.Seq) : 0);
            }
        }
        catch (Exception ex) { Log.Write("tvlibrary: " + ex.Message); }
    }

    private void Save()
    {
        try
        {
            Saved s;
            lock (_gate) s = new Saved(_state, _ops.Where(o => !o.IsPlayer).ToList(), _lastSeq);
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(s, Json));
        }
        catch (Exception ex) { Log.Write("tvlibrary: " + ex.Message); }
    }

    private sealed record Saved(TvState? State, List<TvOp>? Ops, long LastSeq);

    // ---------- servidor ----------

    /// <summary>A TV mandou o estado. As ops que ela já aplicou saem da fila.</summary>
    public void Receive(string body, string ip)
    {
        TvState? st;
        try { st = JsonSerializer.Deserialize<TvState>(body, Json); }
        catch (Exception ex) { Log.Write("tvlibrary: estado inválido: " + ex.Message); return; }
        if (st == null) return;
        lock (_gate)
        {
            bool stale = DateTime.UtcNow - _activeSeenUtc > ActiveTimeout;
            // outra TV passa a ser a seguida se a atual deixou de responder, ou se esta tem a drive e a atual não
            bool take = _activeIp == null || ip == _activeIp || stale || (st.Drive != null && !_activeHasDrive);
            if (!take) return;
            if (ip != _activeIp) Log.Write($"TV seguida: {ip}" + (st.Drive != null ? " (com a drive)" : " (sem drive)"));
            _activeIp = ip; _activeHasDrive = st.Drive != null; _activeSeenUtc = DateTime.UtcNow;
        }
        st = st with { Folders = st.Folders ?? [], FolderOf = st.FolderOf ?? [], Items = st.Items ?? [], Playlists = st.Playlists ?? [] };
        DiskThumbs.Rename(st.DiskIdMap);
        st = st with { DiskIdMap = null }; // não precisa de ficar guardado
        lock (_gate)
        {
            _state = st;
            _ops.RemoveAll(o => o.Seq <= st.OpSeq || (o.IsPlayer && DateTime.UtcNow - o.Utc > TimeSpan.FromMinutes(1)));
        }
        ReceivedUtc = DateTime.UtcNow;
        Save();
        Changed?.Invoke();
    }

    /// <summary>Para o /api/links: as ops por aplicar (com a idade) e a revisão que o PC conhece.</summary>
    public (object[] Ops, object? Lib) ForTv()
    {
        lock (_gate)
        {
            var ops = _ops.Select(o => (object)new
            {
                seq = o.Seq, type = o.Type, id = o.Id, name = o.Name, pin = o.Pin, ids = o.Ids, folder = o.Folder, vid = o.Vid, replace = o.Replace,
                ageSec = (DateTime.UtcNow - o.Utc).TotalSeconds,
            }).ToArray();
            // a revisão só conta se veio desta sessão (o PC reabriu → pede o estado outra vez)
            object? lib = _state == null || ReceivedUtc == default ? null : new { rev = _state.Rev, drive = _state.Drive };
            return (ops, lib);
        }
    }

    // ---------- mudanças pedidas no PC ----------

    public void Enqueue(TvOp op)
    {
        lock (_gate)
        {
            // número crescente mesmo entre sessões (a TV guarda o último que aplicou)
            long seq = Math.Max(_lastSeq + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            _lastSeq = seq;
            _ops.Add(op with { Seq = seq, Utc = DateTime.UtcNow });
        }
        Save();
        Changed?.Invoke();
    }

    public int PendingCount { get { lock (_gate) return _ops.Count(o => !o.IsPlayer); } }

    /// <summary>O que o PC mostra: o estado da TV com as ops por aplicar já feitas.</summary>
    public sealed record LibView(List<TvFolder> Folders, Dictionary<string, string> FolderOf, List<TvItem> Items, List<TvPlaylist> Playlists,
                                 Dictionary<string, string>? Moved = null);

    /// <summary>
    /// O que o PC mostra: o estado da TV com as ops ainda por aplicar já feitas (como a TV as vai fazer),
    /// para o resultado aparecer logo.
    /// </summary>
    public LibView View()
    {
        lock (_gate)
        {
            var folders = (_state?.Folders ?? []).ToList();
            var of = new Dictionary<string, string>(_state?.FolderOf ?? []);
            var items = (_state?.Items ?? []).ToList();
            var pls = (_state?.Playlists ?? []).Select(p => p with { Ids = [.. p.Ids] }).ToList();
            foreach (var o in _ops)
            {
                int i = folders.FindIndex(f => f.Id == o.Id), j = pls.FindIndex(p => p.Id == o.Id);
                switch (o.Type)
                {
                    case "create" when i < 0 && o.Id != null && o.Name != null: folders.Add(new TvFolder(o.Id, o.Name, o.Pin)); break;
                    case "rename" when i >= 0 && o.Name != null: folders[i] = folders[i] with { Name = o.Name }; break;
                    case "pin" when i >= 0: folders[i] = folders[i] with { Pin = o.Pin }; break;
                    case "move":
                        bool to = o.Folder != null && folders.Any(f => f.Id == o.Folder);
                        foreach (var id in o.Ids ?? []) { if (to) of[id] = o.Folder!; else of.Remove(id); }
                        break;
                    case "delfolder" when i >= 0:
                        folders.RemoveAt(i);
                        foreach (var k in of.Where(x => x.Value == o.Id).Select(x => x.Key).ToList()) of.Remove(k);
                        break;
                    case "delete" when o.Vid != null:
                        items.RemoveAll(x => x.Id == o.Vid);
                        of.Remove(o.Vid);
                        foreach (var p in pls) p.Ids.Remove(o.Vid);
                        break;
                    case "plcreate" when j < 0 && o.Id != null && o.Name != null:
                        pls.Add(new TvPlaylist(o.Id, o.Name, o.Folder != null && folders.Any(f => f.Id == o.Folder) ? o.Folder : null, [.. o.Ids ?? []]));
                        break;
                    case "plrename" when j >= 0 && o.Name != null: pls[j] = pls[j] with { Name = o.Name }; break;
                    case "plset" when j >= 0: pls[j] = pls[j] with { Ids = [.. o.Ids ?? []] }; break;
                    case "pldelete" when j >= 0: pls.RemoveAt(j); break;
                }
                Prune(folders, of, pls);
            }
            return new LibView(folders, of, items, pls, _state?.Moved);
        }
    }

    /// <summary>Como prunePlaylists na TV: uma playlist só tem vídeos do sítio dela; pasta apagada → início.</summary>
    private static void Prune(List<TvFolder> folders, Dictionary<string, string> of, List<TvPlaylist> pls)
    {
        for (int k = 0; k < pls.Count; k++)
        {
            var p = pls[k];
            if (p.Folder != null && !folders.Any(f => f.Id == p.Folder)) pls[k] = p = p with { Folder = null };
            p.Ids.RemoveAll(id =>
            {
                string? fid = of.TryGetValue(id, out var f) && folders.Any(x => x.Id == f) ? f : null;
                return fid != p.Folder;
            });
        }
    }

    public TvFolder? Folder(string id) => View().Folders.FirstOrDefault(f => f.Id == id);

    /// <summary>O vídeo do PC já está na pasta Movies da TV (passou a ser um filme do disco)?</summary>
    public bool IsMoved(string linkId) { lock (_gate) return _state?.Moved?.ContainsKey(linkId) == true; }
    public TvPlaylist? Playlist(string id) => View().Playlists.FirstOrDefault(p => p.Id == id);

    public static string NewFolderId() =>
        "f" + ToBase36(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) + ToBase36(Random.Shared.Next(1296));

    private static string ToBase36(long v)
    {
        const string d = "0123456789abcdefghijklmnopqrstuvwxyz";
        var s = "";
        do { s = d[(int)(v % 36)] + s; v /= 36; } while (v > 0);
        return s;
    }

    /// <summary>
    /// PIN → hash (16 hex), igual ao da app da TV (pinHash em app.js): duas FNV-1a de 32 bits sobre
    /// "mysamsung-pin|{pasta}|{pin}", 2000 voltas. Só serve para o PIN não ficar à vista no ficheiro.
    /// </summary>
    public static string PinHash(string folderId, string pin)
    {
        var s = "mysamsung-pin|" + folderId + "|" + pin;
        uint a = 2166136261, b = 3735928559;
        unchecked
        {
            for (int r = 0; r < 2000; r++)
            {
                foreach (char ch in s)
                {
                    a = (a ^ ch) * 16777619;
                    b = (b ^ ch) * 16777619;
                }
                b ^= a;
            }
        }
        return a.ToString("x8") + b.ToString("x8");
    }
}
