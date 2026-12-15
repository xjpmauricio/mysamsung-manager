using System.IO;
using System.Text.Json;

namespace MySamsungManager;

public sealed class AppSettings
{
    /// <summary>Abrir a app na TV sempre que se envia um link.</summary>
    public bool OpenOnSend { get; set; } = true;
    /// <summary>A TV ligou e há downloads por acabar: abrir a app mysamsung na TV para continuarem.</summary>
    public bool OpenForDownloads { get; set; } = true;
    public string? TvUdn { get; set; }
    public string? TvAddress { get; set; }
    /// <summary>Última pasta de onde se escolheram vídeos.</summary>
    public string? LastFolder { get; set; }
    /// <summary>Autorização da API remota da Samsung (UDN → token). Nunca vai para o log.</summary>
    public Dictionary<string, string> SamsungTokens { get; set; } = new();

    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MySamsungManager", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch { }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}
