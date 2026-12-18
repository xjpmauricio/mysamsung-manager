using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace MySamsungManager;

/// <summary>
/// Gestor da app "mysamsung" da TV: envia links de vídeo (guardados aqui e servidos à TV pela rede)
/// e mostra os mesmos tiles que a TV. Todo o estado da janela é tocado só na thread da UI.
/// </summary>
public partial class MainWindow : Window
{
    public const string TvAppId = "MySmsngTv1.mysamsung";

    private readonly AppSettings _settings = AppSettings.Load();
    private readonly LinkStore _store = new();
    private readonly TvLibrary _library = new();
    private readonly DiskThumbs _diskThumbs = new();
    private readonly TvRemote _remote = new();
    private readonly SubtitleUploads _subs = new();
    private readonly TvDownloads _downloads = new();
    private readonly PcDownloads _pcDownloads;
    private readonly ManagerServer _server;
    private readonly Preparer _preparer;
    private readonly ObservableCollection<LinkItem> _items = [];
    private readonly DispatcherTimer _statusTimer, _toastTimer;
    private DlnaDevice? _tv;
    private bool _sending;

    public MainWindow()
    {
        InitializeComponent();
        _store.Load();
        _library.Load();
        _downloads.Load();
        // downloads feitos pelo PC: no fim passam para a TV, que os copia deste PC
        _pcDownloads = new PcDownloads(_downloads, () => ServerUrl);
        _pcDownloads.Load();
        _downloads.PcJobs = _pcDownloads.View;
        _downloads.PcCommand = _pcDownloads.Command;
        _preparer = new Preparer(_store);
        _server = new ManagerServer(_store, _preparer, _library, _diskThumbs, _remote, _subs, _downloads, _pcDownloads);
        Tiles.ItemsSource = _items;
        _store.Changed += () => Dispatcher.BeginInvoke(RefreshTiles);
        // separador "Como na TV": redesenha quando a TV manda o estado ou se muda algo aqui
        TvTab.Init(_library, _store, _server, _subs, (t, s) => ShowToast(t, s), () => TvAppOpen, OpenTvAppAsync);
        _library.Changed += () => Dispatcher.BeginInvoke(TvTab.Refresh);
        _library.Changed += () => Dispatcher.BeginInvoke(RefreshFolderPick);
        _store.Changed += () => Dispatcher.BeginInvoke(TvTab.Refresh);
        _diskThumbs.Changed += () => Dispatcher.BeginInvoke(TvTab.Refresh);
        // separador "Downloads": o estado vem da TV; os pedidos daqui vão para a TV
        DlTab.Init(_downloads, _pcDownloads, _library, _server, _settings, (t, s) => ShowToast(t, s), AskConfirm, () => TvAppOpen, OpenTvAppAsync,
            (id, title) => { _server.RequestPlay(id); ShowToast(TvAppOpen ? $"A abrir na TV: {title}" : $"A abrir a app na TV e o filme: {title}"); if (!TvAppOpen) _ = OpenTvAppAsync(); });
        _downloads.Changed += () => Dispatcher.BeginInvoke(() => { DlTab.Refresh(); UpdateDlBadge(); });
        _pcDownloads.Changed += () => Dispatcher.BeginInvoke(() => { DlTab.Refresh(); UpdateDlBadge(); });
        _pcDownloads.Start();
        _library.Changed += () => Dispatcher.BeginInvoke(DlTab.RefreshFolders);
        // o leitor da TV no PC: barra no fundo (reserva-lhe o espaço) e leitor em grande
        Player.Init(_remote, TvTab.PlayerLook);
        Player.ShownChanged += shown => PlayerSpace.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        PreviewKeyDown += (_, e) => { if (Player.HandleKey(e.Key)) e.Handled = true; };
        PickList.ItemsSource = _picked; // pode vir da thread do servidor (a TV apagou)

        try
        {
            _server.Start();
        }
        catch (Exception ex)
        {
            Log.Write("servidor: " + ex.Message);
            Loaded += (_, _) => ShowToast($"A porta {ManagerServer.DefaultPort} está ocupada — a TV não consegue ligar-se. Fecha outra cópia desta app.", 8);
        }

        _preparer.Resume(); // o que ficou a meio da última vez
        OpenOnSendToggle.IsChecked = _settings.OpenOnSend;
        RefreshFolderPick();
        RefreshTiles();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Toast.Visibility = Visibility.Collapsed; };
        _statusTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Normal, (_, _) => { UpdateTvStatus(); TvTab.Tick(); DlTab.Tick(); UpdateDlBadge(); _ = ResumeDownloadsOnTvAsync(); }, Dispatcher);

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int dark = 1, round = 2;
            Native.DwmSetWindowAttribute(hwnd, 20, ref dark, 4);
            Native.DwmSetWindowAttribute(hwnd, 33, ref round, 4);
        };
        // janela minimizada / noutra app: uma pasta com PIN aberta volta a ficar trancada
        Deactivated += (_, _) => TvTab.LockFolder();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized) TvTab.LockFolder();
            Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            MaxButton.Content = WindowState == WindowState.Maximized ? "" : "";
        };
        Loaded += async (_, _) =>
        {
            LinkBox.Focus();
            _statusTimer.Start();
            // ficheiros passados na linha de comandos (ex.: Executar.ps1 filme.mkv); "--send" envia-os logo
            var cmd = Environment.GetCommandLineArgs().Skip(1).ToList();
            var startFiles = cmd.Where(System.IO.File.Exists).ToList();
            if (startFiles.Count > 0) { _autoSendPicked = cmd.Contains("--send"); AddPicked(startFiles); }
            await FindTvAsync();
        };
        Closed += (_, _) => { _pcDownloads.Stop(); _server.Dispose(); _preparer.Dispose(); };
    }

    // ================= separadores =================

    private void View_Changed(object sender, RoutedEventArgs e)
    {
        if (SendView == null || TvTab == null || DlTab == null) return; // ainda a construir a janela
        bool tv = ViewTv.IsChecked == true, dl = ViewDl.IsChecked == true;
        SendView.Visibility = tv || dl ? Visibility.Collapsed : Visibility.Visible;
        TvTab.Visibility = tv ? Visibility.Visible : Visibility.Collapsed;
        DlTab.Visibility = dl ? Visibility.Visible : Visibility.Collapsed;
        if (dl) { DlTab.RefreshFolders(); DlTab.Refresh(); }
        if (tv) { TvTab.Refresh(); TvTab.Focus(); }
        else TvTab.LockFolder(); // sair do separador tranca a pasta com PIN
    }

    // ================= downloads =================

    /// <summary>Número no separador: downloads por acabar.</summary>
    private void UpdateDlBadge()
    {
        int n = _downloads.View().Count(j => j.Pending) + _pcDownloads.View().Count(j => j.Pending);
        DlBadge.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        DlBadgeText.Text = n.ToString();
    }

    private DateTime _dlWakeTried = DateTime.MinValue;
    private bool _dlWaking;

    /// <summary>
    /// A TV ligou (responde na rede) com a app fechada e há downloads por acabar ou pedidos por entregar:
    /// abre a app para os downloads continuarem. Só com a TV ligada mesmo (não em standby) e no máximo de 2 em 2 min.
    /// </summary>
    private async Task ResumeDownloadsOnTvAsync()
    {
        if (_dlWaking || !_settings.OpenForDownloads || TvAppOpen || _tv == null) return;
        if (DateTime.UtcNow - _dlWakeTried < TimeSpan.FromMinutes(2)) return;
        if (_downloads.PendingCommands == 0 && !_pcDownloads.WaitingForTv && !_downloads.View().Any(j => j.Pending && j.State != "paused")) return;
        _dlWaking = true;
        try
        {
            if (!await SamsungRemote.IsOnAsync(_tv.Address, CancellationToken.None)) return;
            _dlWakeTried = DateTime.UtcNow;
            Log.Write("downloads: a TV está ligada com a app fechada — abrir a app para continuar os downloads");
            await OpenTvAppAsync();
        }
        catch (Exception ex) { Log.Write("downloads: abrir a app: " + ex.Message); }
        finally { _dlWaking = false; }
    }

    /// <summary>Pergunta de confirmação da janela (usada pelos separadores).</summary>
    private void AskConfirm(string head, string title, string detail, string yes, Action action)
    {
        _pendingDelete = null;
        _confirmAction = action;
        ConfirmHead.Text = head;
        ConfirmYesText.Text = yes;
        ConfirmTitle.Text = title;
        ConfirmDetail.Text = detail;
        ConfirmOverlay.Visibility = Visibility.Visible;
        ConfirmNo.Focus();
    }

    // ================= TV =================

    private async Task FindTvAsync()
    {
        UpdateTvStatus();
        DlnaDevice? found = null;
        try
        {
            await DlnaDiscovery.SearchAsync(TimeSpan.FromSeconds(4), d =>
            {
                if (!d.Manufacturer.Contains("Samsung", StringComparison.OrdinalIgnoreCase)) return;
                Dispatcher.BeginInvoke(() =>
                {
                    // a TV guardada tem prioridade; senão, a primeira Samsung encontrada
                    if (found == null || d.Udn == _settings.TvUdn) found = d;
                });
            }, CancellationToken.None);
        }
        catch (Exception ex) { Log.Write("pesquisa: " + ex.Message); }
        await Dispatcher.InvokeAsync(() => { }); // garante que os BeginInvoke acima já correram
        _tv = found;
        if (_tv != null)
        {
            _settings.TvUdn = _tv.Udn;
            _settings.TvAddress = _tv.Address.ToString();
            _settings.Save();
        }
        UpdateServerText();
        UpdateTvStatus();
    }

    private string? ServerUrl =>
        _tv == null ? null : $"http://{NetUtil.LocalAddressFor(_tv.Address)}:{_server.Port}";

    private void UpdateServerText() =>
        ServerText.Text = ServerUrl is string u ? $"Servidor para a TV: {u}" : $"Servidor na porta {_server.Port}";

    private bool TvAppOpen => DateTime.UtcNow - _server.LastTvSeenUtc < TimeSpan.FromSeconds(8);

    private void UpdateTvStatus()
    {
        if (TvAppOpen)
        {
            TvDot.Fill = (Brush)FindResource("SuccessBrush");
            TvStatusText.Text = $"App aberta na {(_tv?.Name ?? "TV")}";
        }
        else if (_tv != null)
        {
            TvDot.Fill = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
            TvStatusText.Text = $"{_tv.Name} · app fechada";
        }
        else
        {
            TvDot.Fill = (Brush)FindResource("MutedBrush");
            TvStatusText.Text = "TV não encontrada";
        }
        UpdateUsb();
    }

    /// <summary>Pen USB da TV: total, usado e livre (enviado pela app da TV).</summary>
    private void UpdateUsb()
    {
        // barra no canto inferior direito: usado / total (o último valor conhecido fica, mesmo com a app da TV fechada)
        if (_server.UsbStorage is var (total, free))
        {
            UsbBox.Visibility = Visibility.Visible;
            UsbLabel.Text = "USB da TV";
            UsbLabel.Foreground = (Brush)FindResource("TextBrush");
            UsbNums.Text = $"{LinkItem.FormatSize(total - free)} de {LinkItem.FormatSize(total)} · {LinkItem.FormatSize(free)} livres";
            double frac = total > 0 ? (double)(total - free) / total : 0;
            UsbBar.Value = Math.Max(0.01, frac);
            UsbBar.Foreground = frac > 0.9 ? (Brush)FindResource("DangerGradient") : (Brush)FindResource("AccentBrush");
        }
        else if (TvAppOpen)
        {
            UsbBox.Visibility = Visibility.Visible;
            UsbLabel.Text = "Sem USB na TV";
            UsbLabel.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x8A));
            UsbNums.Text = "liga uma pen ou um disco à TV";
            UsbBar.Value = 0;
        }
        else UsbBox.Visibility = Visibility.Collapsed;
        UpdatePickUi();
    }

    /// <summary>Abre a app mysamsung na TV (API remota da Samsung). Da 1.ª vez a TV pede "Permitir".</summary>
    private async Task OpenTvAppAsync()
    {
        if (_tv == null || ServerUrl is not string url) { ShowToast("Não encontrei a TV na rede — abre a app mysamsung à mão."); return; }
        _settings.SamsungTokens.TryGetValue(_tv.Udn, out var token);
        var tv = _tv;
        var r = await SamsungRemote.LaunchAsync(tv.Address, TvAppId, "DEEP_LINK", url, token,
            () => Dispatcher.BeginInvoke(() => ShowToast("Na TV, carrega em Permitir para o mysamsung Manager (só da primeira vez).", 10)),
            CancellationToken.None);
        if (r.Ok)
        {
            if (!string.IsNullOrEmpty(r.Token) && r.Token != token) { _settings.SamsungTokens[tv.Udn] = r.Token; _settings.Save(); }
        }
        else ShowToast(r.Message, 6);
    }

    // ================= enviar =================

    private void LinkBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        LinkPlaceholder.Visibility = LinkBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private async void LinkBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; await SendAsync(); }
    }

    private async void Send_Click(object sender, RoutedEventArgs e) => await SendAsync();

    private async Task SendAsync()
    {
        if (_sending) return;
        var uri = LinkMeta.Parse(LinkBox.Text);
        if (uri == null) { ShowToast(LinkBox.Text.Trim().Length == 0 ? "Cola primeiro um link." : "Isto não parece um link (http/https)."); LinkBox.Focus(); return; }

        _sending = true;
        SendButton.IsEnabled = false;
        SendLabel.Text = "A obter informação…";
        try
        {
            SendLabel.Text = "A verificar o vídeo…";
            var (link, error) = await LinkMeta.BuildAsync(uri, CancellationToken.None);
            if (link == null) { ShowToast(error ?? "Link inválido.", 7); return; } // não é adicionado
            if (_server.UsbStorage is var (_, usbFree) && link.SizeBytes > usbFree)
                ShowToast($"Atenção: o vídeo (≈ {LinkItem.FormatSize(link.SizeBytes)}) pode não caber no armazenamento USB da TV ({LinkItem.FormatSize(usbFree)} livres).", 7);
            _store.Add(link);
            _preparer.Enqueue(link.Id);
            var where = PlaceOnTv([link.Id]);
            LinkBox.Clear();
            ShowToast(link.Convert
                ? $"A enviar: {link.Title}{where} — está em {link.Codec?.ToUpperInvariant()}, o PC converte para H.264 antes de enviar."
                : $"A enviar: {link.Title}{where}", link.Convert ? 6 : 4);
            if (OpenOnSendToggle.IsChecked == true && !TvAppOpen) await OpenTvAppAsync();
        }
        catch (Exception ex)
        {
            Log.Write("enviar: " + ex);
            ShowToast("Não foi possível enviar: " + ex.Message);
        }
        finally
        {
            _sending = false;
            SendButton.IsEnabled = true;
            SendLabel.Text = "Enviar para a TV";
            LinkBox.Focus();
        }
    }

    // ================= vídeos do PC (separador próprio; vários de uma vez) =================

    private readonly ObservableCollection<PickedFile> _picked = [];
    private readonly SemaphoreSlim _analyzeGate = new(2); // analisa 2 ficheiros de cada vez
    private bool _autoSendPicked;

    private void Tab_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || LinkPanel == null) return;
        bool files = TabFiles.IsChecked == true;
        LinkPanel.Visibility = files ? Visibility.Collapsed : Visibility.Visible;
        FilesPanel.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        if (!files) LinkBox.Focus();
        UpdatePickUi();
    }

    private void Files_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Escolher vídeos para enviar para a TV",
            Multiselect = true,
            Filter = "Vídeos|" + string.Join(";", LinkMeta.VideoExtensions.Select(x => "*" + x)) + "|Todos os ficheiros|*.*",
            InitialDirectory = _settings.LastFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        };
        if (dlg.ShowDialog(this) == true) AddPicked(dlg.FileNames);
    }

    private void DropZone_Click(object sender, MouseButtonEventArgs e) => Files_Click(sender, e);

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        // pastas: os vídeos lá dentro
        var files = paths.SelectMany<string, string>(p => System.IO.Directory.Exists(p)
            ? System.IO.Directory.EnumerateFiles(p, "*", System.IO.SearchOption.AllDirectories).Where(LinkMeta.IsVideoFile).OrderBy(f => f)
            : [p]).ToList();
        AddPicked(files);
    }

    /// <summary>Junta vídeos à lista do separador "Vídeos do PC" e analisa-os (formato, tamanho, legendas).</summary>
    private void AddPicked(IReadOnlyList<string> files)
    {
        TabFiles.IsChecked = true;
        var videos = files.Where(LinkMeta.IsVideoFile).ToList();
        if (videos.Count == 0) { ShowToast(files.Count == 0 ? "Nenhum ficheiro." : "Estes ficheiros não são vídeos (.mkv, .mp4, .avi…)."); return; }
        _settings.LastFolder = System.IO.Path.GetDirectoryName(videos[0]);
        _settings.Save();
        int skipped = 0;
        foreach (var v in videos)
        {
            if (_picked.Any(x => x.Path.Equals(v, StringComparison.OrdinalIgnoreCase))) { skipped++; continue; }
            PickedFile pf;
            try { pf = new PickedFile(v); } catch (Exception ex) { ShowToast($"{System.IO.Path.GetFileName(v)}: {ex.Message}"); continue; }
            _picked.Add(pf);
            _ = AnalyzeAsync(pf);
        }
        if (skipped > 0) ShowToast(skipped == 1 ? "Esse vídeo já está na lista." : $"{skipped} vídeos já estavam na lista.");
        UpdatePickUi();
    }

    private async Task AnalyzeAsync(PickedFile pf)
    {
        await _analyzeGate.WaitAsync();
        try
        {
            if (!_picked.Contains(pf)) return; // tirado da lista entretanto
            var (link, error, plan) = await LinkMeta.BuildFromFileAsync(pf.Path, CancellationToken.None);
            pf.SetResult(link, error, plan);
        }
        catch (Exception ex)
        {
            Log.Write("analisar " + pf.Path + ": " + ex);
            pf.SetResult(null, ex.Message, null);
        }
        finally { _analyzeGate.Release(); }
        UpdatePickUi();
        if (_autoSendPicked && _picked.All(x => !x.Analyzing)) { _autoSendPicked = false; PickSend_Click(this, new RoutedEventArgs()); }
    }

    private void PickRemove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is PickedFile pf) { _picked.Remove(pf); UpdatePickUi(); }
    }

    /// <summary>Espaço que os vídeos já em fila (ainda não na pen) vão ocupar.</summary>
    private long QueuedBytes => _store.All.Where(l => l.Status is LinkStatus.Preparing or LinkStatus.Ready).Sum(l => Math.Max(0, l.SizeBytes));

    /// <summary>Resumo, barra do espaço na pen (usado · já na fila · estes vídeos) e se cabe tudo.</summary>
    private void UpdatePickUi()
    {
        if (PickList == null) return;
        bool any = _picked.Count > 0;
        DropZone.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        PickScroll.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        PickBadge.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        PickBadgeText.Text = _picked.Count.ToString();

        var ok = _picked.Where(x => x.Link != null).ToList();
        int analyzing = _picked.Count(x => x.Analyzing), failed = _picked.Count(x => x.Error != null);
        long pick = _picked.Where(x => x.Error == null).Sum(x => x.Bytes), queued = QueuedBytes;

        PickSummary.Text = !any ? "Nenhum vídeo escolhido"
            : $"{_picked.Count} {(_picked.Count == 1 ? "vídeo" : "vídeos")} · {LinkItem.FormatSize(pick)}"
              + (analyzing > 0 ? $" · a analisar {analyzing}…" : "") + (failed > 0 ? $" · {failed} com erro" : "");

        bool fits = true;
        string? warn = null;
        if (_server.UsbStorage is var (total, free) && total > 0)
        {
            long used = total - free, after = free - queued - pick;
            fits = after >= 0;
            PickSpace.Text = $"USB da TV: {LinkItem.FormatSize(free)} livres de {LinkItem.FormatSize(total)}"
                             + (queued > 0 ? $" · {LinkItem.FormatSize(queued)} já na fila" : "")
                             + (any && fits ? $" · ficam {LinkItem.FormatSize(after)}" : "");
            double t = total;
            SpaceUsedCol.Width = new GridLength(used / t, GridUnitType.Star);
            SpaceQueuedCol.Width = new GridLength(Math.Min(queued, Math.Max(0, free)) / t, GridUnitType.Star);
            SpacePickCol.Width = new GridLength(Math.Min(pick, Math.Max(0, free - queued)) / t, GridUnitType.Star);
            SpaceFreeCol.Width = new GridLength(Math.Max(0, after) / t, GridUnitType.Star);
            SpacePickFill.Background = fits ? (Brush)FindResource("AccentBrush") : (Brush)FindResource("DangerGradient");
            SpaceBar.Visibility = Visibility.Visible;
            if (!fits) warn = $"Não cabe no USB: faltam {LinkItem.FormatSize(-after)}. Tira alguns vídeos da lista (ou apaga vídeos do USB).";
            long room = Math.Max(0, free - queued);
            foreach (var x in _picked)
                x.SetSpaceError(x.Error == null && !x.Analyzing && x.Bytes > room
                    ? $"Não cabe: {LinkItem.FormatSize(x.Bytes)}, só há {LinkItem.FormatSize(room)} livres no USB" : null);
        }
        else
        {
            PickSpace.Text = "Espaço no USB: desconhecido";
            foreach (var x in _picked) x.SetSpaceError(null);
            SpaceBar.Visibility = Visibility.Collapsed;
            if (any) warn = "Abre a app mysamsung na TV (com a pen ou o disco ligado) para confirmar o espaço livre.";
        }
        PickWarning.Text = warn ?? "";
        PickWarning.Foreground = fits ? (Brush)FindResource("MutedBrush") : new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x8A));
        PickWarning.Visibility = warn != null ? Visibility.Visible : Visibility.Collapsed;

        PickSendButton.IsEnabled = !_sending && ok.Count > 0 && analyzing == 0 && fits;
        PickSendLabel.Text = analyzing > 0 ? "A analisar…" : ok.Count <= 1 ? "Enviar para a TV" : $"Enviar {ok.Count} vídeos";
    }

    private async void PickSend_Click(object sender, RoutedEventArgs e)
    {
        var ready = _picked.Where(x => x.Link != null).ToList();
        if (ready.Count == 0 || _picked.Any(x => x.Analyzing)) return;
        if (_server.UsbStorage is var (_, free) && ready.Sum(x => x.Bytes) + QueuedBytes > free)
        {
            ShowToast("Estes vídeos não cabem no armazenamento USB da TV.");
            return;
        }
        foreach (var pf in ready)
        {
            // o mais antigo primeiro na fila (fica no fim da lista, que mostra o mais recente primeiro)
            _store.Add(pf.Link! with { AddedUtc = DateTime.UtcNow });
            _preparer.Enqueue(pf.Link!.Id);
            _picked.Remove(pf);
            await Task.Delay(5);
        }
        var where = PlaceOnTv(ready.Select(x => x.Link!.Id).ToList());
        UpdatePickUi();
        ShowToast(ready.Count == 1 ? $"A enviar: {ready[0].Link!.Title}{where}" : $"A enviar {ready.Count} vídeos do PC{where} — um de cada vez.");
        if (OpenOnSendToggle.IsChecked == true && !TvAppOpen) await OpenTvAppAsync();
    }

    // ================= pasta na TV para os vídeos enviados =================

    /// <summary>Opção da lista "Pasta na TV" (Id null = início).</summary>
    private sealed record FolderChoice(string? Id, string Name)
    {
        public override string ToString() => Name; // o estilo da ComboBox mostra ToString()
    }

    /// <summary>Atualiza a lista com as pastas da TV, mantendo a escolha (pasta apagada → início).</summary>
    private void RefreshFolderPick()
    {
        if (FolderPick == null) return;
        var keep = (FolderPick.SelectedItem as FolderChoice)?.Id;
        var list = new List<FolderChoice> { new(null, "Início (sem pasta)") };
        list.AddRange(_library.View().Folders.Select(f => new FolderChoice(f.Id, f.Name)));
        if (FolderPick.ItemsSource is List<FolderChoice> old && old.SequenceEqual(list)) return;
        FolderPick.ItemsSource = list;
        FolderPick.SelectedItem = list.FirstOrDefault(c => c.Id == keep) ?? list[0];
    }

    /// <summary>
    /// Põe os vídeos na pasta escolhida: a TV aplica a mudança mesmo antes de os vídeos chegarem.
    /// Uma pasta com PIN também serve — quem escolhe no PC não precisa do PIN. Devolve " → pasta «X»" (ou "").
    /// </summary>
    private string PlaceOnTv(List<string> ids)
    {
        if (FolderPick?.SelectedItem is not FolderChoice { Id: { } fid } c || ids.Count == 0) return "";
        _library.Enqueue(new TvOp(0, "move", Ids: ids, Folder: fid));
        return $" → pasta «{c.Name}»";
    }

    private void OpenOnSend_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _settings.OpenOnSend = OpenOnSendToggle.IsChecked == true;
        _settings.Save();
    }

    // ================= tiles =================

    /// <summary>Sincroniza os tiles com a lista sem os recriar (o progresso muda várias vezes por segundo).</summary>
    private void RefreshTiles()
    {
        var all = _store.All.Where(l => !l.HiddenOnPc).ToList();
        var ids = all.Select(l => l.Id).ToHashSet();
        for (int i = _items.Count - 1; i >= 0; i--) if (!ids.Contains(_items[i].Link.Id)) _items.RemoveAt(i);
        for (int i = 0; i < all.Count; i++)
        {
            var existing = _items.FirstOrDefault(x => x.Link.Id == all[i].Id);
            if (existing == null) _items.Insert(Math.Min(i, _items.Count), new LinkItem(all[i]));
            else if (!ReferenceEquals(existing.Link, all[i])) existing.Update(all[i]);
        }
        CountText.Text = _items.Count.ToString();
        ClearListButton.Visibility = _items.Any(x => x.Link.Status is LinkStatus.OnTv or LinkStatus.Failed) ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is LinkItem item) await PlayOnTvAsync(item);
    }

    private async void Tile_Open(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is LinkItem item) await PlayOnTvAsync(item);
    }

    /// <summary>
    /// Play no tile: a TV abre este vídeo. O pedido é entregue à app da TV na próxima consulta (~3 s);
    /// se a app estiver fechada, abre-a primeiro (e ela apanha o pedido ao arrancar).
    /// </summary>
    private async Task PlayOnTvAsync(LinkItem item)
    {
        if (!item.IsOnTv) { ShowToast("Este vídeo ainda não chegou ao USB da TV (" + item.StatusText + ")."); return; }
        _server.RequestPlay(item.Link.Id);
        if (TvAppOpen)
        {
            ShowToast($"A abrir na TV: {item.Title}");
            return;
        }
        ShowToast($"A abrir a app na TV e o vídeo: {item.Title}");
        await OpenTvAppAsync();
    }

    // ---------- apagar (com confirmação) ----------

    private LinkItem? _pendingDelete;
    private Action? _confirmAction;

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not LinkItem item) return;
        _pendingDelete = item;
        _confirmAction = null;
        ConfirmHead.Text = "Apagar este vídeo?";
        ConfirmYesText.Text = "Apagar";
        ConfirmTitle.Text = item.Title;
        ConfirmDetail.Text = item.Link.Status switch
        {
            LinkStatus.OnTv when _library.IsMoved(item.Link.Id) => "Sai só da lista do PC: na TV é um filme da pasta Movies e fica lá (apaga-se no cartão dele, no separador TV).",
            LinkStatus.OnTv => $"Também é apagado do USB da TV ({item.Size}).",
            LinkStatus.Preparing => "A preparação no PC é cancelada.",
            LinkStatus.Ready => "O envio para a TV é cancelado.",
            _ => "Sai da lista no PC e na TV.",
        };
        ConfirmOverlay.Visibility = Visibility.Visible;
        ConfirmNo.Focus(); // Enter não apaga por engano
    }

    private void ConfirmYes_Click(object sender, RoutedEventArgs e)
    {
        var item = _pendingDelete;
        var action = _confirmAction;
        CloseConfirm();
        if (action != null) { action(); return; }
        if (item != null && _store.Remove(item.Link.Id)) ShowToast($"Apagado: {item.Title}");
    }

    /// <summary>
    /// Limpar a lista "Vídeos enviados": os que já estão na TV saem só desta lista (apagar da lista apagaria da pen —
    /// aqui não: continuam na TV e no separador "Como na TV"); os que falharam saem. Os que estão a caminho ficam.
    /// </summary>
    private void ClearList_Click(object sender, RoutedEventArgs e)
    {
        var onTv = _items.Where(x => x.Link.Status == LinkStatus.OnTv).Select(x => x.Link.Id).ToList();
        var failed = _items.Where(x => x.Link.Status == LinkStatus.Failed).Select(x => x.Link.Id).ToList();
        if (onTv.Count + failed.Count == 0) return;
        _pendingDelete = null;
        _confirmAction = () =>
        {
            foreach (var id in onTv) _store.Modify(id, l => l with { HiddenOnPc = true });
            foreach (var id in failed) _store.Remove(id);
            ShowToast("Lista limpa. Os vídeos continuam na TV (vê-os em Como na TV).");
        };
        ConfirmHead.Text = "Limpar a lista?";
        ConfirmYesText.Text = "Limpar";
        ConfirmTitle.Text = (onTv.Count + failed.Count) == 1 ? "1 vídeo sai desta lista." : $"{onTv.Count + failed.Count} vídeos saem desta lista.";
        ConfirmDetail.Text = (onTv.Count > 0 ? $"Os {onTv.Count} que já estão na TV não são apagados: continuam no USB da TV e no separador Como na TV. " : "") +
                             (failed.Count > 0 ? $"{failed.Count} que falharam são retirados. " : "") +
                             "Os que ainda estão a ser preparados ou enviados ficam.";
        ConfirmOverlay.Visibility = Visibility.Visible;
        ConfirmNo.Focus();
    }

    private void ConfirmNo_Click(object sender, RoutedEventArgs e) => CloseConfirm();
    private void ConfirmOverlay_MouseDown(object sender, MouseButtonEventArgs e) => CloseConfirm(); // clicar fora = cancelar
    private void ConfirmCard_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void CloseConfirm()
    {
        _pendingDelete = null;
        _confirmAction = null;
        ConfirmOverlay.Visibility = Visibility.Collapsed;
        LinkBox.Focus();
    }

    // ================= janela =================

    private void ShowToast(string text, int seconds = 4)
    {
        ToastText.Text = text;
        Toast.Visibility = Visibility.Visible;
        _toastTimer.Interval = TimeSpan.FromSeconds(seconds);
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}

internal static class Native
{
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
