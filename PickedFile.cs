using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;

namespace MySamsungManager;

/// <summary>Um vídeo do PC escolhido no separador "Vídeos do PC", ainda por enviar (analisado em segundo plano).</summary>
public sealed class PickedFile : INotifyPropertyChanged
{
    public PickedFile(string path)
    {
        Path = path;
        FileBytes = new FileInfo(path).Length;
    }

    public string Path { get; }
    public long FileBytes { get; }
    public string Name => System.IO.Path.GetFileName(Path);

    /// <summary>O vídeo pronto a pôr na fila (depois de analisado); null enquanto analisa ou se falhou.</summary>
    public VideoLink? Link { get; private set; }
    public string? Error { get; private set; }
    public string? Plan { get; private set; }
    public bool Analyzing => Link == null && Error == null;

    /// <summary>O que vai ocupar na pen (exato quando vai tal como está; estimado se for convertido).</summary>
    public long Bytes => Link?.SizeBytes ?? FileBytes;

    public string Size => (Link?.SizeIsEstimate == true ? "≈ " : "") + LinkItem.FormatSize(Bytes);

    /// <summary>Aviso de espaço deste vídeo (ex.: "Não cabe: 8,4 GB, só há 5,1 GB livres na pen").</summary>
    public string? SpaceError { get; private set; }

    public void SetSpaceError(string? text)
    {
        if (text == SpaceError) return;
        SpaceError = text;
        Raise(nameof(Detail)); Raise(nameof(DetailBrush));
    }

    public string Detail => Error ?? SpaceError ?? (Analyzing ? "A analisar…" : Plan ?? "");

    public Brush DetailBrush => Error != null || SpaceError != null
        ? new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x8A))
        : new SolidColorBrush(Color.FromRgb(0x9A, 0xA3, 0xB8));

    public void SetResult(VideoLink? link, string? error, string? plan)
    {
        Link = link;
        Error = link == null ? error ?? "Não foi possível ler o vídeo." : null;
        Plan = plan;
        foreach (var p in new[] { nameof(Link), nameof(Error), nameof(Analyzing), nameof(Bytes), nameof(Size), nameof(Detail), nameof(DetailBrush) })
            Raise(p);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? p = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
}
