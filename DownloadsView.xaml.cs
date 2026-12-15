using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MySamsungManager;

/// <summary>Base simples para as linhas da lista (avisa a UI quando os valores mudam).</summary>
public abstract class Notifier : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected void RaiseAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}

/// <summary>Um link colado, a ser verificado (ou já verificado) antes de ir para a TV.</summary>
public sealed class DlCandidate(Uri url, bool onPc) : Notifier
{
    /// <summary>Quem descarrega: o PC (true) ou a TV (false, por omissão).</summary>
    public bool OnPc { get; private set; } = onPc;
    public string WhoText => OnPc ? "No PC" : "Na TV";
    public string WhoIcon => OnPc ? "\uE7F8" : "\uE7F4";
    public void ToggleWho() { OnPc = !OnPc; RaiseAll(); }

    private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA6));
    private static readonly Brush Bad = new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x8A));
    private static readonly Brush Good = new SolidColorBrush(Color.FromRgb(0xB0, 0xB7, 0xC6));

    public Uri Uri { get; } = url;
    public string Url => Uri.ToString();
    public bool Checking { get; private set; } = true;
    public DownloadPlan? Plan { get; private set; }
    public string? Error { get; private set; }
    /// <summary>Não cabe no disco da TV (calculado com os outros da lista).</summary>
    public string? SpaceError { get; private set; }

    public string Title => Plan?.Title ?? Uri.UnescapeDataString(System.IO.Path.GetFileName(Uri.AbsolutePath) is { Length: > 0 } n ? n : Uri.Host);
    public string SizeText => Plan != null ? LinkItem.FormatSize(Plan.Size) : "";
    public string Detail => Checking ? "A verificar o link…"
        : Error ?? SpaceError ?? (Plan!.Describe + " · " + Uri.Host.Replace("www.", "")
            + (OnPc ? " · o PC descarrega e no fim passa para a TV" + (Plan.Size > MkvSplitter.MaxPartBytes ? " em partes (a TV não grava ficheiros com mais de 2 GB) — vê-se como um filme só" : " num só ficheiro")
                    : Plan.Parts is { Count: > 1 } p ? $" · fica em {p.Count} partes no disco (a TV não grava ficheiros com mais de 2 GB) — vê-se como um filme só" : ""));
    public Brush DetailBrush => Checking ? Muted : Error != null || SpaceError != null ? Bad : Good;

    public void SetResult(DownloadPlan? plan, string? error) { Plan = plan; Error = error; Checking = false; RaiseAll(); }
    public void SetSpaceError(string? e) { if (e == SpaceError) return; SpaceError = e; RaiseAll(); }
}

/// <summary>Uma linha da lista de downloads (o estado vem da TV).</summary>
public sealed class DlRow(DlJob job) : Notifier
{
    private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0x8A, 0x93, 0xA6));
    private static readonly Brush Text = new SolidColorBrush(Color.FromRgb(0xB0, 0xB7, 0xC6));
    private static readonly Brush Ok = new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E));
    private static readonly Brush Warn = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
    private static readonly Brush Bad = new SolidColorBrush(Color.FromRgb(0xFF, 0x8A, 0x8A));
    private static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(0x7C, 0x6C, 0xF2));
    private static readonly Brush Paused = new SolidColorBrush(Color.FromRgb(0x5D, 0x65, 0x78));

    public DlJob Job { get; private set; } = job;
    /// <summary>A TV não diz nada há algum tempo (desligada ou com a app fechada): o estado é o último conhecido.</summary>
    public bool Stale { get; private set; }
    public DateTime LastKnown { get; private set; }

    public void Update(DlJob j, bool stale, DateTime lastKnown)
    {
        if (j == Job && stale == Stale && lastKnown == LastKnown) return;
        Job = j; Stale = stale; LastKnown = lastKnown;
        RaiseAll();
    }

    public string Title => Job.Title;
    public string Where => (Job.OnPc || Job.Origin == "pc" ? "Descarregado pelo PC · " : "Descarregado pela TV · ")
                           + (Job.FolderName is { } f ? $"Pasta «{f}»" : "Início") + " · " + (Job.Final ?? Job.File + "." + Job.Ext)
                           + (Job.Parts > 1 ? $" · {Job.Parts} partes" : "");

    public string Icon => Job.State switch { "done" => "", "failed" or "nospace" => "", "paused" => "", "waiting" => "", _ => "" };
    public Brush IconBrush => Job.State switch { "done" => Ok, "failed" or "nospace" => Bad, "paused" or "waiting" => Warn, _ => Accent };

    public string StateText
    {
        get
        {
            string part = Job.Parts > 1 ? $" · parte {Math.Min(Job.Parts, Job.PartsDone + 1)} de {Job.Parts}" : "";
            if (Job.OnPc)
                return Job.State switch
                {
                    "queued" => "Na fila do PC",
                    "active" => "A descarregar no PC",
                    "paused" => "Em pausa (no PC)",
                    "waiting" => (Job.Error ?? "À espera") + (Job.RetryIn is int rr ? $" · {rr} s" : ""),
                    "nospace" => (Job.Error ?? "Sem espaço no disco do PC") + (Job.RetryIn is int rn ? $" · tenta outra vez em {rn} s" : ""),
                    "verifying" => "A verificar o filme no PC…",
                    "ready" => Job.Error ?? "Descarregado — a passar para a TV",
                    "failed" => "Falhou: " + (Job.Error ?? "erro"),
                    _ => Job.State,
                };
            if (Job.Origin == "pc" && Job.State == "active") part = " · a copiar do PC para a TV" + part;
            string s = Job.State switch
            {
                "sending" => "À espera da TV — é entregue quando a app mysamsung abrir na TV",
                "queued" => "Na fila",
                "active" => "A descarregar" + part,
                "paused" => "Em pausa",
                "waiting" => (Job.Error ?? "À espera") + (Job.RetryIn is int r && !Stale ? $" · {r} s" : ""),
                "nospace" => Job.Error ?? "Sem espaço no disco",
                "verifying" => "A verificar o filme…",
                "done" => "Concluído · no disco da TV" + (Job.DoneAt is long d ? " · " + DateTimeOffset.FromUnixTimeMilliseconds(d).LocalDateTime.ToString("dd/MM HH:mm") : ""),
                "failed" => "Falhou: " + (Job.Error ?? "erro"),
                _ => Job.State,
            };
            if (TvOff && Job.State is "active" or "queued" or "verifying" or "waiting")
                s = $"TV desligada ou app fechada — continua quando a app abrir (último estado às {LastKnown.ToLocalTime():HH:mm})";
            return s;
        }
    }
    public Brush StateBrush => TvOff && Job.Pending ? Warn : Job.State switch
    {
        "done" => Ok, "failed" or "nospace" => Bad, "paused" or "waiting" or "sending" => Warn, _ => Text,
    };
    /// <summary>Downloads do PC não dependem da TV estar ligada.</summary>
    private bool TvOff => Stale && !Job.OnPc;

    public double Progress => Job.Total > 0 ? Math.Min(1, (double)Job.Got / Job.Total) : 0;
    public Visibility BarVisibility => Job.State == "done" ? Visibility.Collapsed : Visibility.Visible;
    public Brush BarBrush => Job.State is "paused" or "waiting" or "failed" or "nospace" || TvOff ? Paused : Accent;

    public string Nums
    {
        get
        {
            if (Job.State == "done") return LinkItem.FormatSize(Job.Total);
            var s = $"{LinkItem.FormatSize(Math.Min(Job.Got, Job.Total))} de {LinkItem.FormatSize(Job.Total)} · {Math.Floor(Progress * 100):0}%";
            if (Job.State == "active" && Job.Speed > 0 && !TvOff)
                s += $" · {FormatSpeed(Job.Speed)} · {FormatEta((Job.Total - Job.Got) / (double)Job.Speed)}";
            return s;
        }
    }

    public static string FormatSpeed(long b) => b >= 1 << 20 ? $"{b / 1048576.0:0.0} MB/s" : $"{Math.Max(1, b / 1024)} KB/s";
    public static string FormatEta(double sec)
    {
        if (!(sec > 0) || double.IsInfinity(sec)) return "";
        if (sec < 60) return "falta menos de 1 min";
        int m = (int)Math.Round(sec / 60);
        return m < 60 ? $"faltam {m} min" : $"faltam {m / 60} h {m % 60:00} min";
    }

    // botão principal: pausar · retomar · tentar outra vez · ver na TV
    public string MainAction => Job.State switch
    {
        "paused" => "resume", "failed" => "retry", "done" => "play", "verifying" or "sending" or "ready" => "", _ => "pause",
    };
    public string MainText => MainAction switch { "resume" => "Retomar", "retry" => "Tentar outra vez", "play" => "Ver na TV", _ => "Pausar" };
    public string MainIcon => MainAction switch { "resume" => "", "retry" => "", "play" => "", _ => "" };
    public string MainTip => MainAction switch
    {
        "resume" => "Continua o download", "retry" => "Volta a tentar o download", "play" => "Abre o filme na TV", _ => "Pausa o download (fica o que já veio)",
    };
    public Visibility MainVisibility => MainAction == "" ? Visibility.Collapsed : Visibility.Visible;

    public string DeleteText => Job.State == "done" ? "Tirar da lista" : "Apagar";
    public string DeleteIcon => Job.State == "done" ? "" : "";
    public string DeleteTip => Job.State == "done" ? "Tira da lista (o filme fica no disco da TV)" : "Pára o download e apaga do disco o que já veio";
    public Visibility DeleteVisibility => Job.State is "verifying" or "ready" ? Visibility.Collapsed : Visibility.Visible;
}

public partial class DownloadsView : UserControl
{
    private TvDownloads _dl = null!;
    private PcDownloads _pc = null!;
    private TvLibrary _lib = null!;
    private ManagerServer _server = null!;
    private AppSettings _settings = null!;
    private Action<string, int> _toast = (_, _) => { };
    private Action<string, string, string, string, Action> _confirm = (_, _, _, _, _) => { };
    private Func<bool> _tvAppOpen = () => false;
    private Func<Task> _openTvApp = () => Task.CompletedTask;
    private Action<string, string> _play = (_, _) => { };

    private readonly ObservableCollection<DlCandidate> _cands = [];
    private readonly ObservableCollection<DlRow> _rows = [];
    private readonly SemaphoreSlim _probeGate = new(3);

    public DownloadsView()
    {
        InitializeComponent();
        CandList.ItemsSource = _cands;
        Rows.ItemsSource = _rows;
    }

    /// <param name="confirm">(título, nome, detalhe, texto do botão, ação) — a confirmação da janela</param>
    /// <param name="play">(id do filme na TV, título) — abre o filme na TV</param>
    public void Init(TvDownloads dl, PcDownloads pc, TvLibrary lib, ManagerServer server, AppSettings settings, Action<string, int> toast,
        Action<string, string, string, string, Action> confirm, Func<bool> tvAppOpen, Func<Task> openTvApp, Action<string, string> play)
    {
        _dl = dl; _pc = pc; _lib = lib; _server = server; _settings = settings; _toast = toast; _confirm = confirm;
        _tvAppOpen = tvAppOpen; _openTvApp = openTvApp; _play = play;
        AutoOpenToggle.IsChecked = settings.OpenForDownloads;
        RefreshFolders();
        Refresh();
    }

    // ================= links novos =================

    private void LinksBox_TextChanged(object sender, TextChangedEventArgs e) =>
        LinksPlaceholder.Visibility = LinksBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void LinksBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { e.Handled = true; Check_Click(sender, e); }
    }

    private void Check_Click(object sender, RoutedEventArgs e)
    {
        var urls = DownloadProbe.ParseMany(LinksBox.Text);
        if (urls.Count == 0) { _toast(LinksBox.Text.Trim().Length == 0 ? "Cola primeiro os links (um por linha)." : "Não encontrei links http/https no texto.", 4); LinksBox.Focus(); return; }
        int dup = 0;
        foreach (var u in urls)
        {
            if (_cands.Any(c => c.Url == u.ToString())) { dup++; continue; }
            var c = new DlCandidate(u, WhoPc.IsChecked == true);
            _cands.Add(c);
            _ = ProbeAsync(c);
        }
        LinksBox.Clear();
        if (dup > 0) _toast(dup == 1 ? "Esse link já está na lista." : $"{dup} links já estavam na lista.", 4);
        UpdateCandidates();
    }

    private async Task ProbeAsync(DlCandidate c)
    {
        await _probeGate.WaitAsync();
        try
        {
            if (!_cands.Contains(c)) return;
            var (plan, err) = await DownloadProbe.ProbeAsync(c.Uri, CancellationToken.None);
            c.SetResult(plan, err);
            if (err != null) Log.Write($"download: {c.Url} — {err}");
        }
        catch (Exception ex)
        {
            Log.Write("download: verificar " + c.Url + ": " + ex);
            c.SetResult(null, "Não consegui verificar o link (" + ex.Message + ").");
        }
        finally { _probeGate.Release(); }
        UpdateCandidates();
    }

    private void CandWho_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is DlCandidate c) { c.ToggleWho(); UpdateCandidates(); }
    }

    private void CandRemove_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is DlCandidate c) { _cands.Remove(c); UpdateCandidates(); }
    }

    /// <summary>Espaço livre no disco da TV (o que a TV disse por último).</summary>
    private long? Free => _dl.Free ?? (_server.UsbStorage is var (_, f) ? f : null);
    /// <summary>O que os downloads por acabar ainda vão ocupar.</summary>
    private long Reserved => _dl.View().Where(j => j.Pending).Sum(j => Math.Max(0, j.Total - j.Got)) + _pc.ReservedOnTv;

    /// <summary>Espaço: cada link tem de caber, contando com os que estão antes dele e com os downloads por acabar.</summary>
    private void UpdateCandidates()
    {
        bool any = _cands.Count > 0;
        CandScroll.Visibility = SendRow.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        if (!any) return;
        const long margin = 200L << 20;
        long? free = Free;
        long reserved = Reserved, sum = 0, pcSum = 0;
        long pcFree = 0;
        try { System.IO.Directory.CreateDirectory(PcDownloads.Dir); pcFree = new System.IO.DriveInfo(System.IO.Path.GetPathRoot(PcDownloads.Dir)!).AvailableFreeSpace; } catch { }
        int checking = _cands.Count(c => c.Checking), ok = 0, bad = 0;
        foreach (var c in _cands)
        {
            if (c.Plan == null) { c.SetSpaceError(null); continue; }
            if (free is long fr && reserved + sum + c.Plan.Size + margin > fr)
                c.SetSpaceError($"Não cabe no disco da TV: precisa de {LinkItem.FormatSize(c.Plan.Size)}, ficam livres {LinkItem.FormatSize(Math.Max(0, fr - reserved - sum - margin))}");
            else if (c.OnPc && pcSum + c.Plan.Size + margin > pcFree)
                c.SetSpaceError($"Não cabe no disco do PC: precisa de {LinkItem.FormatSize(c.Plan.Size)}, ficam livres {LinkItem.FormatSize(Math.Max(0, pcFree - pcSum - margin))}");
            else { c.SetSpaceError(null); sum += c.Plan.Size; if (c.OnPc) pcSum += c.Plan.Size; ok++; }
        }
        bad = _cands.Count(c => !c.Checking && (c.Error != null || c.SpaceError != null));

        string? warn = null;
        if (free is long f)
            SpaceText.Text = $"Disco da TV: {LinkItem.FormatSize(f)} livres" + (reserved > 0 ? $" · {LinkItem.FormatSize(reserved)} para downloads já na fila" : "")
                             + (sum > 0 ? $" · estes: {LinkItem.FormatSize(sum)} · ficam {LinkItem.FormatSize(Math.Max(0, f - reserved - sum))}" : "");
        else
        {
            SpaceText.Text = "Espaço no disco da TV: desconhecido";
            warn = "Abre a app mysamsung na TV (com o disco ligado) para confirmar o espaço livre antes de descarregar.";
        }
        if (bad > 0 && warn == null) warn = bad == 1 ? "Um link não pode ser descarregado (vê a razão na lista) — tira-o ou envia os outros."
                                                     : $"{bad} links não podem ser descarregados (vê a razão na lista).";
        SpaceWarn.Text = warn ?? "";
        SpaceWarn.Visibility = warn != null ? Visibility.Visible : Visibility.Collapsed;
        SendButton.IsEnabled = checking == 0 && ok > 0 && free != null;
        int onPc = _cands.Count(c => c.Plan != null && c.SpaceError == null && c.OnPc);
        string who = onPc == 0 ? "na TV" : onPc == ok ? "no PC" : "";
        SendLabel.Text = checking > 0 ? $"A verificar {checking}…" : ok <= 1 ? $"Descarregar {who}".Trim() : $"Descarregar {ok} {who}".Trim();
    }

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        UpdateCandidates();
        var ready = _cands.Where(c => c.Plan != null && c.SpaceError == null).ToList();
        if (ready.Count == 0 || Free == null) return;
        var choice = FolderPick.SelectedItem as FolderChoice;
        foreach (var c in ready)
        {
            if (c.OnPc) _pc.Add(c.Plan!, choice?.Id, choice?.Id == null ? null : choice.Name);
            else _dl.Add(c.Plan!, choice?.Id, choice?.Id == null ? null : choice.Name);
            _cands.Remove(c);
        }
        UpdateCandidates();
        string where = choice?.Id == null ? "" : $" → pasta «{choice.Name}»";
        int nPc = ready.Count(c => c.OnPc), nTv = ready.Count - nPc;
        _toast(ready.Count == 1 ? (nPc == 1 ? $"A descarregar no PC: {ready[0].Plan!.Title}{where}" : $"Enviado para a TV: {ready[0].Plan!.Title}{where}")
            : $"{ready.Count} downloads ({(nTv > 0 ? nTv + " na TV" : "")}{(nTv > 0 && nPc > 0 ? ", " : "")}{(nPc > 0 ? nPc + " no PC" : "")}){where}.", 5);
        if (nTv > 0 && !_tvAppOpen() && _settings.OpenOnSend) await _openTvApp();
    }

    // ================= pasta na TV =================

    private sealed record FolderChoice(string? Id, string Name)
    {
        public override string ToString() => Name;
    }

    public void RefreshFolders()
    {
        var keep = (FolderPick.SelectedItem as FolderChoice)?.Id;
        var list = new List<FolderChoice> { new(null, "Início (sem pasta)") };
        list.AddRange(_lib.View().Folders.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).Select(f => new FolderChoice(f.Id, f.Name)));
        if (FolderPick.ItemsSource is List<FolderChoice> old && old.SequenceEqual(list)) return;
        FolderPick.ItemsSource = list;
        FolderPick.SelectedItem = list.FirstOrDefault(c => c.Id == keep) ?? list[0];
    }

    // ================= lista =================

    /// <summary>A TV conta como vão os downloads de ~1 em 1 s: sem notícias há 12 s, está desligada ou com a app fechada.</summary>
    private bool TvStale => DateTime.UtcNow - _dl.ReceivedUtc > TimeSpan.FromSeconds(12);

    /// <summary>Sincroniza as linhas com o estado (sem as recriar: o progresso muda a cada segundo).</summary>
    public void Refresh()
    {
        if (_dl == null) return;
        var jobs = _dl.View();
        var tvIds = jobs.Select(j => j.Id).ToHashSet();
        jobs.AddRange(_pc.View().Where(j => !tvIds.Contains(j.Id)));
        // mais recentes primeiro
        jobs = jobs.OrderByDescending(j => j.Added).ToList();
        bool stale = TvStale;
        var lastKnown = _dl.LastKnownUtc;
        var ids = jobs.Select(j => j.Id).ToHashSet();
        for (int i = _rows.Count - 1; i >= 0; i--) if (!ids.Contains(_rows[i].Job.Id)) _rows.RemoveAt(i);
        for (int i = 0; i < jobs.Count; i++)
        {
            int at = -1;
            for (int k = 0; k < _rows.Count; k++) if (_rows[k].Job.Id == jobs[i].Id) { at = k; break; }
            if (at < 0) { var r = new DlRow(jobs[i]); r.Update(jobs[i], stale, lastKnown); _rows.Insert(Math.Min(i, _rows.Count), r); }
            else
            {
                if (at != i) _rows.Move(at, Math.Min(i, _rows.Count - 1));
                _rows[Math.Min(i, _rows.Count - 1)].Update(jobs[i], stale, lastKnown);
            }
        }
        CountText.Text = _rows.Count.ToString();
        EmptyState.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PauseAllButton.IsEnabled = jobs.Any(j => j.Pending && j.State is not ("paused" or "sending" or "verifying" or "ready"));
        ResumeAllButton.IsEnabled = jobs.Any(j => j.State == "paused");
        ClearButton.IsEnabled = jobs.Any(j => j.State == "done");

        int active = jobs.Count(j => j.State == "active");
        long speed = jobs.Where(j => j.State == "active").Sum(j => j.Speed);
        int pcActive = jobs.Count(j => j.OnPc && j.State == "active");
        long pcSpeed = jobs.Where(j => j.OnPc && j.State == "active").Sum(j => j.Speed);
        active -= pcActive; speed -= pcSpeed;
        TvText.Text = (pcActive > 0 ? $"PC: {pcActive} a descarregar · {DlRow.FormatSpeed(pcSpeed)}   " : "") + (_dl.PendingCommands > 0 && stale ? $"{_dl.PendingCommands} {(_dl.PendingCommands == 1 ? "pedido" : "pedidos")} à espera da app na TV"
                    : stale ? (jobs.Any(j => j.Pending) ? "TV desligada ou app fechada" : "")
                    : active > 0 ? $"TV: {active} a descarregar · {DlRow.FormatSpeed(speed)}" : "");
        if (_cands.Count > 0) UpdateCandidates();
    }

    /// <summary>Chamado de 2 em 2 s (estado "TV desligada" e contagens).</summary>
    public void Tick() { if (IsVisible) Refresh(); }

    // ================= ações =================

    private void RowMain_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not DlRow r) return;
        var j = r.Job;
        if (j.OnPc)
        {
            switch (r.MainAction) { case "pause": _pc.Pause(j.Id); break; case "resume": _pc.Resume(j.Id); break; case "retry": _pc.Retry(j.Id); break; }
            return;
        }
        switch (r.MainAction)
        {
            case "pause": _dl.Enqueue("pause", j.Id); break;
            case "resume": _dl.Enqueue("resume", j.Id); break;
            case "retry": _dl.Enqueue("retry", j.Id); break;
            case "play":
                if (j.MovieId != null) _play(j.MovieId, j.Title);
                break;
        }
        if (!_tvAppOpen() && r.MainAction is "pause" or "resume" or "retry")
            _toast("A app da TV está fechada: o pedido é entregue quando ela abrir.", 5);
    }

    private void RowDelete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not DlRow r) return;
        var j = r.Job;
        if (j.State == "done") { _dl.Enqueue("delete", j.Id); return; }
        _confirm("Apagar este download?", j.Title,
            j.OnPc ? $"O download pára e o que já veio para o PC ({LinkItem.FormatSize(j.Got)}) é apagado. Não dá para desfazer."
            : j.State == "sending" ? "Ainda não chegou à TV: deixa de ser enviado."
                : $"O download pára na TV e o que já foi descarregado ({LinkItem.FormatSize(j.Got)}) é apagado do disco. Não dá para desfazer.",
            "Apagar", () => { if (j.OnPc) _pc.Delete(j.Id); else _dl.Enqueue("delete", j.Id); _toast("Download apagado: " + j.Title, 4); });
    }

    private void PauseAll_Click(object sender, RoutedEventArgs e) { _dl.Enqueue("pauseall"); _pc.PauseAll(); _toast("Todos os downloads em pausa.", 3); }
    private void ResumeAll_Click(object sender, RoutedEventArgs e) { _dl.Enqueue("resumeall"); _pc.ResumeAll(); _toast("Downloads retomados.", 3); }
    private void Clear_Click(object sender, RoutedEventArgs e) { _dl.Enqueue("clear"); _toast("Lista limpa — os filmes ficam no disco da TV.", 4); }

    private void AutoOpen_Changed(object sender, RoutedEventArgs e)
    {
        if (_settings == null) return;
        _settings.OpenForDownloads = AutoOpenToggle.IsChecked == true;
        _settings.Save();
    }
}
