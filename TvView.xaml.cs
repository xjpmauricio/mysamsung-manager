using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace MySamsungManager;

/// <summary>
/// Separador "Como na TV": o ecrã da app mysamsung da TV, para o rato. Mostra o que a TV mostra (pastas da pen
/// ligada, playlists, vídeos do PC e da pasta Movies) e muda-o pelas mesmas regras da TV (app.js):
/// pastas com PIN só mostram o nome e pedem o PIN sempre que se entra; playlists só aparecem no sítio onde foram
/// criadas; tudo o que se muda aqui vai para a TV como "ops" (TvLibrary) e fica na pen.
/// Diferenças da TV: rato em vez do comando, e uma barra com o que está a dar na TV (pausa / parar).
/// </summary>
public partial class TvView : UserControl
{
    private TvLibrary _lib = null!;
    private LinkStore _store = null!;
    private SubtitleUploads _subs = null!;
    private ManagerServer _server = null!;
    private Action<string, int> _toast = (_, _) => { };
    private Func<bool> _tvOpen = () => false;
    private Func<Task> _openTvApp = () => Task.CompletedTask;

    private string? _openFolder;                       // pasta aberta (com PIN: só até sair dela)
    private readonly HashSet<string> _selected = [];
    private readonly Dictionary<string, (int N, DateTime Until)> _pinFails = [];
    private readonly Dictionary<string, (string? Src, ImageSource? Img)> _thumbs = [];
    private TvLibrary.LibView _view = new([], [], [], []);
    private List<Item> _videosHere = [];

    public TvView() => InitializeComponent();

    public void Init(TvLibrary lib, LinkStore store, ManagerServer server, SubtitleUploads subs, Action<string, int> toast, Func<bool> tvOpen, Func<Task> openTvApp)
    {
        _lib = lib; _store = store; _server = server; _subs = subs; _toast = toast; _tvOpen = tvOpen; _openTvApp = openTvApp;
        _subs.Changed += u => Dispatcher.BeginInvoke(() => OnSubsChanged(u));
        foreach (var (code, name) in SubsLangs) SubsLang.Items.Add(new ComboBoxItem { Content = name, Tag = code });
        BuildKeypad();
        Refresh();
    }

    // ================= dados =================

    /// <summary>Um vídeo como a TV o mostra (o estado vem da TV; vídeos que a TV ainda não conhece vêm da lista do PC).</summary>
    private sealed record Item(string Id, string Title, string Source, long Size, int Dur, string State, string Cls, bool Ok, bool Disk, string? ThumbData, string? File = null, List<string>? Subs = null, List<string>? SubLangs = null, List<string>? EmbSubs = null);

    private List<Item> AllItems()
    {
        var links = _store.All.ToDictionary(l => l.Id);
        var list = new List<Item>();
        var seen = new HashSet<string>();
        // filme do disco que veio do PC (passou para a pasta Movies): a imagem e a duração do link servem até haver as do disco
        var fromLink = (_view.Moved ?? []).GroupBy(x => x.Value).ToDictionary(g => g.Key, g => g.First().Key);
        foreach (var t in _view.Items)
        {
            links.TryGetValue(fromLink.TryGetValue(t.Id, out var lid) ? lid : t.Id, out var l);
            list.Add(new Item(t.Id, t.Title, t.Source, t.Size, t.Dur > 0 ? t.Dur : (int)(l?.DurationSec ?? 0), t.State, t.Cls, t.Ok, t.Disk,
                               // filme do disco: a imagem que o PC fez (DiskThumbs)
                               t.Disk ? (DiskThumbs.Has(t.Id) ? DiskThumbs.FileFor(t.Id) : l?.Thumbnail) : l?.Thumbnail, t.File, t.Subs,
                               t.SubLangs ?? l?.Subs?.Select(s => s.Lang ?? "").ToList(), t.EmbSubs));
            seen.Add(t.Id);
        }
        // a TV ainda não os conhece (app fechada): como o PC os vê. Os que a TV já passou para a pasta Movies aparecem
        // só como o filme do disco (sem o cartão do link repetido)
        var moved = _view.Moved ?? [];
        foreach (var l in _store.All.Where(l => !seen.Contains(l.Id) && !moved.ContainsKey(l.Id)).Reverse())
        {
            var li = new LinkItem(l);
            list.Insert(0, new Item(l.Id, l.Title, l.Source, l.SizeBytes, (int)l.DurationSec, li.StatusText,
                l.Status == LinkStatus.OnTv ? "ok" : l.Status == LinkStatus.Failed ? "err" : "", l.Status == LinkStatus.OnTv, false, l.Thumbnail));
        }
        return list;
    }

    private TvFolder? FolderById(string? id) => id == null ? null : _view.Folders.FirstOrDefault(f => f.Id == id);
    private string? FolderIdOf(string vid) => _view.FolderOf.TryGetValue(vid, out var f) && FolderById(f) != null ? f : null;
    private static bool IsLocked(TvFolder? f) => f?.Pin != null;
    private List<TvPlaylist> PlaylistsHere() => _view.Playlists.Where(p => p.Folder == _openFolder).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    private List<Item> PlVideos(TvPlaylist p, List<Item> all) => p.Ids.Select(id => all.FirstOrDefault(x => x.Id == id)).OfType<Item>().ToList();

    // ================= desenhar =================

    public void Refresh()
    {
        if (_lib == null) return;
        _view = _lib.View();
        if (_openFolder != null && FolderById(_openFolder) == null) { _openFolder = null; _selected.Clear(); }
        var all = AllItems();
        _videosHere = all.Where(x => FolderIdOf(x.Id) == _openFolder).ToList();
        _selected.RemoveWhere(id => !_videosHere.Any(x => x.Id == id));

        TilesPanel.Children.Clear();
        if (_openFolder == null)
            foreach (var f in _view.Folders.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
                TilesPanel.Children.Add(FolderTile(f, all));
        foreach (var p in PlaylistsHere()) TilesPanel.Children.Add(PlaylistTile(p, all));
        foreach (var v in _videosHere) TilesPanel.Children.Add(VideoTile(v));

        var folder = FolderById(_openFolder);
        SubtitleText.Text = folder != null ? "Pasta · " + folder.Name : "Vídeos no armazenamento USB da TV";
        bool empty = TilesPanel.Children.Count == 0;
        EmptyPanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = folder != null ? "Esta pasta está vazia" : "Ainda não há vídeos";
        EmptyText.Text = folder != null
            ? "No início, seleciona vídeos (☐ no cartão) e escolhe Mover para pasta."
            : "Envia vídeos no separador Enviar, ou liga à TV um disco com os filmes numa pasta Movies.";

        // pasta aberta: espaço que ocupa e duração total
        if (folder != null)
        {
            Crumb.Visibility = Visibility.Visible;
            CrumbIcon.Text = IsLocked(folder) ? "" : "";
            CrumbName.Text = folder.Name;
            long bytes = _videosHere.Sum(x => x.Size);
            int secs = _videosHere.Sum(x => Math.Max(0, x.Dur)), unknown = _videosHere.Count(x => x.Dur <= 0);
            var info = _videosHere.Count == 1 ? "1 vídeo" : $"{_videosHere.Count} vídeos";
            if (_videosHere.Count > 0)
                info += " · " + (bytes > 0 ? LinkItem.FormatSize(bytes) : "0 MB") + " · " + (secs > 0 ? FmtLong(secs) : "—") +
                        (unknown > 0 && secs > 0 ? $" (sem a duração de {unknown})" : "");
            CrumbInfo.Text = info;
        }
        else Crumb.Visibility = Visibility.Collapsed;

        BuildBar();
        UpdateSync(all);
    }

    private static string FmtLong(int sec)
    {
        int m = (int)Math.Round(sec / 60.0), h = m / 60;
        return h > 0 ? $"{h} h {m % 60:00} min" : $"{m} min";
    }

    /// <summary>De 2 em 2 s: estado da ligação e o que está a dar (sem redesenhar os cartões).</summary>
    public void Tick() { if (_lib != null) UpdateSync(AllItems()); }

    private void UpdateSync(List<Item> all)
    {
        int pending = _lib.PendingCount;
        // a TV só manda o estado quando algo muda: com a app a consultar o PC, o último que mandou nesta sessão é o atual
        bool open = _tvOpen(), fresh = _lib.ReceivedUtc != default;
        if (open && fresh)
        {
            SyncDot.Fill = new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E));
            SyncText.Text = pending > 0 ? $"A enviar {pending} {(pending == 1 ? "alteração" : "alterações")} para a TV…" : "Sincronizado com a TV";
        }
        else if (_lib.State != null)
        {
            SyncDot.Fill = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
            SyncText.Text = pending > 0
                ? $"App da TV fechada · {pending} {(pending == 1 ? "alteração espera" : "alterações esperam")} por ela"
                : "App da TV fechada · última cópia";
        }
        else
        {
            SyncDot.Fill = (Brush)FindResource("MutedBrush");
            SyncText.Text = "Abre a app mysamsung na TV para sincronizar";
        }

    }

    // ---------- barra de ações (as mesmas da TV) ----------

    private void BuildBar()
    {
        BarPanel.Children.Clear();
        if (_openFolder != null)
        {
            BarPanel.Children.Add(Pill("", "Voltar", LeaveFolder));
            BarPanel.Children.Add(Pill("", "Opções da pasta", FolderOptions));
        }
        else BarPanel.Children.Add(Pill("", "Nova pasta", () => NewFolder(null)));
        BarPanel.Children.Add(Pill("", "Nova playlist", NewPlaylist));
        if (_videosHere.Count > 0)
        {
            bool all = _videosHere.All(x => _selected.Contains(x.Id));
            BarPanel.Children.Add(all ? Pill("", "Retirar seleção", SelectAll) : Pill("", "Selecionar todos", SelectAll));
        }
        int n = _selected.Count;
        if (n > 0)
        {
            BarPanel.Children.Add(Pill("", $"Reproduzir em loop ({n})", PlaySelection, primary: true));
            if (PlaylistsHere().Count > 0) BarPanel.Children.Add(Pill("", "Juntar a playlist", AddSelectionToPlaylist));
            BarPanel.Children.Add(Pill("", "Mover para pasta", AskMove));
        }
    }

    private Border Pill(string glyph, string text, Action click, bool primary = false)
    {
        var b = new Border
        {
            CornerRadius = new CornerRadius(20), Padding = new Thickness(14, 8, 18, 8), Margin = new Thickness(0, 0, 10, 8),
            Background = primary ? (Brush)FindResource("AccentBrush") : (Brush)FindResource("Surface2Brush"),
            BorderBrush = primary ? Brushes.Transparent : (Brush)FindResource("LineBrush"), BorderThickness = new Thickness(1.5), Cursor = Cursors.Hand,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14, VerticalAlignment = VerticalAlignment.Center,
                                    Foreground = primary ? Brushes.White : Hex("#B0B7C6") },
                    new TextBlock { Text = text, Margin = new Thickness(9, 0, 0, 0), FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                },
            },
        };
        Hover(b, primary ? Brushes.Transparent : (Brush)FindResource("LineBrush"), Brushes.White);
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
        return b;
    }

    // ---------- cartões ----------

    private static SolidColorBrush Hex(string h) => (SolidColorBrush)new BrushConverter().ConvertFromString(h)!;
    private static void Hover(Border b, Brush normal, Brush over)
    {
        b.MouseEnter += (_, _) => b.BorderBrush = over;
        b.MouseLeave += (_, _) => b.BorderBrush = normal;
    }

    private Border Card(Brush border, out StackPanel body)
    {
        body = new StackPanel();
        var card = new Border
        {
            Width = 226, Margin = new Thickness(0, 0, 16, 16), CornerRadius = new CornerRadius(14), Background = Hex("#131722"),
            BorderBrush = border, BorderThickness = new Thickness(2), Cursor = Cursors.Hand, Child = body,
        };
        Hover(card, border, Hex("#7C5CFF"));
        return card;
    }

    private Grid Thumb(Brush bg)
    {
        var g = new Grid { Height = 127 };
        g.Children.Add(new Border { CornerRadius = new CornerRadius(12, 12, 0, 0), Background = bg });
        return g;
    }

    private static LinearGradientBrush Grad(string a, string b) =>
        new(((SolidColorBrush)new BrushConverter().ConvertFromString(a)!).Color, ((SolidColorBrush)new BrushConverter().ConvertFromString(b)!).Color, 45);

    private TextBlock Glyph(string g, double size, Brush fg) => new()
    {
        Text = g, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = size, Foreground = fg,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    private StackPanel Info(string title, string source, string state, Brush stateBrush, string hint, params UIElement[] acts)
    {
        var info = new StackPanel { Margin = new Thickness(13, 10, 13, 11) };
        info.Children.Add(new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Height = 38,
                                          TextTrimming = TextTrimming.CharacterEllipsis, LineHeight = 19 });
        info.Children.Add(new TextBlock { Text = source, FontSize = 11.5, Foreground = Hex("#8A93A6"), Margin = new Thickness(0, 4, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        info.Children.Add(new TextBlock { Text = state.Length > 0 ? state : " ", FontSize = 11.5, Foreground = stateBrush, Margin = new Thickness(0, 4, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        var row = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        row.Children.Add(new TextBlock { Text = hint, FontSize = 11.5, Foreground = Hex("#9AA3B8"), VerticalAlignment = VerticalAlignment.Center });
        var ap = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var a in acts) ap.Children.Add(a);
        row.Children.Add(ap);
        info.Children.Add(row);
        return info;
    }

    /// <summary>Botão pequeno de um cartão (selecionar, remover da pasta, apagar).</summary>
    private Border Chip(string glyph, string tip, Action click, Brush? hoverBrush = null, bool on = false, SolidColorBrush? tint = null)
    {
        var normal = on ? Hex("#8000C2FF") : tint != null ? new SolidColorBrush(Color.FromArgb(0x55, tint.Color.R, tint.Color.G, tint.Color.B)) : (Brush)FindResource("LineBrush");
        var b = new Border
        {
            Width = 32, Height = 32, Margin = new Thickness(6, 0, 0, 0), CornerRadius = new CornerRadius(9), Background = Hex("#1B2030"),
            BorderBrush = normal, BorderThickness = new Thickness(1.5), ToolTip = tip, Cursor = Cursors.Hand,
            Child = Glyph(glyph, 13, on ? Hex("#00C2FF") : tint != null ? new SolidColorBrush(Color.FromArgb(0xCC, tint.Color.R, tint.Color.G, tint.Color.B)) : Hex("#8A93A6")),
        };
        Hover(b, normal, hoverBrush ?? Hex("#7C5CFF"));
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; click(); };
        return b;
    }

    private UIElement FolderTile(TvFolder f, List<Item> all)
    {
        bool locked = IsLocked(f);
        var card = Card((Brush)FindResource("LineBrush"), out var body);
        var th = Thumb(Grad("#252046", "#10283D"));
        th.Children.Add(Glyph("", 52, Hex("#7C9CFF")));
        body.Children.Add(th);
        // pasta com PIN: igual às outras (sem cadeado nem aviso), mas sem nada sobre os vídeos que tem
        int n = locked ? 0 : all.Count(x => FolderIdOf(x.Id) == f.Id);
        body.Children.Add(Info(f.Name, "Pasta", locked ? "" : n == 1 ? "1 vídeo" : $"{n} vídeos",
                               Hex("#9AA3B8"), "Clicar para abrir", Chip("", "Apagar pasta", () => AskDeleteFolder(f), Hex("#EF4444"))));
        card.MouseLeftButtonUp += (_, _) => EnterFolder(f);
        return card;
    }

    private UIElement PlaylistTile(TvPlaylist p, List<Item> all)
    {
        var card = Card((Brush)FindResource("LineBrush"), out var body);
        var th = Thumb(Grad("#12304A", "#2A1E4F"));
        th.Children.Add(Glyph("", 48, Hex("#00C2FF")));
        body.Children.Add(th);
        var v = PlVideos(p, all);
        int secs = v.Sum(x => Math.Max(0, x.Dur));
        body.Children.Add(Info(p.Name, "Playlist", (v.Count == 1 ? "1 vídeo" : $"{v.Count} vídeos") + (secs > 0 ? " · " + FmtLong(secs) : ""),
                               Hex("#9AA3B8"), "Clicar: opções", Chip("", "Apagar playlist", () => AskDeletePlaylist(p), Hex("#EF4444"))));
        card.MouseLeftButtonUp += (_, _) => PlaylistMenu(p);
        return card;
    }

    private UIElement VideoTile(Item v)
    {
        bool on = _selected.Contains(v.Id);
        var card = Card(on ? Hex("#00C2FF") : (Brush)FindResource("LineBrush"), out var body);
        var th = Thumb(Grad("#2A2255", "#0F3550"));
        var img = ThumbOf(v);
        if (img != null) th.Children.Add(new Border { CornerRadius = new CornerRadius(12, 12, 0, 0), Background = new ImageBrush(img) { Stretch = Stretch.UniformToFill } });
        else th.Children.Add(new TextBlock { Text = "▶", FontSize = 26, Foreground = Hex("#73FFFFFF"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
        if (v.Size > 0)
            th.Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8), Padding = new Thickness(7, 2, 7, 2),
                CornerRadius = new CornerRadius(7), Background = Hex("#D10B0D12"),
                Child = new TextBlock { Text = LinkItem.FormatSize(v.Size), FontSize = 11, FontWeight = FontWeights.SemiBold },
            });
        if (SubsLabel(v) is { } cc)
            th.Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8), Padding = new Thickness(7, 1, 7, 2),
                CornerRadius = new CornerRadius(6), Background = Hex("#D10B0D12"), BorderBrush = Hex("#8C00C2FF"), BorderThickness = new Thickness(1.2),
                ToolTip = "Tem legendas" + (v.Subs is { Count: > 0 } s ? ": " + string.Join(", ", s) : ""),
                Child = new TextBlock { Text = cc, FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = Hex("#7FE0FF") },
            });
        if (v.Dur > 0)
            th.Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8), Padding = new Thickness(7, 1, 7, 2),
                CornerRadius = new CornerRadius(6), Background = Hex("#D10B0D12"),
                Child = new TextBlock { Text = FmtClock(v.Dur), FontSize = 11, FontWeight = FontWeights.SemiBold },
            });
        if (v.Ok)
            th.Children.Add(new Border
            {
                Width = 40, Height = 40, CornerRadius = new CornerRadius(20), Background = (Brush)FindResource("AccentBrush"), Opacity = 0.9,
                Child = new TextBlock { Text = "▶", Foreground = Brushes.White, FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 0, 0) },
            });
        if (on)
            th.Children.Add(new Border
            {
                Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Background = (Brush)FindResource("AccentBrush"),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8),
                Child = Glyph("", 13, Brushes.White),
            });
        body.Children.Add(th);
        var stateBrush = v.Cls == "ok" ? Hex("#22C55E") : v.Cls == "err" ? Hex("#FF8A8A") : Hex("#9AA3B8");
        var acts = new List<UIElement> { Chip(on ? "" : "", on ? "Tirar da seleção" : "Selecionar", () => ToggleSel(v.Id), Hex("#00C2FF"), on) };
        if (v.Disk && !string.IsNullOrEmpty(v.File))
            acts.Add(Chip("", "Copiar o nome do ficheiro (para procurar legendas)", () => CopyFileName(v)));
        if (v.Disk)
        {
            // já tem legendas (.srt ao lado ou embutidas): o ícone fica num verde discreto; envia-se sempre outro .srt
            bool srt = v.Subs is { Count: > 0 }, emb = v.EmbSubs is { Count: > 0 };
            var tip = new List<string>();
            if (emb) tip.Add("Legendas embutidas no ficheiro: " + EmbText(v));
            if (srt) tip.Add("Legendas .srt: " + string.Join(", ", v.Subs!));
            tip.Add(srt || emb ? "Clicar: enviar outras (.srt) do PC" : "Enviar legendas (.srt) do PC");
            acts.Add(Chip("\uE7F0", string.Join("\n", tip), () => OpenSubs(v), tint: srt || emb ? Hex("#22C55E") : null));
        }
        if (_openFolder != null) acts.Add(Chip("", "Remover da pasta (volta para o início)", () => RemoveFromFolder(v), Hex("#FACC15")));
        acts.Add(Chip("", "Apagar", () => AskDeleteVideo(v), Hex("#EF4444")));
        body.Children.Add(Info(v.Title, v.Source, v.State, stateBrush, "", [.. acts]));
        card.MouseLeftButtonUp += (_, _) => _ = PlayOnTv(v);
        return card;
    }

    /// <summary>Duração no canto da imagem: "1:48:53", "11:45".</summary>
    private static string FmtClock(int secs)
    {
        var t = TimeSpan.FromSeconds(secs);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    private static string EmbText(Item v)
    {
        var ls = (v.EmbSubs ?? []).Select(c => c.Length > 0 ? Languages.Name(c) : "língua desconhecida").Distinct().ToList();
        return ls.Count == 1 ? ls[0] : $"{ls.Count} faixas: " + string.Join(", ", ls);
    }

    /// <summary>"CC PT · EN" (as línguas das legendas que o vídeo tem), ou null sem legendas.</summary>
    private static string? SubsLabel(Item v)
    {
        if (v.SubLangs is not { Count: > 0 } ls) return null;
        var named = ls.Where(c => c.Length > 0).Select(c => c[..Math.Min(2, c.Length)].ToUpperInvariant()).Distinct().ToList();
        return named.Count == 0 ? "CC" : "CC " + string.Join(" · ", named.Take(3)) + (named.Count > 3 ? $" +{named.Count - 3}" : "");
    }

    private ImageSource? ThumbOf(Item v)
    {
        if (string.IsNullOrEmpty(v.ThumbData)) return null;
        if (_thumbs.TryGetValue(v.Id, out var c) && c.Src == v.ThumbData) return c.Img;
        var img = LinkItem.LoadThumb(v.ThumbData);
        _thumbs[v.Id] = (v.ThumbData, img);
        return img;
    }

    // ================= ações =================

    private void Toast(string t, int s = 4) => _toast(t, s);

    private async Task EnsureTvApp()
    {
        if (_tvOpen()) return;
        Toast("A app da TV está fechada: vou abri-la (as mudanças ficam à espera e são aplicadas quando abrir).", 6);
        await _openTvApp();
    }

    private async Task PlayOnTv(Item v)
    {
        if (!v.Ok) { Toast("Este vídeo ainda não está pronto na TV (" + v.State + ")."); return; }
        _server.RequestPlay(v.Id);
        Toast("A abrir na TV: " + (IsLocked(FolderById(FolderIdOf(v.Id))) ? "vídeo" : v.Title));
        await EnsureTvApp();
    }

    private void ToggleSel(string id) { if (!_selected.Remove(id)) _selected.Add(id); Refresh(); }

    private void SelectAll()
    {
        if (_videosHere.All(x => _selected.Contains(x.Id))) _selected.Clear();
        else foreach (var v in _videosHere) _selected.Add(v.Id);
        Refresh();
    }

    private List<string> SelectedIds() => _videosHere.Where(x => _selected.Contains(x.Id)).Select(x => x.Id).ToList();

    private void EnterFolder(TvFolder f)
    {
        void Go() { _openFolder = f.Id; _selected.Clear(); Refresh(); }
        if (IsLocked(f)) VerifyPin(f, Go); else Go();
    }

    private void LeaveFolder() { _openFolder = null; _selected.Clear(); Refresh(); }

    /// <summary>Sair do separador / minimizar: uma pasta com PIN volta a ficar trancada.</summary>
    public void LockFolder()
    {
        if (_openFolder == null || !IsLocked(FolderById(_openFolder))) return;
        CloseOverlay();
        LeaveFolder();
    }

    private void RemoveFromFolder(Item v)
    {
        _selected.Remove(v.Id);
        _lib.Enqueue(new TvOp(0, "move", Ids: [v.Id], Folder: null));
        Toast((IsLocked(FolderById(_openFolder)) ? "Vídeo" : "«" + v.Title + "»") + " removido da pasta — está no início.");
    }

    private void AskDeleteVideo(Item v)
    {
        bool pc = _store.Get(v.Id) != null;
        Confirm("Apagar este vídeo?", v.Disk
                ? v.Title + " — o ficheiro é apagado do disco USB da TV (pasta Movies), com as legendas dele. Não dá para desfazer."
                : v.Title + " — sai do PC e do USB da TV.", "Apagar", () =>
        {
            _selected.Remove(v.Id);
            if (pc)
            {
                _store.Remove(v.Id);                             // a TV apaga-o da pen na próxima consulta
                if (_view.FolderOf.ContainsKey(v.Id)) _lib.Enqueue(new TvOp(0, "move", Ids: [v.Id], Folder: null)); // sai da pasta
            }
            else _lib.Enqueue(new TvOp(0, "delete", Vid: v.Id)); // filme da pasta Movies: a TV apaga-o do disco
            Toast("Apagado: " + v.Title);
        });
    }

    // ---------- pastas ----------

    private void NewFolder(Action<string>? after)
    {
        int n = _view.Folders.Count + 1;
        while (_view.Folders.Any(f => f.Name == $"Pasta {n}")) n++;
        AskName("Nova pasta", $"Pasta {n}", "Nome da pasta", name =>
        {
            var id = TvLibrary.NewFolderId();
            void Add(string? pin)
            {
                _lib.Enqueue(new TvOp(0, "create", Id: id, Name: name, Pin: pin));
                Toast("Pasta criada: " + name + (pin != null ? " (com PIN)" : ""));
                after?.Invoke(id);
            }
            void Ask() => ShowMenu($"Proteger «{name}» com PIN?", "Com PIN, a pasta só mostra o nome e pede o PIN de 4 dígitos sempre que se entra.",
            [
                new("Definir PIN de 4 dígitos", () => SetNewPin(id, name, Add, Ask)),
                new("Sem PIN", () => Add(null)),
                new("Cancelar"),
            ]);
            Ask();
        });
    }

    private void FolderOptions()
    {
        var f = FolderById(_openFolder);
        if (f == null) return;
        var o = new List<MenuItemDef>
        {
            new("Mudar o nome", () => AskName("Mudar o nome", f.Name, "Nome da pasta", name => _lib.Enqueue(new TvOp(0, "rename", Id: f.Id, Name: name)))),
        };
        if (f.Pin != null)
        {
            o.Add(new("Alterar o PIN", () => VerifyPin(f, () => SetNewPin(f.Id, f.Name, h => { _lib.Enqueue(new TvOp(0, "pin", Id: f.Id, Pin: h)); Toast("PIN alterado."); }))));
            o.Add(new("Remover o PIN", () => VerifyPin(f, () => { _lib.Enqueue(new TvOp(0, "pin", Id: f.Id, Pin: null)); Toast("A pasta deixou de ter PIN."); })));
        }
        else o.Add(new("Definir PIN de 4 dígitos", () => SetNewPin(f.Id, f.Name, h =>
        {
            _lib.Enqueue(new TvOp(0, "pin", Id: f.Id, Pin: h));
            Toast("PIN definido. Vai ser pedido sempre que se entrar na pasta.");
        })));
        o.Add(new("Apagar a pasta", () => AskDeleteFolder(f), Danger: true));
        o.Add(new("Cancelar"));
        ShowMenu(f.Name, IsLocked(f) ? "Pasta protegida com PIN" : "Pasta sem PIN", o);
    }

    private void AskDeleteFolder(TvFolder f)
    {
        void Ask() => Confirm("Apagar a pasta?", $"«{f.Name}» — os vídeos não são apagados: voltam para o início.", "Apagar pasta", () =>
        {
            _lib.Enqueue(new TvOp(0, "delfolder", Id: f.Id));
            if (_openFolder == f.Id) LeaveFolder();
            Toast("Pasta apagada: " + f.Name);
        });
        if (IsLocked(f)) VerifyPin(f, Ask); else Ask();
    }

    private void AskMove()
    {
        var ids = SelectedIds();
        if (ids.Count == 0) return;
        void MoveTo(string? fid)
        {
            _lib.Enqueue(new TvOp(0, "move", Ids: ids, Folder: fid));
            _selected.Clear();
            var f = FolderById(fid) ?? (fid != null ? _lib.Folder(fid) : null);
            Toast((ids.Count == 1 ? "1 vídeo movido" : $"{ids.Count} vídeos movidos") + " para " + (f != null ? $"«{f.Name}»" : "o início"));
        }
        var o = new List<MenuItemDef>();
        if (_openFolder != null) o.Add(new("Início (sem pasta)", () => MoveTo(null)));
        foreach (var f in _view.Folders.Where(f => f.Id != _openFolder).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
            o.Add(new(f.Name + (IsLocked(f) ? "  (com PIN)" : ""), () => MoveTo(f.Id)));
        o.Add(new("+ Nova pasta…", () => NewFolder(MoveTo)));
        o.Add(new("Cancelar"));
        ShowMenu(ids.Count == 1 ? "Mover 1 vídeo para…" : $"Mover {ids.Count} vídeos para…", "", o);
    }

    // ---------- playlists ----------

    private string NextPlaylistName()
    {
        int n = 1;
        while (_view.Playlists.Any(p => p.Folder == _openFolder && p.Name == $"Playlist {n}")) n++;
        return $"Playlist {n}";
    }

    /// <summary>"Reproduzir em loop" com vídeos selecionados: cria "Playlist N" com eles e a TV começa a dá-la.</summary>
    private async void PlaySelection()
    {
        var ids = SelectedIds();
        if (ids.Count == 0) return;
        var id = TvLibrary.NewFolderId();
        var name = NextPlaylistName();
        _lib.Enqueue(new TvOp(0, "plcreate", Id: id, Name: name, Folder: _openFolder, Ids: ids));
        _lib.Enqueue(new TvOp(0, "plplay", Id: id));
        _selected.Clear();
        Refresh();
        Toast($"Criada a «{name}» — a TV começa a dá-la em loop. Muda-lhe o nome nas opções da playlist.", 6);
        await EnsureTvApp();
    }

    private void NewPlaylist() => AskName("Nova playlist", NextPlaylistName(), "Nome da playlist", name =>
    {
        var id = TvLibrary.NewFolderId();
        var ids = SelectedIds();
        _lib.Enqueue(new TvOp(0, "plcreate", Id: id, Name: name, Folder: _openFolder, Ids: ids));
        _selected.Clear();
        Refresh();
        if (_lib.Playlist(id) is TvPlaylist p) EditPlaylist(p, true);
    });

    private void AddSelectionToPlaylist()
    {
        var ids = SelectedIds();
        var all = AllItems();
        var o = PlaylistsHere().Select(p => new MenuItemDef($"{p.Name}  ({PlVideos(p, all).Count})", () =>
        {
            _lib.Enqueue(new TvOp(0, "plset", Id: p.Id, Ids: [.. p.Ids, .. ids.Where(x => !p.Ids.Contains(x))]));
            _selected.Clear();
            Toast((ids.Count == 1 ? "1 vídeo juntado" : $"{ids.Count} vídeos juntados") + $" a «{p.Name}»");
        })).ToList();
        o.Add(new("+ Nova playlist com estes", () => AskName("Nova playlist", NextPlaylistName(), "Nome da playlist", name =>
        {
            _lib.Enqueue(new TvOp(0, "plcreate", Id: TvLibrary.NewFolderId(), Name: name, Folder: _openFolder, Ids: ids));
            _selected.Clear();
            Toast("Playlist criada: " + name);
        })));
        o.Add(new("Cancelar"));
        ShowMenu(ids.Count == 1 ? "Juntar 1 vídeo a…" : $"Juntar {ids.Count} vídeos a…", "", o);
    }

    private void PlaylistMenu(TvPlaylist p)
    {
        int n = PlVideos(p, AllItems()).Count;
        ShowMenu(p.Name, (n == 1 ? "1 vídeo" : $"{n} vídeos") + " · em loop: depois do último volta ao primeiro",
        [
            new("▶  Reproduzir em loop na TV", async () =>
            {
                if (n == 0) { Toast($"A playlist «{p.Name}» está vazia."); return; }
                _lib.Enqueue(new TvOp(0, "plplay", Id: p.Id));
                Toast($"A TV vai dar «{p.Name}» em loop.");
                await EnsureTvApp();
            }),
            new("Escolher os vídeos", () => EditPlaylist(p, false)),
            new("Mudar o nome", () => AskName("Mudar o nome", p.Name, "Nome da playlist", name => _lib.Enqueue(new TvOp(0, "plrename", Id: p.Id, Name: name)))),
            new("Apagar a playlist", () => AskDeletePlaylist(p), Danger: true),
            new("Cancelar"),
        ]);
    }

    /// <summary>Escolher os vídeos de uma playlist: lista de ☐/☑ com os vídeos do sítio dela.</summary>
    private void EditPlaylist(TvPlaylist p, bool isNew)
    {
        var vids = AllItems().Where(x => FolderIdOf(x.Id) == p.Folder).ToList();
        var on = p.Ids.ToHashSet();
        var items = new List<MenuItemDef>
        {
            new("✔  Concluído", () =>
            {
                var ids = p.Ids.Where(on.Contains).ToList();
                ids.AddRange(vids.Where(v => on.Contains(v.Id) && !ids.Contains(v.Id)).Select(v => v.Id));
                _lib.Enqueue(new TvOp(0, "plset", Id: p.Id, Ids: ids));
                Toast($"«{p.Name}»: " + (ids.Count == 1 ? "1 vídeo" : $"{ids.Count} vídeos"));
            }),
        };
        foreach (var v in vids)
            items.Add(new("", () => { if (!on.Remove(v.Id)) on.Add(v.Id); }, Stay: true, Label: () => (on.Contains(v.Id) ? "☑  " : "☐  ") + v.Title));
        ShowMenu(isNew ? $"Vídeos da «{p.Name}»" : "Escolher os vídeos", vids.Count > 0 ? "Clica para marcar ou desmarcar · Concluído guarda" : "Ainda não há vídeos aqui.", items);
    }

    private void AskDeletePlaylist(TvPlaylist p) =>
        Confirm("Apagar a playlist?", $"«{p.Name}» — os vídeos não são apagados.", "Apagar playlist", () =>
        {
            _lib.Enqueue(new TvOp(0, "pldelete", Id: p.Id));
            Toast("Playlist apagada: " + p.Name);
        });

    // ---------- o que está a dar (para o leitor do PC) ----------

    /// <summary>
    /// Título e imagem do vídeo que a TV está a dar. De uma pasta com PIN, o título só aparece com a pasta aberta aqui
    /// (e a imagem nunca) — como os cartões.
    /// </summary>
    public (string Title, ImageSource? Thumb) PlayerLook(string id, string tvTitle)
    {
        if (_lib == null) return (tvTitle, null);
        var fid = FolderIdOf(id);
        bool hidden = IsLocked(FolderById(fid)) && fid != _openFolder;
        if (hidden) return ("Vídeo de uma pasta protegida", null);
        var it = AllItems().FirstOrDefault(x => x.Id == id);
        return (string.IsNullOrWhiteSpace(tvTitle) ? it?.Title ?? "Um vídeo" : tvTitle, it == null ? null : ThumbOf(it));
    }

    // ================= janelas (como as da TV) =================

    private void ShowCard(Border card)
    {
        foreach (var c in new[] { PinCard, MenuCard, NameCard, ConfirmCard, SubsCard }) c.Visibility = c == card ? Visibility.Visible : Visibility.Collapsed;
        Overlay.Visibility = Visibility.Visible;
    }

    private void CloseOverlay()
    {
        Overlay.Visibility = Visibility.Collapsed;
        _pin = null; _menuItems = null; _nameOk = null; _confirm = null; _subsFor = null; _subsToken = null;
    }

    private void Overlay_MouseDown(object sender, MouseButtonEventArgs e)
    {
        var p = _pin;
        CloseOverlay(); // clicar fora = cancelar
        p?.Cancel?.Invoke();
    }

    private void Card_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void Root_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Overlay.Visibility != Visibility.Visible) return;
        if (e.Key == Key.Escape) { var p = _pin; CloseOverlay(); p?.Cancel?.Invoke(); e.Handled = true; return; }
        if (_pin == null) return;
        int d = e.Key is >= Key.D0 and <= Key.D9 ? e.Key - Key.D0 : e.Key is >= Key.NumPad0 and <= Key.NumPad9 ? e.Key - Key.NumPad0 : -1;
        if (d >= 0) { PinDigit((char)('0' + d)); e.Handled = true; }
        else if (e.Key == Key.Back) { PinBack(); e.Handled = true; }
    }

    // números que chegam como texto (teclado no ecrã, colar, ferramentas de acessibilidade)
    private void Root_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_pin == null || Overlay.Visibility != Visibility.Visible) return;
        foreach (var c in e.Text) if (c is >= '0' and <= '9') PinDigit(c);
        e.Handled = true;
    }

    // ---------- PIN ----------

    private sealed class PinReq
    {
        public string Digits = "";
        public Func<string, string?>? Check;
        public Action<string> Ok = _ => { };
        public Action? Cancel;
    }
    private PinReq? _pin;

    private void BuildKeypad()
    {
        Keypad.Children.Clear();
        foreach (var k in new[] { "1", "2", "3", "4", "5", "6", "7", "8", "9", "⌫", "0", "Cancelar" })
        {
            var b = new Border
            {
                Height = 54, Margin = new Thickness(5), CornerRadius = new CornerRadius(12), Background = Hex("#1B2030"),
                BorderBrush = (Brush)FindResource("LineBrush"), BorderThickness = new Thickness(1.5), Cursor = Cursors.Hand,
                Child = new TextBlock { Text = k, FontSize = k.Length > 1 ? 13 : 22, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center,
                                        VerticalAlignment = VerticalAlignment.Center, Foreground = k.Length > 1 ? Hex("#B0B7C6") : Brushes.White },
            };
            Hover(b, (Brush)FindResource("LineBrush"), Hex("#7C5CFF"));
            b.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                if (k == "Cancelar") { var p = _pin; CloseOverlay(); p?.Cancel?.Invoke(); }
                else if (k == "⌫") PinBack();
                else PinDigit(k[0]);
            };
            Keypad.Children.Add(b);
        }
    }

    private void AskPin(string title, string sub, string err, Func<string, string?>? check, Action<string> ok, Action? cancel)
    {
        _pin = new PinReq { Check = check, Ok = ok, Cancel = cancel };
        PinTitle.Text = title;
        PinSub.Text = sub;
        PinErr.Text = err;
        PaintPin();
        ShowCard(PinCard);
        Focus();
        Keyboard.Focus(this);
    }

    private void PaintPin()
    {
        PinDots.Children.Clear();
        for (int i = 0; i < 4; i++)
        {
            bool on = _pin != null && i < _pin.Digits.Length;
            PinDots.Children.Add(new Ellipse
            {
                Width = 20, Height = 20, Margin = new Thickness(10, 0, 10, 0), StrokeThickness = on ? 0 : 2.5,
                Stroke = Hex("#5D6578"), Fill = on ? (Brush)FindResource("AccentBrush") : Brushes.Transparent,
            });
        }
    }

    private void PinBack()
    {
        if (_pin == null || _pin.Digits.Length == 0) return;
        _pin.Digits = _pin.Digits[..^1];
        PaintPin();
    }

    private async void PinDigit(char c)
    {
        if (_pin == null || _pin.Digits.Length >= 4) return;
        _pin.Digits += c;
        PinErr.Text = "";
        PaintPin();
        if (_pin.Digits.Length < 4) return;
        var req = _pin;
        await Task.Delay(160); // deixa ver o 4.º ponto
        if (_pin != req) return;
        var err = req.Check?.Invoke(req.Digits);
        if (err != null)
        {
            req.Digits = "";
            PinErr.Text = err;
            PaintPin();
            var a = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(400) };
            foreach (var (t, x) in new[] { (0.0, 0.0), (0.1, -10.0), (0.2, 10.0), (0.3, -10.0), (0.4, 0.0) })
                a.KeyFrames.Add(new LinearDoubleKeyFrame(x, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(t))));
            PinShake.BeginAnimation(TranslateTransform.XProperty, a);
            return;
        }
        var v = req.Digits;
        CloseOverlay();
        req.Ok(v);
    }

    /// <summary>Pedir o PIN de uma pasta. 5 erros seguidos → espera 30 s (como na TV).</summary>
    private void VerifyPin(TvFolder f, Action ok, Action? cancel = null)
    {
        string LockMsg() => _pinFails.TryGetValue(f.Id, out var x) && x.Until > DateTime.UtcNow
            ? $"Demasiadas tentativas. Espera {(int)Math.Ceiling((x.Until - DateTime.UtcNow).TotalSeconds)} s." : "";
        AskPin(f.Name, "Introduz o PIN de 4 dígitos da pasta", LockMsg(), p =>
        {
            var lk = LockMsg();
            if (lk.Length > 0) return lk;
            if (TvLibrary.PinHash(f.Id, p) == f.Pin) { _pinFails.Remove(f.Id); return null; }
            var x = _pinFails.GetValueOrDefault(f.Id);
            x.N++;
            if (x.N >= 5) { x.N = 0; x.Until = DateTime.UtcNow.AddSeconds(30); }
            _pinFails[f.Id] = x;
            return x.Until > DateTime.UtcNow ? "PIN errado. Demasiadas tentativas: espera 30 s."
                 : $"PIN errado. {5 - x.N} {(5 - x.N == 1 ? "tentativa" : "tentativas")} até ter de esperar.";
        }, _ => ok(), cancel);
    }

    /// <summary>Definir um PIN novo: escolher e confirmar (têm de coincidir) → hash.</summary>
    private void SetNewPin(string folderId, string folderName, Action<string> done, Action? cancel = null, string err = "")
    {
        AskPin("Escolhe um PIN", $"4 dígitos para a pasta «{folderName}»", err, null, p1 =>
            AskPin("Confirma o PIN", "Introduz outra vez os mesmos 4 dígitos", "", null, p2 =>
            {
                if (p1 != p2) { SetNewPin(folderId, folderName, done, cancel, "Os PINs não coincidem. Tenta outra vez."); return; }
                done(TvLibrary.PinHash(folderId, p1));
            }, cancel), cancel);
    }

    // ---------- lista de opções ----------

    private sealed record MenuItemDef(string Text, Action? Fn = null, bool Danger = false, bool Stay = false, Func<string>? Label = null);
    private List<MenuItemDef>? _menuItems;

    private void ShowMenu(string title, string sub, List<MenuItemDef> items)
    {
        _menuItems = items;
        MenuTitle.Text = title;
        MenuSub.Text = sub;
        MenuSub.Visibility = sub.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        MenuList.Children.Clear();
        var list = new StackPanel();
        foreach (var it in items)
        {
            var text = new TextBlock { Text = it.Label?.Invoke() ?? it.Text, FontSize = 14, FontWeight = it.Stay ? FontWeights.Normal : FontWeights.SemiBold,
                                       TextTrimming = TextTrimming.CharacterEllipsis, Foreground = it.Danger ? Hex("#FF8A8A") : Brushes.White };
            var b = new Border
            {
                Padding = new Thickness(16, 11, 16, 11), Margin = new Thickness(0, 0, 0, 6), CornerRadius = new CornerRadius(11), Background = Hex("#1B2030"),
                BorderBrush = (Brush)FindResource("LineBrush"), BorderThickness = new Thickness(1.5), Cursor = Cursors.Hand, Child = text,
            };
            Hover(b, (Brush)FindResource("LineBrush"), it.Danger ? Hex("#EF4444") : Hex("#7C5CFF"));
            b.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                if (it.Stay) { it.Fn?.Invoke(); text.Text = it.Label?.Invoke() ?? it.Text; return; }
                CloseOverlay();
                it.Fn?.Invoke();
            };
            list.Children.Add(b);
        }
        MenuList.Children.Add(new ScrollViewer { Content = list, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        ShowCard(MenuCard);
    }

    // ---------- nome ----------

    private Action<string>? _nameOk;

    private void AskName(string title, string value, string label, Action<string> ok)
    {
        _nameOk = ok;
        NameTitle.Text = title;
        ((TextBlock)((StackPanel)NameCard.Child).Children[1]).Text = label;
        NameBox.Text = value;
        ShowCard(NameCard);
        Dispatcher.BeginInvoke(() => { NameBox.Focus(); NameBox.SelectAll(); }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void NameBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { NameOk_Click(sender, e); e.Handled = true; }
    }

    private void NameOk_Click(object sender, RoutedEventArgs e)
    {
        var v = string.Join(' ', NameBox.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (v.Length > 40) v = v[..40];
        if (v.Length == 0) { Toast("Precisa de um nome."); return; }
        var ok = _nameOk;
        CloseOverlay();
        ok?.Invoke(v);
    }

    private void NameCancel_Click(object sender, RoutedEventArgs e) => CloseOverlay();

    // ---------- legendas de um filme do disco: copiar o nome do ficheiro e enviar um .srt ----------

    /// <summary>Línguas do nome do .srt na TV ("Filme.pt.srt"); a TV conhece todas (LANGS em app.js).</summary>
    private static readonly (string? Code, string Name)[] SubsLangs =
    [
        (null, "Sem língua no nome"), ("pt", "Português"), ("en", "Inglês"), ("es", "Espanhol"), ("fr", "Francês"),
        ("de", "Alemão"), ("it", "Italiano"), ("nl", "Neerlandês"), ("pl", "Polaco"), ("ro", "Romeno"), ("tr", "Turco"),
        ("sv", "Sueco"), ("da", "Dinamarquês"), ("no", "Norueguês"), ("fi", "Finlandês"), ("cs", "Checo"), ("hu", "Húngaro"),
        ("el", "Grego"), ("ru", "Russo"), ("uk", "Ucraniano"), ("ar", "Árabe"), ("he", "Hebraico"), ("zh", "Chinês"),
        ("ja", "Japonês"), ("ko", "Coreano"),
    ];

    /// <summary>Nome do ficheiro do filme, sem a extensão (é por ele que se procuram legendas na internet).</summary>
    private void CopyFileName(Item v)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(v.File ?? "");
        if (name.Length == 0) return;
        for (int i = 0; ; i++)
        {
            try { Clipboard.SetText(name); break; }
            catch (System.Runtime.InteropServices.COMException) when (i < 4) { Thread.Sleep(60); } // a área de transferência estava ocupada
            catch { Toast("Não consegui copiar (a área de transferência está ocupada). Tenta outra vez."); return; }
        }
        Toast("Copiado: " + name, 5);
    }

    private Item? _subsFor;
    private string? _subsToken;
    private SubtitleUploads.Prepared? _subsPrep;

    private bool SubsBusy() => _subsToken != null && _subs.Get(_subsToken)?.Stage is SubtitleUploads.Stage.Waiting or SubtitleUploads.Stage.Sending or SubtitleUploads.Stage.Saving;

    private void OpenSubs(Item v)
    {
        _subsFor = v; _subsToken = null; _subsPrep = null;
        SubsMovie.Text = v.File ?? v.Title;
        SubsPath.Text = "";
        SubsLang.SelectedIndex = 0;
        SubsInfo.Text = "Escolhe no PC o ficheiro .srt deste filme.";
        SubsBar.Value = 0;
        SubsStatus.Text = "";
        SubsSend.IsEnabled = false;
        SubsSendText.Text = "Enviar para a TV";
        SubsSend.Background = (Brush)FindResource("AccentBrush");
        SubsCloseText.Text = "Cancelar";
        ShowCard(SubsCard);
    }

    private void SubsPick_Click(object sender, RoutedEventArgs e)
    {
        if (_subsFor == null || SubsBusy()) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Legendas para " + (_subsFor.File ?? _subsFor.Title),
            Filter = "Legendas SubRip (*.srt)|*.srt", CheckFileExists = true,
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        SubsPath.Text = dlg.FileName;
        _subsToken = null; _subsPrep = null;
        SubsBar.Value = 0; SubsStatus.Text = ""; SubsCloseText.Text = "Cancelar";
        SubsSend.IsEnabled = false;
        try
        {
            var p = SubtitleUploads.Prepare(dlg.FileName);
            if (p.Cues == 0) { SubsInfo.Text = "Este ficheiro não tem legendas SRT (não encontrei nenhuma fala)."; return; }
            _subsPrep = p;
            var i = Array.FindIndex(SubsLangs, x => x.Code == p.Lang);
            SubsLang.SelectedIndex = Math.Max(0, i);
            SubsSend.IsEnabled = true;
            ShowSubsInfo();
        }
        catch (Exception ex) { SubsInfo.Text = "Não consegui ler o ficheiro: " + ex.Message; }
    }

    private string? SubsLangCode => (SubsLang.SelectedItem as ComboBoxItem)?.Tag as string;

    private void SubsLang_Changed(object sender, SelectionChangedEventArgs e) { if (_subsPrep != null) ShowSubsInfo(); }

    private void ShowSubsInfo()
    {
        if (_subsPrep is not { } p || _subsFor == null) return;
        var lang = SubsLangCode;
        var detected = p.Lang == null ? "língua não detetada" : p.Lang == lang ? "língua detetada: " + Languages.Name(lang) : "detetei " + Languages.Name(p.Lang);
        var target = SubsTarget();
        bool exists = SubsExists();
        SubsInfo.Text = $"{p.Cues} falas · {detected}" + (p.Encoding != "UTF-8" ? $" · {p.Encoding}, vai em UTF-8" : "") +
                        $"\nNa TV fica ao lado do filme: «{target}»";
        SubsInfo.Foreground = (Brush)FindResource("MutedBrush");
        // já há um .srt com este nome na TV: avisar antes de o substituir
        SubsStatus.Foreground = Hex("#FACC15");
        SubsStatus.Text = exists ? $"⚠ Já existe na TV um ficheiro «{target}». Ao enviar, o que lá está é substituído por este." : "";
        SubsSendText.Text = exists ? "Substituir na TV" : "Enviar para a TV";
        SubsSend.Background = exists ? (Brush)FindResource("DangerGradient") : (Brush)FindResource("AccentBrush");
    }

    /// <summary>Nome do .srt na TV: o do ficheiro do filme + a língua ("Filme.pt.srt").</summary>
    private string SubsTarget()
    {
        var baseName = System.IO.Path.GetFileNameWithoutExtension(_subsFor?.File ?? _subsFor?.Title ?? "");
        var lang = SubsLangCode;
        return baseName + (lang != null ? "." + lang : "") + ".srt";
    }

    private bool SubsExists() => _subsFor?.Subs?.Any(s => string.Equals(s, SubsTarget(), StringComparison.OrdinalIgnoreCase)) == true;

    private async void SubsSend_Click(object sender, RoutedEventArgs e)
    {
        if (_subsFor == null || _subsPrep == null || SubsBusy()) return;
        var lang = SubsLangCode;
        var u = _subs.Create(_subsFor.Id, _subsFor.Title, _subsPrep, lang);
        _subsToken = u.Token;
        _lib.Enqueue(new TvOp(0, "subs", Id: u.Token, Name: lang, Vid: _subsFor.Id, Replace: SubsExists()));
        SubsSend.IsEnabled = false;
        OnSubsChanged(u);
        await EnsureTvApp();
    }

    private void SubsClose_Click(object sender, RoutedEventArgs e)
    {
        bool busy = SubsBusy();
        CloseOverlay();
        if (busy) Toast("O envio das legendas continua: aviso quando ficarem gravadas na TV.");
    }

    private void OnSubsChanged(SubtitleUploads.Upload u)
    {
        bool final = u.Stage is SubtitleUploads.Stage.Done or SubtitleUploads.Stage.Failed;
        if (u.Token != _subsToken || SubsCard.Visibility != Visibility.Visible || Overlay.Visibility != Visibility.Visible)
        {
            // janela fechada (ou outro filme): só o fim, num aviso
            if (u.Stage == SubtitleUploads.Stage.Done) Toast($"Legendas gravadas na TV: {u.Message}", 6);
            else if (u.Stage == SubtitleUploads.Stage.Failed) Toast($"As legendas de «{u.Title}» não foram gravadas: {u.Message}", 8);
            return;
        }
        SubsBar.Value = u.Progress;
        SubsStatus.Foreground = u.Stage == SubtitleUploads.Stage.Done ? Hex("#22C55E") : u.Stage == SubtitleUploads.Stage.Failed ? Hex("#FF8A8A") : Hex("#B0B7C6");
        SubsStatus.Text = u.Stage switch
        {
            SubtitleUploads.Stage.Waiting => _tvOpen() ? "À espera que a TV as vá buscar…" : "A app da TV está fechada: vou abri-la (o envio começa quando ela abrir)…",
            SubtitleUploads.Stage.Sending => $"A enviar para a TV… {u.Progress / 0.9:P0}",
            SubtitleUploads.Stage.Saving => "A gravar no disco da TV…",
            SubtitleUploads.Stage.Done => $"Gravadas: «{u.Message}». Já aparecem em Legendas no leitor da TV.",
            _ => "Não foi possível: " + u.Message,
        };
        if (final) { SubsCloseText.Text = "Fechar"; SubsSend.IsEnabled = u.Stage == SubtitleUploads.Stage.Failed; }
    }

    // ---------- confirmar ----------

    private Action? _confirm;

    private void Confirm(string head, string text, string yes, Action fn)
    {
        _confirm = fn;
        ConfirmHead.Text = head;
        ConfirmText.Text = text;
        ConfirmYesText.Text = yes;
        ShowCard(ConfirmCard);
    }

    private void ConfirmYes_Click(object sender, RoutedEventArgs e)
    {
        var fn = _confirm;
        CloseOverlay();
        fn?.Invoke();
    }

    private void ConfirmNo_Click(object sender, RoutedEventArgs e) => CloseOverlay();
}
