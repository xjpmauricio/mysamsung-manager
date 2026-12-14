using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MySamsungManager;

/// <summary>Um tile na app do PC (o mesmo conteúdo que a TV mostra). Atualiza-se no lugar (o progresso muda muito).</summary>
public sealed class LinkItem : INotifyPropertyChanged
{
    public LinkItem(VideoLink link)
    {
        Link = link;
        Thumb = LoadThumb(link.Thumbnail);
    }

    public VideoLink Link { get; private set; }

    /// <summary>Aplica uma versão nova do vídeo e avisa a interface.</summary>
    public void Update(VideoLink link)
    {
        if (link.Thumbnail != Link.Thumbnail) { Thumb = LoadThumb(link.Thumbnail); Raise(nameof(Thumb)); Raise(nameof(PlaceholderVisibility)); }
        Link = link;
        foreach (var p in new[] { nameof(Title), nameof(Source), nameof(Size), nameof(StatusText), nameof(StatusBrush),
                                  nameof(Progress), nameof(ProgressVisibility), nameof(IsOnTv), nameof(Added),
                                  nameof(Tracks), nameof(TracksVisibility) })
            Raise(p);
    }

    public string Title => Link.Title;
    public string Source => Link.Source;
    public ImageSource? Thumb { get; private set; }

    /// <summary>Faixas que vão para a TV: "Áudio: Inglês, Português · Legendas: Português, Inglês".</summary>
    public string Tracks
    {
        get
        {
            var parts = new List<string>();
            if (Link.Audio is { Count: > 1 } a) parts.Add("Áudio: " + string.Join(", ", a.Select(x => x.Name).Distinct()));
            if (Link.Subs is { Count: > 0 } s) parts.Add("Legendas: " + string.Join(", ", s.Select(x => x.Name).Distinct()));
            return string.Join(" · ", parts);
        }
    }
    public Visibility TracksVisibility => Tracks.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PlaceholderVisibility => Thumb == null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Tamanho do vídeo (o que ocupa na pen); "≈" enquanto é uma estimativa.</summary>
    public string Size => Link.SizeBytes <= 0 ? "" : (Link.SizeIsEstimate ? "≈ " : "") + FormatSize(Link.SizeBytes);

    public static string FormatSize(long b) =>
        b >= 1L << 30 ? $"{b / 1073741824.0:0.0} GB" : b >= 1 << 20 ? $"{b / 1048576.0:0} MB" : $"{Math.Max(1, b / 1024)} KB";

    public bool IsOnTv => Link.Status == LinkStatus.OnTv;

    public string StatusText => Link.Status switch
    {
        LinkStatus.Preparing => (Link.Convert ? "A converter no PC" : "A preparar no PC") + (Link.Progress > 0 ? $" · {Link.Progress:P0}" : "…"),
        LinkStatus.Ready when Link.Error != null => Link.Error,
        LinkStatus.Ready => Link.TvProgress > 0
            ? $"A enviar para a TV · {Link.TvProgress:P0}" + (Link.SizeBytes > 0 ? $" · {FormatSize((long)(Link.TvProgress * Link.SizeBytes))} de {FormatSize(Link.SizeBytes)}" : "")
            : "À espera da TV (abre a app mysamsung)",
        LinkStatus.OnTv => "No USB da TV",
        LinkStatus.Failed => Link.Error ?? "Falhou",
        _ => "",
    };

    public Brush StatusBrush => Link.Status switch
    {
        LinkStatus.OnTv => new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)),
        LinkStatus.Failed => new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x8A)),
        _ when Link.Error != null => new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x8A)),
        _ => new SolidColorBrush(Color.FromRgb(0x9A, 0xA3, 0xB8)),
    };

    /// <summary>Barra de progresso da etapa atual (preparar no PC → enviar para a TV).</summary>
    public double Progress => Link.Status == LinkStatus.Preparing ? Link.Progress : Link.TvProgress;
    public Visibility ProgressVisibility => Link.Status is LinkStatus.Preparing or LinkStatus.Ready ? Visibility.Visible : Visibility.Collapsed;

    public string Added
    {
        get
        {
            var d = DateTime.UtcNow - Link.AddedUtc;
            return d.TotalMinutes < 1 ? "agora" : d.TotalHours < 1 ? $"há {(int)d.TotalMinutes} min"
                 : d.TotalDays < 1 ? $"há {(int)d.TotalHours} h" : Link.AddedUtc.ToLocalTime().ToString("dd/MM/yyyy");
        }
    }

    internal static ImageSource? LoadThumb(string? thumb)
    {
        if (string.IsNullOrEmpty(thumb)) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.DecodePixelWidth = 480;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (thumb.StartsWith("data:", StringComparison.Ordinal))
                bmp.StreamSource = new MemoryStream(Convert.FromBase64String(thumb[(thumb.IndexOf(',') + 1)..]));
            else bmp.UriSource = new Uri(thumb);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? p = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}
