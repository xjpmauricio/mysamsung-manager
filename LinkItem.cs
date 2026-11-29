using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MySamsungManager;

/// <summary>Um tile na app do PC (o mesmo conteúdo que a TV mostra).</summary>
public sealed class LinkItem
{
    public LinkItem(VideoLink link)
    {
        Link = link;
        if (!string.IsNullOrEmpty(link.Thumbnail) && Uri.TryCreate(link.Thumbnail, UriKind.Absolute, out var u))
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = u;
                bmp.DecodePixelWidth = 480;
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit(); // descarrega em segundo plano
                Thumb = bmp;
            }
            catch { }
        }
    }

    public VideoLink Link { get; }
    public string Title => Link.Title;
    public string Source => Link.Source;
    public ImageSource? Thumb { get; }
    public Visibility PlaceholderVisibility => Thumb == null ? Visibility.Visible : Visibility.Collapsed;

    public string Badge => Link.Kind switch { LinkKind.YouTube => "YouTube", LinkKind.Video => "Vídeo", _ => "Web" };
    public string BadgeIcon => Link.Kind switch { LinkKind.YouTube => "", LinkKind.Video => "", _ => "" };

    /// <summary>Como é visto na TV (a mesma frase do tile da TV).</summary>
    public string TvHint => Link.Kind == LinkKind.Web ? "TV: browser"
        : Link.Convert ? "TV: convertido no PC" : "TV: leitor da app";

    public string Added
    {
        get
        {
            var d = DateTime.UtcNow - Link.AddedUtc;
            return d.TotalMinutes < 1 ? "agora" : d.TotalHours < 1 ? $"há {(int)d.TotalMinutes} min"
                 : d.TotalDays < 1 ? $"há {(int)d.TotalHours} h" : Link.AddedUtc.ToLocalTime().ToString("dd/MM/yyyy");
        }
    }
}
