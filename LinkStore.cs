using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MySamsungManager;

/// <summary>Tipo de link. Só vídeos são aceites (YouTube e páginas web foram retirados).</summary>
public enum LinkKind { YouTube, Video, Web }

/// <summary>Em que ponto está um vídeo a caminho da pen USB da TV.</summary>
public static class LinkStatus
{
    /// <summary>O PC está a descarregar/converter o vídeo para um MP4 que a TV lê.</summary>
    public const string Preparing = "preparing";
    /// <summary>O MP4 está pronto no PC; a TV está a recebê-lo (ou vai receber).</summary>
    public const string Ready = "ready";
    /// <summary>O vídeo está na pen USB da TV — vê-se sem o PC.</summary>
    public const string OnTv = "ontv";
    public const string Failed = "failed";
}

/// <summary>Um vídeo enviado para a TV (o mesmo formato é servido à app da TV em /api/links).</summary>
public sealed record VideoLink(
    string Id,
    string Url,
    LinkKind Kind,
    string Title,
    /// <summary>Imagem de pré-visualização como data: URI (a TV guarda-a e mostra-a mesmo sem o PC).</summary>
    string? Thumbnail,
    string Source,
    string? VideoId,
    DateTime AddedUtc,
    bool Convert = false,
    string? Codec = null,
    double DurationSec = 0,
    string? Status = null,
    /// <summary>Progresso da preparação no PC (0–1).</summary>
    double Progress = 0,
    /// <summary>Progresso da receção na TV (0–1), comunicado pela app da TV.</summary>
    double TvProgress = 0,
    /// <summary>Tamanho do MP4 final (o que fica na pen); antes disso, uma estimativa.</summary>
    long SizeBytes = 0,
    bool SizeIsEstimate = true,
    string? Error = null,
    /// <summary>Instante (s) de onde veio a imagem do tile; 0 = imagem provisória (ou nenhuma).</summary>
    double ThumbAtSec = 0,
    /// <summary>Extensão do ficheiro na pen ("mp4", ou "mkv" quando o ficheiro do PC vai tal como está).</summary>
    string Ext = "mp4",
    /// <summary>Ficheiro do PC servido tal como está (não é cópia: nunca se apaga).</summary>
    string? DirectPath = null,
    /// <summary>Resumo do vídeo (ex.: "HEVC 3840×2160 HDR").</summary>
    string? VideoInfo = null,
    IReadOnlyList<AudioInfo>? Audio = null,
    IReadOnlyList<SubInfo>? Subs = null,
    int Width = 0,
    int Height = 0,
    /// <summary>Vídeos com mais de 2 GB: as partes (a TV não grava ficheiros maiores); o leitor junta-as.</summary>
    IReadOnlyList<PartInfo>? Parts = null,
    /// <summary>Tirado da lista "Vídeos enviados" do PC (Limpar lista) — continua na TV e no separador "Como na TV".</summary>
    bool HiddenOnPc = false)
{
    /// <summary>Vídeo escolhido no PC (caminho de um ficheiro) em vez de um link.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsLocal => !Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Lista de vídeos guardada em %APPDATA%\MySamsungManager\links.json. Thread-safe (a TV fala pelo servidor).</summary>
public sealed class LinkStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MySamsungManager", "links.json");
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly object _gate = new();
    private List<VideoLink> _links = [];
    private long _version;

    /// <summary>A lista mudou (thread de quem mudou — passar para a UI).</summary>
    public event Action? Changed;
    /// <summary>Um vídeo foi apagado (no PC ou na TV): para cancelar a preparação e apagar o ficheiro.</summary>
    public event Action<string>? Removed;

    public static JsonSerializerOptions JsonOptions => Json;

    public void Load()
    {
        try
        {
            if (File.Exists(FilePath))
                lock (_gate)
                {
                    _links = JsonSerializer.Deserialize<List<VideoLink>>(File.ReadAllText(FilePath), Json) ?? [];
                    // YouTube e páginas web deixaram de ser suportados
                    int dropped = _links.RemoveAll(l => l.Kind != LinkKind.Video);
                    if (dropped > 0) { Log.Write($"{dropped} links que não são vídeos foram retirados"); Save(); }
                }
        }
        catch (Exception ex) { Log.Write("links.json inválido: " + ex.Message); }
    }

    /// <summary>Mais recente primeiro.</summary>
    public IReadOnlyList<VideoLink> All { get { lock (_gate) return _links.OrderByDescending(l => l.AddedUtc).ToList(); } }

    public long Version => Interlocked.Read(ref _version);

    public void Add(VideoLink link)
    {
        List<string> replaced;
        lock (_gate)
        {
            // reenviar o mesmo link = substitui o anterior
            replaced = _links.Where(l => l.Url.Equals(link.Url, StringComparison.OrdinalIgnoreCase)).Select(l => l.Id).ToList();
            _links.RemoveAll(l => replaced.Contains(l.Id));
            _links.Add(link);
            Save();
        }
        foreach (var id in replaced) Removed?.Invoke(id);
        Changed?.Invoke();
    }

    /// <summary>Altera um vídeo. <paramref name="persist"/> = false para progresso (muda muitas vezes; não vale a pena gravar).</summary>
    public VideoLink? Modify(string id, Func<VideoLink, VideoLink> change, bool persist = true)
    {
        VideoLink? result;
        lock (_gate)
        {
            int i = _links.FindIndex(l => l.Id == id);
            if (i < 0) return null;
            result = _links[i] = change(_links[i]);
            if (persist) Save(); else Interlocked.Increment(ref _version);
        }
        Changed?.Invoke();
        return result;
    }

    public VideoLink? Get(string id) { lock (_gate) return _links.FirstOrDefault(l => l.Id == id); }

    public bool Remove(string id)
    {
        bool removed;
        lock (_gate)
        {
            removed = _links.RemoveAll(l => l.Id == id) > 0;
            if (removed) Save();
        }
        if (removed) { Removed?.Invoke(id); Changed?.Invoke(); }
        return removed;
    }

    private void Save() // chamado com o lock
    {
        Interlocked.Increment(ref _version);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_links, Json));
        }
        catch (Exception ex) { Log.Write("guardar links: " + ex.Message); }
    }
}
