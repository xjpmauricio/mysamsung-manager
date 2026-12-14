using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace MySamsungManager;

/// <summary>
/// O leitor da TV no PC, com os mesmos botões do leitor da app da TV (player.js): ⟲10 · ▶/❚❚ · 10⟳ · ■ · som ·
/// legendas · áudio · rácio. Aparece enquanto a TV dá um vídeo: uma barra no fundo da janela (a grelha continua à
/// vista) que abre o leitor em grande; Esc, "Voltar aos filmes" ou clicar fora voltam à barra sem parar o vídeo.
/// Os botões vão para a TV pelo <see cref="TvRemote"/> (~0,5 s); o que se carrega aparece logo aqui, sem esperar.
/// </summary>
public partial class RemotePlayer : UserControl
{
    private TvRemote _remote = null!;
    private Func<string, string, (string Title, ImageSource? Thumb)> _look = (_, t) => (t, null);
    private readonly DispatcherTimer _tick;

    private TvPlayerState? _st;          // último estado da TV
    private DateTime _stLocal;           // quando chegou (para o tempo avançar entre estados)
    private string? _thumbFor;

    // o que se carregou aqui e a TV ainda não mostrou: vale até ela o mostrar (ou desistir ao fim de uns segundos)
    private readonly List<(DateTime Until, Func<TvPlayerState, TvPlayerState> Apply)> _pending = [];
    private double? _seekTarget; private DateTime _seekUntil, _seekSent;
    private bool _dragging, _volDragging;
    private Popup? _menu;

    /// <summary>A barra apareceu ou desapareceu (a janela reserva-lhe o espaço no fundo).</summary>
    public event Action<bool>? ShownChanged;

    public RemotePlayer()
    {
        InitializeComponent();
        SizeChanged += (_, _) => { if (IsBig) FitCard(); };
        _tick = new DispatcherTimer(TimeSpan.FromMilliseconds(200), DispatcherPriority.Normal, (_, _) => Render(), Dispatcher);
        _tick.Stop();
        // Barra do filme: clicar num ponto salta para lá; arrastar mostra o tempo e salta ao largar.
        foreach (var s in new[] { BigSlider, BarSlider })
            Scrub(s, on => _dragging = on,
                  (v, done) => { if (_st != null) ShowTime(v, _st.Dur, Remaining); if (done) SeekTo(v); });
        // Volume: a TV acompanha enquanto se arrasta (no máximo ~7 vezes por segundo); a roda do rato muda de 5 em 5.
        Scrub(VolSlider, on => _volDragging = on, (v, done) =>
        {
            int n = (int)Math.Round(v);
            VolText.Text = n.ToString();
            if (done ? n != _volSent || DateTime.UtcNow - _volSentUtc > TimeSpan.FromSeconds(1)
                     : n != _volSent && DateTime.UtcNow - _volSentUtc > TimeSpan.FromMilliseconds(150)) SetVolume(n);
        });
        VolSlider.PreviewMouseWheel += (_, e) =>
        {
            e.Handled = true;
            var s = Shown();
            if (s != null) SetVolume(Math.Clamp(s.Vol + (e.Delta > 0 ? 5 : -5), 0, 100));
        };
    }

    private int _volSent = -1;
    private DateTime _volSentUtc;

    /// <summary>
    /// Barra que responde ao rato em qualquer ponto (o Slider do WPF só arrasta a partir da bolinha, e com
    /// IsMoveToPointEnabled o clique salta mas não arrasta): carregar põe a barra no ponto, arrastar segue o rato,
    /// largar acaba. <paramref name="change"/> recebe o valor e se é o fim (largou).
    /// Com IsMoveToPointEnabled (estilo Timeline) o próprio Slider trata o clique e marca-o como tratado — os
    /// nossos handlers nunca corriam (a bolinha saltava, mas nada ia para a TV e voltava atrás). Aqui desliga-se
    /// e os handlers ouvem também os eventos já tratados.
    /// </summary>
    private void Scrub(Slider s, Action<bool> dragging, Action<double, bool> change)
    {
        bool on = false;
        s.IsMoveToPointEnabled = false;
        // valor no ponto do rato (Track.ValueFromPoint é relativo à posição da bolinha: não serve aqui)
        double ValueAt(MouseEventArgs e)
        {
            double thumb = (s.Template.FindName("PART_Track", s) as Track)?.Thumb?.ActualWidth ?? 0;
            double w = s.ActualWidth - thumb;
            if (w <= 0) return s.Value;
            double f = Math.Clamp((e.GetPosition(s).X - thumb / 2) / w, 0, 1);
            return s.Minimum + f * (s.Maximum - s.Minimum);
        }
        void Set(double v, bool done)
        {
            s.Value = v;
            change(v, done);
        }
        void End() { if (!on) return; on = false; dragging(false); }
        s.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((_, e) =>
        {
            if (!s.IsEnabled) return;
            e.Handled = true;
            on = s.CaptureMouse();
            dragging(on);
            Set(ValueAt(e), done: !on);
        }), handledEventsToo: true);
        s.PreviewMouseMove += (_, e) => { if (on && e.LeftButton == MouseButtonState.Pressed) Set(ValueAt(e), done: false); };
        s.AddHandler(PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler((_, e) =>
        {
            if (!on) return;
            e.Handled = true;
            var v = ValueAt(e);
            End();
            s.ReleaseMouseCapture();
            Set(v, done: true);
        }), handledEventsToo: true);
        // perdeu o rato sem largar (outra janela, Alt+Tab): acaba onde estava
        s.LostMouseCapture += (_, _) => { if (on) { End(); change(s.Value, true); } };
    }

    /// <param name="look">Título e imagem a mostrar para um vídeo (o separador "Como na TV" esconde os das pastas com PIN).</param>
    public void Init(TvRemote remote, Func<string, string, (string, ImageSource?)> look)
    {
        _remote = remote;
        _look = look;
        _remote.Changed += () => Dispatcher.BeginInvoke(OnState);
        // a TV pode deixar de responder (app fechada, Wi-Fi): ver de vez em quando mesmo sem estados novos
        new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => OnState(), Dispatcher).Start();
    }

    public bool IsBig => Big.Visibility == Visibility.Visible;

    // ---------- estado ----------

    private void OnState()
    {
        var live = _remote.Live;
        // fechado aqui (Parar / Fechar na TV): esconde-se já, sem esperar que a TV o diga (até ~6 s)
        if (live != null && _closedId == live.Id && DateTime.UtcNow < _closedUntil) live = null;
        else if (live == null || live.Id != _closedId) _closedId = null;
        if (live == null)
        {
            if (_st == null && Visibility != Visibility.Visible) return;
            _st = null;
            _pending.Clear(); _seekTarget = null;
            CloseMenu();
            Big.Visibility = Visibility.Collapsed;
            Bar.Visibility = Visibility.Visible;
            Visibility = Visibility.Collapsed;
            _tick.Stop();
            ShownChanged?.Invoke(false);
            return;
        }
        if (!ReferenceEquals(live, _st))
        {
            if (_st?.Id != live.Id) { _pending.Clear(); _seekTarget = null; }
            _st = live;
            _stLocal = DateTime.UtcNow;
        }
        if (Visibility != Visibility.Visible)
        {
            Visibility = Visibility.Visible;
            _tick.Start();
            ShownChanged?.Invoke(true);
        }
        Render();
    }

    /// <summary>O estado da TV com o que se carregou aqui por cima (até a TV o mostrar).</summary>
    private TvPlayerState? Shown()
    {
        if (_st == null) return null;
        _pending.RemoveAll(p => p.Until < DateTime.UtcNow);
        var s = _st;
        foreach (var p in _pending) s = p.Apply(s);
        return s;
    }

    private void Expect(Func<TvPlayerState, TvPlayerState> apply, double sec = 1.6)
    {
        _pending.Add((DateTime.UtcNow.AddSeconds(sec), apply));
        Render();
    }

    private bool Remaining => Shown()?.Remaining ?? false;

    /// <summary>Tempo agora: o da TV mais o que passou desde então (a dar), ou o salto pedido aqui.</summary>
    private double Now(TvPlayerState s)
    {
        if (_seekTarget is double t)
        {
            // a TV já lá chegou (um estado dela depois do pedido) ou desistiu
            if (DateTime.UtcNow > _seekUntil || (_stLocal > _seekSent.AddMilliseconds(300) && Math.Abs(_st!.Time - t) < 2.5)) _seekTarget = null;
            else return t;
        }
        double x = s.Time + (s.Started && !s.Paused ? (DateTime.UtcNow - _stLocal).TotalSeconds : 0);
        return s.Dur > 0 ? Math.Min(x, s.Dur) : x;
    }

    private void Render()
    {
        var s = Shown();
        if (s == null) return;
        var (title, thumb) = _look(s.Id, s.Title);
        BarTitle.Text = BigTitle.Text = title;
        BarInfo.Text = "A dar na TV" + (s.Loop != null ? " · ⟳ " + s.Loop : "") + (s.Error != null ? " · erro" : !s.Started ? " · a abrir…" : s.Paused ? " · em pausa" : "");
        BigLoop.Text = s.Loop != null ? "⟳  " + s.Loop.ToUpperInvariant() : "A DAR NA TV";
        BigInfo.Text = s.Info ?? "";

        if (_thumbFor != s.Id + title)
        {
            _thumbFor = s.Id + title;
            Screen.Background = thumb != null ? new ImageBrush(thumb) { Stretch = Stretch.UniformToFill, Opacity = 0.85 } : new SolidColorBrush(Color.FromRgb(0x0B, 0x0D, 0x12));
            ScreenIcon.Visibility = thumb != null ? Visibility.Collapsed : Visibility.Visible;
            BarThumb.Background = thumb != null ? new ImageBrush(thumb) { Stretch = Stretch.UniformToFill } : new SolidColorBrush(Color.FromRgb(0x1B, 0x20, 0x30));
            BarThumbIcon.Visibility = thumb != null ? Visibility.Collapsed : Visibility.Visible;
        }

        bool playing = s.Started && !s.Paused && s.Error == null;
        BarPlay.Content = BigPlay.Content = playing ? "" : "";
        if (s.Error != null) Status("", s.Error);
        else if (!s.Started) Status("", "A abrir na TV…");
        else if (s.Paused) Status("", "Em pausa");
        else StatusBox.Visibility = Visibility.Collapsed;

        double now = Now(s);
        if (!_dragging)
        {
            BarSlider.Maximum = BigSlider.Maximum = Math.Max(1, s.Dur);
            BarSlider.Value = BigSlider.Value = now;
            ShowTime(now, s.Dur, s.Remaining);
        }
        BarSlider.IsEnabled = BigSlider.IsEnabled = s.Dur > 0 && s.Started && s.Error == null;
        if (!_volDragging)
        {
            VolSlider.Value = s.Vol;
            VolText.Text = s.Vol.ToString();
        }
        BigMute.Content = s.Vol == 0 ? "" : s.Vol < 35 ? "" : s.Vol < 70 ? "" : "";

        var cur = s.Audio != null && s.AudioSel >= 0 && s.AudioSel < s.Audio.Count ? s.Audio[s.AudioSel] : null;
        AudioLang.Text = AudioCode(cur);
        SubsButton.Foreground = s.SubSel >= 0 ? (Brush)FindResource("AccentSolidBrush") : (Brush)FindResource("TextBrush");
        AspectButton.Foreground = s.Aspect is not (null or "original") ? (Brush)FindResource("AccentSolidBrush") : (Brush)FindResource("TextBrush");
    }

    private void Status(string icon, string text)
    {
        StatusIcon.Text = icon;
        StatusText.Text = text;
        StatusBox.Visibility = Visibility.Visible;
    }

    private void ShowTime(double t, double dur, bool remaining)
    {
        BarTime.Text = BigTime.Text = Fmt(t);
        BarDur.Text = BigDur.Text = remaining ? "−" + Fmt(Math.Max(0, dur - t)) : Fmt(dur);
    }

    /// <summary>Como no leitor da TV: sempre h:mm:ss.</summary>
    private static string Fmt(double s)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, Math.Floor(s)));
        return $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}";
    }

    /// <summary>"EN": a língua da faixa, como no botão da TV.</summary>
    private static string AudioCode(TvTrack? t) => t?.Lang is { Length: >= 2 } l ? l[..2].ToUpperInvariant() : "";

    // ---------- botões ----------

    private void Send(string a, double? t = null, int? v = null, int? i = null, string? id = null) => _remote.Send(a, t, v, i, id);

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        var s = Shown();
        if (s == null || !s.Started || s.Error != null) return;
        bool pause = !s.Paused;
        // ao pausar, o tempo fica onde está agora
        if (pause) Hold(Now(s), 1.6);
        Send("toggle");
        Expect(x => x with { Paused = pause });
    }

    /// <summary>Mostra este tempo até a TV lá chegar.</summary>
    private void Hold(double t, double sec)
    {
        _seekTarget = t;
        _seekSent = DateTime.UtcNow;
        _seekUntil = _seekSent.AddSeconds(sec);
    }

    private void Back_Click(object sender, RoutedEventArgs e) => Jump(-10);
    private void Fwd_Click(object sender, RoutedEventArgs e) => Jump(10);

    private void Jump(double by)
    {
        var s = Shown();
        if (s == null || !s.Started || s.Dur <= 0) return;
        Send(by < 0 ? "back" : "fwd");
        Hold(Math.Clamp(Now(s) + by, 0, Math.Max(0, s.Dur - 2)), 5);
        Render();
    }

    private void SeekTo(double t)
    {
        var s = Shown();
        if (s == null || s.Dur <= 0) return;
        t = Math.Clamp(t, 0, Math.Max(0, s.Dur - 2));
        Send("seek", t);
        Hold(t, 6);
        Render();
    }

    /// <summary>Parar: fecha o filme na TV (volta à grelha) e os leitores daqui (a barra e o leitor em grande).</summary>
    private void Stop_Click(object sender, RoutedEventArgs e) => CloseOnTv();
    private void CloseOnTv_Click(object sender, RoutedEventArgs e) => CloseOnTv();

    private string? _closedId;
    private DateTime _closedUntil;

    private void CloseOnTv()
    {
        Send("close");
        Collapse();
        _closedId = _st?.Id;
        _closedUntil = DateTime.UtcNow.AddSeconds(6);
        OnState();
    }

    private void Dur_Click(object sender, MouseButtonEventArgs e)
    {
        var s = Shown();
        if (s == null) return;
        bool r = !s.Remaining;
        Send("remaining");
        Expect(x => x with { Remaining = r });
        e.Handled = true;
    }

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        var s = Shown();
        if (s == null) return;
        Send("mute");
        if (s.Vol > 0) Expect(x => x with { Vol = 0 });
    }

    private void SetVolume(int v)
    {
        _volSent = v; _volSentUtc = DateTime.UtcNow;
        Send("vol", v: v);
        Expect(x => x with { Vol = v });
    }

    // ---------- menus (os mesmos do leitor da TV) ----------

    private void Subs_Click(object sender, RoutedEventArgs e)
    {
        var s = Shown();
        if (s == null) return;
        var opts = new List<MenuEntry> { new("Desligadas", null, s.SubSel < 0, () => PickSub(-1)) };
        var subs = s.Subs ?? [];
        foreach (var (label, group) in new[] { ("ENCONTRADAS PARA ESTE FILME", "file"), ("DENTRO DO FICHEIRO", "embedded") })
        {
            var idx = Enumerable.Range(0, subs.Count).Where(k => subs[k].Group == group).ToList();
            if (idx.Count == 0) continue;
            opts.Add(new(null, label, false, null));
            foreach (var k in idx) opts.Add(new(subs[k].Name, subs[k].Detail, s.SubSel == k, () => PickSub(k)));
        }
        ShowMenu(SubsButton, "LEGENDAS", opts, 380);
    }

    private void PickSub(int i)
    {
        Send("sub", i: i);
        Expect(x => x with { SubSel = i }, 2.5);
    }

    private void Audio_Click(object sender, RoutedEventArgs e)
    {
        var s = Shown();
        if (s == null) return;
        var list = s.Audio ?? [];
        var opts = list.Count == 0 ? [new(null, "Sem faixas de áudio", false, null)]
            : list.Select((a, k) => new MenuEntry(a.Name, a.Detail, s.AudioSel == k, () => { Send("audio", i: k); Expect(x => x with { AudioSel = k }, 2.5); })).ToList();
        ShowMenu(AudioButton, "IDIOMA DO ÁUDIO", opts, 340);
    }

    private void Aspect_Click(object sender, RoutedEventArgs e)
    {
        var s = Shown();
        if (s == null) return;
        var opts = (s.Aspects ?? []).Select(a => new MenuEntry(a.Title, a.Detail, s.Aspect == a.Id,
            () => { Send("aspect", id: a.Id); Expect(x => x with { Aspect = a.Id }, 2.5); })).ToList();
        ShowMenu(AspectButton, "RÁCIO DA IMAGEM", opts, 360);
    }

    /// <summary>Opção de um menu; sem título = rótulo de grupo (o texto vai em Detail).</summary>
    private sealed record MenuEntry(string? Title, string? Detail, bool Selected, Action? Pick);

    private void ShowMenu(FrameworkElement anchor, string head, List<MenuEntry> entries, double width)
    {
        CloseMenu();
        var muted = (Brush)FindResource("MutedBrush");
        var list = new StackPanel();
        list.Children.Add(new TextBlock { Text = head, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = muted, Margin = new Thickness(12, 4, 12, 8) });
        foreach (var it in entries)
        {
            if (it.Title == null)
            {
                list.Children.Add(new TextBlock { Text = it.Detail, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = muted, Margin = new Thickness(12, 10, 12, 4) });
                continue;
            }
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = it.Title, FontSize = 13.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrEmpty(it.Detail))
                text.Children.Add(new TextBlock { Text = it.Detail, FontSize = 11.5, Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
            var rb = new RadioButton { Style = (Style)FindResource("MenuOption"), IsChecked = it.Selected, Content = text, GroupName = "menu" + head, Margin = new Thickness(0, 0, 0, 2) };
            var pick = it.Pick;
            rb.Click += (_, _) => { CloseMenu(); pick?.Invoke(); };
            list.Children.Add(rb);
        }
        var box = new Border
        {
            Width = width, Padding = new Thickness(8), CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(Color.FromArgb(0xFA, 0x13, 0x17, 0x22)), BorderBrush = (Brush)FindResource("LineBrush"), BorderThickness = new Thickness(1),
            Child = new ScrollViewer { MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = list },
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 30, ShadowDepth = 6, Opacity = 0.6 },
        };
        // o menu herdaria a letra do botão (ícones)
        TextElement.SetFontFamily(box, (FontFamily)FindResource("UiFont"));
        TextElement.SetForeground(box, (Brush)FindResource("TextBrush"));
        _menu = new Popup
        {
            PlacementTarget = anchor, Placement = PlacementMode.Top, StaysOpen = false, AllowsTransparency = true,
            HorizontalOffset = anchor.ActualWidth - width, VerticalOffset = -10, Child = box, PopupAnimation = PopupAnimation.Fade,
        };
        _menu.IsOpen = true;
    }

    private void CloseMenu()
    {
        if (_menu != null) _menu.IsOpen = false;
        _menu = null;
    }

    // ---------- barra ↔ leitor em grande ----------

    public void Expand()
    {
        if (_st == null) return;
        Big.Visibility = Visibility.Visible;
        Bar.Visibility = Visibility.Collapsed;
        FitCard();
        Render();
    }

    public void Collapse()
    {
        CloseMenu();
        Big.Visibility = Visibility.Collapsed;
        Bar.Visibility = Visibility.Visible;
    }

    /// <summary>O leitor em grande ocupa a largura que houver (até 900).</summary>
    private void FitCard() => BigCard.Width = Math.Max(560, Math.Min(900, ActualWidth - 64));

    private void Expand_Click(object sender, RoutedEventArgs e) => Expand();
    private void Expand_MouseUp(object sender, MouseButtonEventArgs e) => Expand();
    private void Collapse_Click(object sender, RoutedEventArgs e) => Collapse();
    private void Backdrop_MouseDown(object sender, MouseButtonEventArgs e) => Collapse();
    private void Card_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    /// <summary>Teclas com o leitor em grande: Esc volta aos filmes, Espaço pausa, ← → recuam/avançam 10 s.</summary>
    public bool HandleKey(Key k)
    {
        if (!IsBig) return false;
        if (_menu is { IsOpen: true } && k == Key.Escape) { CloseMenu(); return true; } // Esc fecha primeiro o menu
        switch (k)
        {
            case Key.Escape: Collapse(); return true;
            case Key.Space: Toggle_Click(this, new RoutedEventArgs()); return true;
            case Key.Left: Jump(-10); return true;
            case Key.Right: Jump(10); return true;
            default: return false;
        }
    }
}
