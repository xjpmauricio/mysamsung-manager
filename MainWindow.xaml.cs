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
        _preparer = new Preparer(_store);
        _server = new ManagerServer(_store, _preparer);
        Tiles.ItemsSource = _items;
        _store.Changed += () => Dispatcher.BeginInvoke(RefreshTiles); // pode vir da thread do servidor (a TV apagou)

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
        RefreshTiles();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); Toast.Visibility = Visibility.Collapsed; };
        _statusTimer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Normal, (_, _) => UpdateTvStatus(), Dispatcher);

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int dark = 1, round = 2;
            Native.DwmSetWindowAttribute(hwnd, 20, ref dark, 4);
            Native.DwmSetWindowAttribute(hwnd, 33, ref round, 4);
        };
        StateChanged += (_, _) =>
        {
            Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            MaxButton.Content = WindowState == WindowState.Maximized ? "" : "";
        };
        Loaded += async (_, _) =>
        {
            LinkBox.Focus();
            _statusTimer.Start();
            await FindTvAsync();
        };
        Closed += (_, _) => { _server.Dispose(); _preparer.Dispose(); };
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
            UsbLabel.Text = "Pen USB da TV";
            UsbLabel.Foreground = (Brush)FindResource("TextBrush");
            UsbNums.Text = $"{LinkItem.FormatSize(total - free)} de {LinkItem.FormatSize(total)} · {LinkItem.FormatSize(free)} livres";
            double frac = total > 0 ? (double)(total - free) / total : 0;
            UsbBar.Value = Math.Max(0.01, frac);
            UsbBar.Foreground = frac > 0.9 ? (Brush)FindResource("DangerGradient") : (Brush)FindResource("AccentBrush");
        }
        else if (TvAppOpen)
        {
            UsbBox.Visibility = Visibility.Visible;
            UsbLabel.Text = "Sem pen USB na TV";
            UsbLabel.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x8A));
            UsbNums.Text = "liga uma pen à TV";
            UsbBar.Value = 0;
        }
        else UsbBox.Visibility = Visibility.Collapsed;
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
                ShowToast($"Atenção: o vídeo (≈ {LinkItem.FormatSize(link.SizeBytes)}) pode não caber na pen da TV ({LinkItem.FormatSize(usbFree)} livres).", 7);
            _store.Add(link);
            _preparer.Enqueue(link.Id);
            LinkBox.Clear();
            ShowToast(link.Convert
                ? $"A enviar: {link.Title} — está em {link.Codec?.ToUpperInvariant()}, o PC converte para H.264 antes de enviar."
                : $"A enviar: {link.Title}", link.Convert ? 6 : 4);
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
        var all = _store.All;
        var ids = all.Select(l => l.Id).ToHashSet();
        for (int i = _items.Count - 1; i >= 0; i--) if (!ids.Contains(_items[i].Link.Id)) _items.RemoveAt(i);
        for (int i = 0; i < all.Count; i++)
        {
            var existing = _items.FirstOrDefault(x => x.Link.Id == all[i].Id);
            if (existing == null) _items.Insert(Math.Min(i, _items.Count), new LinkItem(all[i]));
            else if (!ReferenceEquals(existing.Link, all[i])) existing.Update(all[i]);
        }
        CountText.Text = _items.Count.ToString();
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
        if (!item.IsOnTv) { ShowToast("Este vídeo ainda não chegou à pen da TV (" + item.StatusText + ")."); return; }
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

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not LinkItem item) return;
        _pendingDelete = item;
        ConfirmTitle.Text = item.Title;
        ConfirmDetail.Text = item.Link.Status switch
        {
            LinkStatus.OnTv => $"Também é apagado da pen USB da TV ({item.Size}).",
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
        CloseConfirm();
        if (item != null && _store.Remove(item.Link.Id)) ShowToast($"Apagado: {item.Title}");
    }

    private void ConfirmNo_Click(object sender, RoutedEventArgs e) => CloseConfirm();
    private void ConfirmOverlay_MouseDown(object sender, MouseButtonEventArgs e) => CloseConfirm(); // clicar fora = cancelar
    private void ConfirmCard_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void CloseConfirm()
    {
        _pendingDelete = null;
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
