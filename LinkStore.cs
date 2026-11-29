using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MySamsungManager;

/// <summary>Como o vídeo é visto na TV.</summary>
public enum LinkKind
{
    /// <summary>YouTube: leitor dentro da app da TV (página servida pelo PC).</summary>
    YouTube,
    /// <summary>Ficheiro de vídeo direto (.mp4, .m3u8…): leitor HTML5 dentro da app.</summary>
    Video,
    /// <summary>Outro site: abre no browser da TV.</summary>
    Web,
}

/// <summary>Um link enviado para a TV (o mesmo formato é servido à app da TV em /api/links).</summary>
public sealed record VideoLink(
    string Id,
    string Url,
    LinkKind Kind,
    string Title,
    string? Thumbnail,
    string Source,
    string? VideoId,
    DateTime AddedUtc,
    bool Convert = false,
    string? Codec = null,
    double DurationSec = 0);

/// <summary>Lista de links guardada em %APPDATA%\MySamsungManager\links.json. Thread-safe (a TV apaga pelo servidor).</summary>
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

    public static JsonSerializerOptions JsonOptions => Json;

    public void Load()
    {
        try
        {
            if (File.Exists(FilePath))
                lock (_gate) _links = JsonSerializer.Deserialize<List<VideoLink>>(File.ReadAllText(FilePath), Json) ?? [];
        }
        catch (Exception ex) { Log.Write("links.json inválido: " + ex.Message); }
    }

    /// <summary>Mais recente primeiro.</summary>
    public IReadOnlyList<VideoLink> All { get { lock (_gate) return _links.OrderByDescending(l => l.AddedUtc).ToList(); } }

    /// <summary>Muda sempre que a lista muda (a TV usa-o para saber se precisa de redesenhar).</summary>
    public long Version => Interlocked.Read(ref _version);

    public void Add(VideoLink link)
    {
        lock (_gate)
        {
            _links.RemoveAll(l => l.Url.Equals(link.Url, StringComparison.OrdinalIgnoreCase)); // reenviar = sobe para o topo
            _links.Add(link);
            Save();
        }
        Changed?.Invoke();
    }

    /// <summary>Atualiza um link existente (ex.: depois de ler o formato).</summary>
    public void Update(VideoLink link)
    {
        lock (_gate)
        {
            int i = _links.FindIndex(l => l.Id == link.Id);
            if (i < 0) return;
            _links[i] = link;
            Save();
        }
        Changed?.Invoke();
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
        if (removed) Changed?.Invoke();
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
