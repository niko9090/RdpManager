using System.Runtime.CompilerServices;
using RdpManager.Core;
using RdpManager.Linux.Features;
using RdpManager.Linux.Sessions;
using RdpManager.Platform.Linux;

namespace RdpManager.Linux.ViewModels;

// Blocco B: sincronizzazione, VPN, spazi di lavoro, schede, finestre, tocco, aggiornamenti.
// I comandi sono creati al primo uso (così non serve toccare il costruttore, condiviso con il blocco A);
// il nome delle proprietà è quello legato alle voci di Menus/MainMenu.axaml.
public sealed partial class MainWindowViewModel
{
    private readonly Dictionary<string, RelayCommand> _bCommands = [];
    private bool _bHooked;
    private IShellUi _ui = new NullShellUi();
    private ShortcutMap _shortcuts = new();
    private bool _isFullScreen, _sidebarVisible = true, _sidebarHover, _sidebarPinned = true, _touchSeen;
    private SessionTabViewModel? _splitLeft, _splitRight;
    private SyncService? _sync;
    private SyncOutcome? _lastSync;
    private bool _syncApplying, _syncWasOffline, _autoSync;
    private Timer? _syncDelay, _syncPoll;
    private readonly AutoUpdatePlanner _updatePlanner = new();
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>Le finestre e le operazioni di sistema del blocco B (impostata all'avvio dall'interfaccia).</summary>
    public IShellUi Ui
    {
        get => _ui;
        set => _ui = value ?? new NullShellUi();
    }

    /// <summary>Programmi per tasti e foto verso la sessione.</summary>
    public RemoteInput Input { get; set; } = new();

    /// <summary>Crea il gestore VPN (nelle prove si sostituisce).</summary>
    public Func<LinuxWireGuard> VpnFactory { get; set; } = () => LinuxPlatformInit.Vpn;

    /// <summary>Controllo degli aggiornamenti (nelle prove si sostituisce); di norma interroga GitHub.</summary>
    public Func<CancellationToken, Task<UpdateCheckResult>> UpdateCheck { get; set; } =
        ct => UpdateChecker.CheckAsync(SharedHttp, AppInfo.Version, TimeSpan.FromSeconds(15), ct);

    /// <summary>Scaricamento e verifica dell'allegato dell'aggiornamento (nelle prove si sostituisce).</summary>
    public Func<ReleaseInfo, ReleaseAsset, IProgress<double>, CancellationToken, Task<UpdateDownloadResult>> UpdateDownload { get; set; } =
        (release, asset, progress, ct) => UpdateDownloader.DownloadAndVerifyAsync(SharedHttp, release, asset, null, progress, ct);

    /// <summary>Rilevamento e installazione dell'aggiornamento su Linux (nelle prove si sostituisce).</summary>
    public LinuxUpdater Updater { get; set; } = new();

    private static readonly HttpClient SharedHttp = new();

    /// <summary>Percorso del profilo VPN (null = quello predefinito; nelle prove una cartella temporanea).</summary>
    public string? VpnProfilePath { get; set; }

    // --- Avvio e uscita ---

    /// <summary>
    /// Da chiamare una volta all'avvio dall'interfaccia: collega le finestre, riapre le sessioni lasciate aperte,
    /// avvia la sincronizzazione automatica e il controllo degli aggiornamenti.
    /// </summary>
    public void StartBlockB(IShellUi ui, bool background = true)
    {
        Ui = ui;
        EnsureBHooks();
        ReloadShortcuts();
        _sidebarPinned = Document.Settings.SidebarMode == SidebarMode.Pinned;
        _sidebarVisible = _sidebarPinned;
        RaiseLayout();
        ReopenSessions();
        _ = RunStartupConfigFileAsync();
        if (!background)
            return;
        // Riaperto dopo l'aggiornamento automatico dell'AppImage: lo si dice una volta.
        if (AutoInstallAttempts.ConsumeSucceeded(AppInfo.Version))
            Notice(UpdateTexts.JustUpdated(AppInfo.Version));
        _autoSync = true;
        if (SyncService.SignedIn)
            _ = Task.Run(async () =>
            {
                try
                {
                    await RunSyncAsync(manual: false);
                    if (await VpnViewModel.EnsureAsync(SyncService, VpnFactory(), VpnProfilePath, _shutdown.Token) is { Length: > 0 } line)
                        Notice(line);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    // Un errore dell'avvio automatico non si perde: finisce nel registro e in un avviso.
                    AppLog.Default?.Info("Avvio automatico (sincronizzazione e VPN) non riuscito: " + ex.Message);
                    Notice("Sincronizzazione o VPN non riuscite all'avvio: " + ex.Message);
                }
            });
        var vpn = VpnFactory();
        var auto = new LinuxVpnAutoConnector(vpn, () => VpnProfile.Load(VpnProfilePath));
        _vpnAuto = auto;
        ApplyStartAtLogin(force: true);
        SettingsChanged += (_, _) => ApplyStartAtLogin();
        // Accensione dal pannello, da una sessione o da un'importazione, o rete cambiata: controllo ravvicinato.
        vpn.Started += PokeVpnWatch;
        _vpnStartedSource = vpn;
        try
        {
            NetworkReallyChanged(); // la rete di adesso: gli eventi contano solo se poi cambia davvero
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        }
        catch (Exception ex) when (ex is System.Net.NetworkInformation.NetworkInformationException or PlatformNotSupportedException)
        {
        }
        _vpnRecovery = new LinuxVpnKeyRecovery(VpnFactory(), () => VpnProfile.Load(VpnProfilePath),
            () => SyncService.SignedIn, (name, key, ct) => SyncService.RequestVpnAsync(name, key, ct), profilePath: () => VpnProfilePath);
        // La riconferma del profilo: un minuto dopo l'avvio (o dopo ogni accensione della VPN), poi ogni 15 minuti, per prima
        // nel giro del controllo della VPN qui sotto. Se l'indirizzo dell'account passa dalla VPN usa quello pubblico salvato.
        _vpnReconfirm = new VpnReconfirm(() => SyncService.SignedIn,
            (name, key, address, server, ct) => SyncService.RequestVpnAsync(name, key, address, server, ct), () => VpnProfilePath,
            accountUrl: () => SyncService.State.ServerUrl, savedPublicUrl: () => ClientConfig.FindDefault()?.ServerUrl);
        vpn.Started += _vpnReconfirm.VpnStarted;
        _vpnRound = new LinuxVpnWatchRound(auto, () => VpnFactory(), _vpnReconfirm, _vpnRecovery, Notice,
            line => AppLog.Default?.Info(line), ProvisionVpnAsync);
        // Un colpo solo, ripianificato alla fine di ogni giro col tempo che chiede il supervisore (5 s finché il tunnel non
        // risponde, 60 s dopo). Il timer c'è prima del primo giro, così la sua ripianificazione non si perde.
        _vpnWatch = new Timer(_ => _ = AutoConnectVpnAsync(), null, LinuxVpnAutoConnector.SlowCheck, Timeout.InfiniteTimeSpan);
        _ = AutoConnectVpnAsync();
        _syncPoll = new Timer(_ => _ = RunSyncAsync(manual: false), null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
        _filesWatch = new Timer(_ => _ = CheckIncomingFilesAsync(), null, TimeSpan.FromSeconds(VpnDashboardModel.RefreshSeconds),
            TimeSpan.FromSeconds(VpnDashboardModel.RefreshSeconds));
        Transfers.Load(); // i trasferimenti lasciati a metà ripartono da soli, tranne quelli messi in pausa
        _ = CheckUpdatesAtStartupAsync();
    }

    private Timer? _filesWatch;
    private IncomingFilesCoordinator? _incomingFiles;
    private VpnTransferManager? _transfers;
    private VpnDashboardViewModel? _openDashboard;

    /// <summary>
    /// I trasferimenti a pezzi dei file fra i PC (inviati dalla Plancia, o in arrivo, che si ricevono da soli): continuano a
    /// Plancia chiusa e riprendono dopo un riavvio; l'avanzamento è nella Plancia, in «Trasferimenti».
    /// </summary>
    internal VpnTransferManager Transfers
    {
        get
        {
            if (_transfers is { } existing)
                return existing;
            var created = new VpnTransferManager(new VpnFileServer(SyncService), parallel: () => Document.Settings.FileTransferParts);
            created.Notice += (_, text) =>
            {
                Notice(text);
                if (_openDashboard is { } open && Ui is { } ui)
                    ui.Post(() => open.ShowTransferNotice(text));
            };
            created.Received += (t, path) =>
            {
                // L'unico avviso: la notifica del desktop (il clic apre la cartella); senza notifiche, la barra di stato.
                var title = VpnFileModel.ReceivedTitle(t.Name, t.Peer);
                if (!Ui.NotifyFileReceived(title, path))
                    Notice(title + ". " + VpnFileModel.SavedText(path));
                if (_openDashboard is { } open && Ui is { } ui)
                    ui.Post(() => open.ShowTransferNotice(title));
            };
            return _transfers = created;
        }
    }

    /// <summary>
    /// File in arrivo dagli altri PC dell'account: un giro ogni 30 s, e ogni file nuovo si riceve da solo, senza domande,
    /// nella cartella delle impostazioni o in quella dei download. Chi non lo vuole lo rifiuta da «Trasferimenti».
    /// </summary>
    internal async Task CheckIncomingFilesAsync()
    {
        if (_shutdown.IsCancellationRequested)
            return;
        _incomingFiles ??= new IncomingFilesCoordinator(
            () => SyncService.SignedIn,
            ct => SyncService.GetIncomingFilesAsync(ct),
            () => VpnFileModel.ReceiveFolder(Document.Settings.ReceivedFilesFolder),
            (file, folder) => Transfers.Receive(file, folder) is not null, // null: lucchetto preso da un'altra istanza
            Notice,
            known: id => Transfers.Knows(id));
        try
        {
            await _incomingFiles.CheckAsync(_shutdown.Token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private LinuxVpnKeyRecovery? _vpnRecovery;
    private VpnReconfirm? _vpnReconfirm;
    private LinuxVpnWatchRound? _vpnRound;
    private LinuxVpnAutoConnector? _vpnAuto;
    private bool _vpnRetryVisible;
    private bool? _autostartWanted;
    private readonly object _autostartLock = new(); // dal timer della VPN e dalle impostazioni, su thread diversi

    /// <summary>Il pulsante «Ricollega» nella barra di stato: c'è quando la VPN si è fermata (wg-quick, pacchetto delle password finito).</summary>
    public bool VpnRetryVisible
    {
        get => _vpnRetryVisible;
        private set => Set(ref _vpnRetryVisible, value);
    }

    /// <summary>«Ricollega»: la VPN automatica riprova subito, con un pacchetto nuovo di richieste della password.</summary>
    public RelayCommand VpnRetryCommand => Cmd(() =>
    {
        _vpnAuto?.RetryNow();
        VpnRetryVisible = false;
        Notice("Riprovo a collegare la VPN…");
        TryChangeVpnWatch(TimeSpan.FromSeconds(1));
    });

    /// <summary>Senza profilo della VPN e con l'accesso all'account fatto: lo chiede al server e accende il tunnel.</summary>
    private Task<string> ProvisionVpnAsync(CancellationToken ct) =>
        SyncService.SignedIn && VpnProvisioning.NeedsProvisioning(VpnProfile.Load(VpnProfilePath))
            ? VpnViewModel.EnsureAsync(SyncService, VpnFactory(), VpnProfilePath, ct)
            : Task.FromResult("");

    /// <summary>Cartella delle voci di avvio all'accesso (null = ~/.config/autostart; prove: una temporanea).</summary>
    internal string? AutostartFolder { get; set; }

    /// <summary>
    /// «Avvia all'accesso»: la voce in ~/.config/autostart c'è con l'impostazione accesa e la connessione automatica della
    /// VPN attiva (o il ruolo «Gestore marshmelloVPN»), se no si toglie. Il file si guarda solo quando la scelta cambia
    /// (o con <paramref name="force"/>, all'avvio: il programma può aver cambiato posto).
    /// </summary>
    internal void ApplyStartAtLogin(bool force = false)
    {
        if (!OperatingSystem.IsLinux() && AppPaths.TestRoot is null && AutostartFolder is null)
            return; // l'app per Linux su un altro sistema (prove): niente ~/.config vero
        lock (_autostartLock)
        {
            try
            {
                var wanted = LinuxAutostart.Wanted(Document.Settings.StartAtLogin, VpnProfile.Load(VpnProfilePath), AppRoleStore.Load(RolePath));
                if (!force && _autostartWanted == wanted)
                    return;
                _autostartWanted = wanted;
                var exec = LinuxAutostart.ExecPath(Environment.GetEnvironmentVariable, Environment.ProcessPath);
                if (LinuxAutostart.Apply(wanted, AutostartFolder ?? LinuxAutostart.DefaultFolder(), exec) is { Length: > 0 } line)
                    AppLog.Default?.Info(line);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Default?.Info("Avvio all'accesso non aggiornato: " + ex.Message);
            }
        }
    }

    /// <summary>Dopo ogni giro: il pulsante «Ricollega» segue il supervisore.</summary>
    private void RefreshVpnRetry()
    {
        var waiting = _vpnAuto?.WaitingForUser == true;
        if (waiting != VpnRetryVisible)
            Ui.Invoke(() => { VpnRetryVisible = waiting; return 0; });
    }
    private Timer? _vpnWatch;
    private int _vpnAutoRunning;
    private LinuxWireGuard? _vpnStartedSource;

    private void PokeVpnWatch() => TryChangeVpnWatch(LinuxVpnAutoConnector.FastCheck);

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (NetworkReallyChanged())
            TryChangeVpnWatch(TimeSpan.FromSeconds(1));
    }

    /// <summary>La rete locale come la legge la VPN (prove: una finta).</summary>
    internal Func<LinuxLocalNetwork> LocalNetwork { get; set; } = LinuxLocalNetwork.Current;

    private LinuxLocalNetwork? _lastNetwork;
    private readonly object _networkGate = new();

    /// <summary>
    /// L'evento di rete arriva anche quando non cambia niente che conti (il tunnel che si accende, un indirizzo IPv6 nuovo):
    /// vale solo se la rete letta è diversa dall'ultima. Ricorda quella di adesso.
    /// </summary>
    internal bool NetworkReallyChanged()
    {
        var now = LocalNetwork();
        lock (_networkGate)
        {
            if (_lastNetwork is { } last && last.SameAs(now))
                return false;
            _lastNetwork = now;
            return true;
        }
    }

    private void TryChangeVpnWatch(TimeSpan due)
    {
        try
        {
            _vpnWatch?.Change(due, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // programma in chiusura
        }
    }

    /// <summary>Connessione automatica della VPN (avvio e ricollegamento): un giro alla volta, errori nel registro.</summary>
    internal async Task AutoConnectVpnAsync()
    {
        if (_vpnRound is not { } round || _shutdown.IsCancellationRequested || Interlocked.Exchange(ref _vpnAutoRunning, 1) == 1)
            return;
        var next = LinuxVpnAutoConnector.SlowCheck;
        try
        {
            next = await round.RunAsync(_shutdown.Token); // gli errori di ogni parte li tiene il giro, nel registro
            RefreshVpnRetry();
            ApplyStartAtLogin();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            Interlocked.Exchange(ref _vpnAutoRunning, 0);
            if (!_shutdown.IsCancellationRequested)
                TryChangeVpnWatch(next);
        }
    }

    /// <summary>Chiusura del programma: ricorda le sessioni aperte, ferma i timer.</summary>
    public void ShutdownBlockB()
    {
        SaveOpenSessions();
        _shutdown.Cancel();
        if (_vpnStartedSource is { } vpn)
        {
            vpn.Started -= PokeVpnWatch;
            if (_vpnReconfirm is { } reconfirm)
                vpn.Started -= reconfirm.VpnStarted;
        }
        try
        {
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        }
        catch (Exception ex) when (ex is System.Net.NetworkInformation.NetworkInformationException or PlatformNotSupportedException)
        {
        }
        _syncDelay?.Dispose();
        _syncPoll?.Dispose();
        _vpnWatch?.Dispose();
        _filesWatch?.Dispose();
        _relaunchWatch?.Dispose();
        _transfers?.Dispose(); // lo stato è salvato: al prossimo avvio si riprende
        _sync?.Dispose();
    }

    private void EnsureBHooks()
    {
        if (_bHooked)
            return;
        _bHooked = true;
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SelectedTab))
            {
                RaiseTabCommands();
                OnPropertyChanged(nameof(WindowTitle));
            }
        };
        Tabs.CollectionChanged += (_, _) =>
        {
            RaiseTabCommands();
            DropSplitIfTabGone();
            OnPropertyChanged(nameof(StatusSummary));
        };
    }

    /// <summary>Titolo della finestra, come in Windows: «Nome - RdpManager versione» con una sessione scelta, altrimenti «RdpManager versione - Desktop remoti».</summary>
    public string WindowTitle => SelectedTab is { } t
        ? $"{t.Title} - RdpManager {AppInfo.VersionText}"
        : $"RdpManager {AppInfo.VersionText} - Desktop remoti";

    /// <summary>Riepilogo a sinistra della barra di stato, uguale a Windows.</summary>
    public string StatusSummary
    {
        get
        {
            int connected = Tabs.Count(t => t.IsConnected);
            return $"{Document.Connections.Count} connessioni salvate · {Tabs.Count} sessioni aperte ({connected} connesse)";
        }
    }

    /// <summary>Testo del pulsante della barra laterale: «A comparsa» se ora è fissa, «Fissa» se è a comparsa (come Windows).</summary>
    public string PinButtonText => SidebarPinned ? "A comparsa" : "Fissa";

    public string PinButtonTip => SidebarPinned
        ? "Barra a comparsa: si nasconde e riappare portando il mouse sul bordo sinistro"
        : "Fissa la barra laterale accanto alle sessioni";

    /// <summary>Testo al centro quando non c'è nessuna sessione, con le scorciatoie in uso (come Windows).</summary>
    public string EmptyHint
    {
        get
        {
            var map = _shortcuts;
            return "Nessuna sessione aperta.\n\nFai doppio clic su una connessione nella barra laterale (o premi Invio) per aprirla in una scheda.\n" +
                   $"Ctrl+N nuova connessione · Ctrl+Tab cambia scheda · {map[ShortcutAction.ToggleFullScreen]} schermo intero · " +
                   $"{map[ShortcutAction.ToggleSidebar]} barra laterale\n" +
                   $"{map[ShortcutAction.QuickSearch]} ricerca rapida · {map[ShortcutAction.Overview]} panoramica · " +
                   $"{map[ShortcutAction.ToggleSplitView]} vista affiancata";
        }
    }

    private void RaiseTabCommands()
    {
        foreach (var c in _bCommands.Values)
            c.RaiseCanExecuteChanged();
    }

    private RelayCommand Cmd(Action action, Func<bool>? can = null, [CallerMemberName] string name = "")
    {
        EnsureBHooks();
        if (!_bCommands.TryGetValue(name, out var command))
            _bCommands[name] = command = GateWhenLocked(new RelayCommand(action, can));
        return command;
    }

    private RelayCommand AsyncCmd(Func<Task> action, Func<bool>? can = null, [CallerMemberName] string name = "") =>
        Cmd(() => Run(action), can, name);

    /// <summary>Una riga nella barra di stato (anche da un altro thread).</summary>
    public void ShowNotice(string text) => Notice(text);

    private void Notice(string text) => Ui.Invoke(() => { StatusMessage = text; return 0; });

    private FreeRdpSession? SelectedSession => SelectedTab?.Session as FreeRdpSession;

    private bool HasSelectedSession => SelectedSession is not null;

    // --- Sessione: riconnetti, tasti, foto ---

    /// <summary>Sessione, Riconnetti (#34, anche F5).</summary>
    public RelayCommand ReconnectCommand => Cmd(() => SelectedSession?.Reconnect(), () => HasSelectedSession);

    /// <summary>Sessione, Stacca in una finestra (#36).</summary>
    public RelayCommand DetachTabCommand => Cmd(() => { if (SelectedTab is { } t) DetachRequested?.Invoke(this, t); }, () => HasSelectedSession);

    /// <summary>Sessione, Incolla appunti come digitazione (#31).</summary>
    public RelayCommand PasteAsTypingCommand => AsyncCmd(PasteAsTypingAsync, () => HasSelectedSession);

    /// <summary>Sessione, Invia Ctrl+Alt+Canc (#31).</summary>
    public RelayCommand SendCtrlAltDelCommand => AsyncCmd(async () =>
        Notice(await Input.SendCtrlAltDelAsync() ?? "Ctrl+Alt+Canc inviato alla sessione."), () => HasSelectedSession);

    /// <summary>Sessione, Tastiera su schermo (#31).</summary>
    public RelayCommand ScreenKeyboardCommand => AsyncCmd(async () =>
        Notice(await Input.OpenScreenKeyboardAsync() ?? "Tastiera su schermo aperta."));

    /// <summary>Sessione, Foto della sessione (#31).</summary>
    public RelayCommand SnapshotCommand => AsyncCmd(SnapshotAsync, () => HasSelectedSession);

    public async Task PasteAsTypingAsync()
    {
        if (IsLocked)
            return;
        if (SelectedSession is null)
            return;
        var text = await Ui.GetClipboardTextAsync();
        Notice(await Input.TypeAsync(text ?? "") ?? "Appunti digitati nella sessione.");
    }

    public async Task SnapshotAsync()
    {
        if (IsLocked)
            return;
        if (SelectedSession is not { } session)
            return;
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (string.IsNullOrEmpty(folder))
            folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Immagini");
        var (path, error) = await Input.SnapshotAsync(session.SurfaceXid, session.DisplayTitle, folder);
        Notice(path is not null ? $"Foto della sessione salvata in {path}." : error ?? "Foto non riuscita.");
    }

    /// <summary>Azione da un gesto a più dita (#48, #49): comandi della finestra, oppure tasti verso il PC remoto con xdotool.</summary>
    public void RunTouchAction(TouchActionKind kind)
    {
        if (IsLocked)
            return;
        switch (kind)
        {
            case TouchActionKind.NextTab: NextTabCommand.Execute(null); break;
            case TouchActionKind.PreviousTab: PreviousTabCommand.Execute(null); break;
            case TouchActionKind.ShowBar: SidebarVisible = true; break;
            case TouchActionKind.HideBar: SidebarVisible = false; break;
            case TouchActionKind.AltTab: Run(() => SendKeysAsync("alt+Tab")); break;
            case TouchActionKind.ShowDesktop: Run(() => SendKeysAsync("super+d")); break;
            case TouchActionKind.TaskView: Run(() => SendKeysAsync("super+Tab")); break;
            case TouchActionKind.RightClick: Run(() => SendKeysAsync("click:3")); break;
        }
    }

    private async Task SendKeysAsync(string combo) =>
        Notice(await Input.SendKeysAsync(combo) ?? "");

    // --- Schede ---

    /// <summary>Sessione, Scheda successiva (#33).</summary>
    public RelayCommand NextTabCommand => Cmd(() => MoveTab(forward: true), () => Tabs.Count > 1);

    /// <summary>Sessione, Scheda precedente (#33).</summary>
    public RelayCommand PreviousTabCommand => Cmd(() => MoveTab(forward: false), () => Tabs.Count > 1);

    private void MoveTab(bool forward)
    {
        if (Tabs.Count == 0)
            return;
        var connected = Tabs.Select(t => t.IsConnected).ToList();
        if (!connected.Contains(true))
            connected = Tabs.Select(_ => true).ToList(); // nessuna connessa: si scorrono tutte
        var index = SessionCycler.Next(connected, SelectedTab is null ? -1 : Tabs.IndexOf(SelectedTab), forward);
        if (index >= 0)
            SelectedTab = Tabs[index];
    }

    /// <summary>Azione da tastiera: passaggio fra sessioni, schermo intero, barra, panoramica, ricerca, vista affiancata, blocco.</summary>
    public bool RunShortcut(ShortcutAction action)
    {
        if (IsLocked)
            return false;
        var connected = Tabs.Select(t => t.IsConnected).ToList();
        if (ShortcutAction.NextSession == action || ShortcutAction.PreviousSession == action || ShortcutMap.SessionNumber(action) is not null)
        {
            if (SessionCycler.Target(action, connected, SelectedTab is null ? -1 : Tabs.IndexOf(SelectedTab)) is int i)
                SelectedTab = Tabs[i];
            return true;
        }
        switch (action)
        {
            case ShortcutAction.ToggleFullScreen: FullScreenCommand.Execute(null); break;
            case ShortcutAction.ToggleSidebar: ToggleSidebarCommand.Execute(null); break;
            case ShortcutAction.Overview: OverviewCommand.Execute(null); break;
            case ShortcutAction.ToggleSplitView: SplitViewCommand.Execute(null); break;
            case ShortcutAction.QuickSearch: if (QuickSearchCommand.CanExecute(null)) QuickSearchCommand.Execute(null); break;
            case ShortcutAction.Lock: if (LockCommand.CanExecute(null)) LockCommand.Execute(null); break;
            default: return false;
        }
        return true;
    }

    /// <summary>Una combinazione premuta nella finestra: scorciatoia dell'app o di uno spazio di lavoro. Vero se gestita.</summary>
    public bool TryRunShortcut(KeyCombo combo)
    {
        if (combo.IsEmpty || IsLocked)
            return false;
        if (_shortcuts.TryGetAction(combo, out var action))
            return RunShortcut(action);
        var workspace = Document.Workspaces.FirstOrDefault(w => w.Shortcut.Length > 0
            && KeyCombo.TryParse(w.Shortcut, out var c) && c == combo);
        if (workspace is null)
            return false;
        OpenWorkspace(workspace);
        return true;
    }

    /// <summary>Le scorciatoie in vigore, dalle impostazioni.</summary>
    public ShortcutMap Shortcuts => _shortcuts;

    public void ReloadShortcuts()
    {
        _shortcuts = ShortcutMap.FromSettings(Document.Settings.Shortcuts);
        OnPropertyChanged(nameof(EmptyHint));
    }

    // --- Schermo intero, monitor, barra laterale, vista affiancata ---

    /// <summary>La finestra va a schermo intero o ne esce (la applica <c>MainWindow</c>).</summary>
    public event EventHandler<bool>? FullScreenChanged;

    /// <summary>La finestra va spostata sul monitor successivo (la applica <c>MainWindow</c>).</summary>
    public event EventHandler? MoveToNextMonitorRequested;

    /// <summary>Si chiede di staccare (o riagganciare) la sessione della scheda in una finestra (la apre <c>MainWindow</c>).</summary>
    public event EventHandler<SessionTabViewModel>? DetachRequested;

    /// <summary>Un monitor da usare per la finestra (spazi di lavoro); null = quello attuale.</summary>
    public event EventHandler<string?>? MonitorRequested;

    /// <summary>La disposizione (barra laterale, vista affiancata, schermo intero) è cambiata.</summary>
    public event EventHandler? LayoutChanged;

    private void RaiseLayout()
    {
        OnPropertyChanged(nameof(IsFullScreen));
        OnPropertyChanged(nameof(SidebarVisible));
        OnPropertyChanged(nameof(SidebarShown));
        OnPropertyChanged(nameof(SidebarPinned));
        OnPropertyChanged(nameof(PinButtonText));
        OnPropertyChanged(nameof(PinButtonTip));
        OnPropertyChanged(nameof(IsSplit));
        OnPropertyChanged(nameof(ChromeVisible));
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool IsFullScreen
    {
        get => _isFullScreen;
        set
        {
            if (_isFullScreen == value)
                return;
            _isFullScreen = value;
            RaiseLayout();
            FullScreenChanged?.Invoke(this, value);
        }
    }

    /// <summary>Menu, barra comandi e barra di stato si vedono: no a schermo intero.</summary>
    public bool ChromeVisible => !IsFullScreen;

    /// <summary>Visualizza, Schermo intero (#40, anche F11).</summary>
    public RelayCommand FullScreenCommand => Cmd(() => IsFullScreen = !IsFullScreen);

    /// <summary>Visualizza, Sposta la finestra sul monitor successivo (#41).</summary>
    public RelayCommand MoveToNextMonitorCommand => Cmd(() => MoveToNextMonitorRequested?.Invoke(this, EventArgs.Empty));

    public bool SidebarVisible
    {
        get => _sidebarVisible;
        set { if (_sidebarVisible != value) { _sidebarVisible = value; RaiseLayout(); } }
    }

    /// <summary>Il puntatore è sul bordo sinistro: con la barra non fissa la fa comparire.</summary>
    public bool SidebarHover
    {
        get => _sidebarHover;
        set { if (_sidebarHover != value) { _sidebarHover = value; RaiseLayout(); } }
    }

    public bool SidebarPinned => _sidebarPinned;

    /// <summary>La barra laterale si vede: scelta con il comando, oppure di passaggio con il mouse se non è fissa.</summary>
    public bool SidebarShown => SidebarVisible || (!SidebarPinned && SidebarHover);

    /// <summary>Visualizza, Mostra/nascondi barra laterale (#42).</summary>
    public RelayCommand ToggleSidebarCommand => Cmd(() => SidebarVisible = !SidebarVisible);

    /// <summary>Visualizza, Barra laterale fissa (#42): fissa = sempre visibile; non fissa = a comparsa dal bordo sinistro.</summary>
    public RelayCommand PinSidebarCommand => Cmd(() =>
    {
        _sidebarPinned = !_sidebarPinned;
        Document.Settings.SidebarMode = _sidebarPinned ? SidebarMode.Pinned : SidebarMode.AutoHide;
        _sidebarVisible = _sidebarPinned;
        Save();
        RaiseLayout();
        StatusMessage = _sidebarPinned ? "Barra laterale fissa." : "Barra laterale a comparsa: avvicina il mouse al bordo sinistro.";
    });

    /// <summary>Il PC ha uno schermo touch (lo rileva l'interfaccia all'avvio).</summary>
    public bool HasTouchScreen { get; set; }

    /// <summary>Un dito ha toccato la finestra: con la modalità tocco «Automatica» l'interfaccia si ingrandisce.</summary>
    public void NoteTouchSeen()
    {
        if (_touchSeen)
            return;
        _touchSeen = true;
        OnPropertyChanged(nameof(TouchActive));
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Modalità tocco in vigore (#47): impostazione «Tocco», con «Automatica» che guarda lo schermo e i tocchi visti.</summary>
    public bool TouchActive => TouchPolicy.IsActive(Document.Settings.TouchMode, HasTouchScreen || _touchSeen);

    public bool IsSplit => _splitLeft is not null && _splitRight is not null;

    public SessionTabViewModel? SplitLeft => _splitLeft;

    public SessionTabViewModel? SplitRight => _splitRight;

    public double SplitRatio
    {
        get => Document.Settings.SplitRatio;
        set => Document.Settings.SplitRatio = SplitLayout.ClampRatio(value);
    }

    /// <summary>Visualizza, Vista affiancata (#37): la scheda scelta a sinistra e la successiva a destra.</summary>
    public RelayCommand SplitViewCommand => Cmd(ToggleSplit);

    public void ToggleSplit()
    {
        if (IsSplit)
        {
            SetSplit(null, null);
            return;
        }
        if (Tabs.Count < 2)
        {
            StatusMessage = "Per la vista affiancata servono due sessioni aperte.";
            return;
        }
        var left = SelectedTab ?? Tabs[0];
        var right = Tabs[(Tabs.IndexOf(left) + 1) % Tabs.Count];
        SetSplit(left, right);
    }

    public void SetSplit(SessionTabViewModel? left, SessionTabViewModel? right)
    {
        _splitLeft = left;
        _splitRight = left is null ? null : right;
        RaiseLayout();
    }

    private void DropSplitIfTabGone()
    {
        if (IsSplit && (!Tabs.Contains(_splitLeft!) || !Tabs.Contains(_splitRight!)))
            SetSplit(null, null);
    }

    // --- Panoramica ---

    /// <summary>Visualizza, Panoramica delle sessioni (#39).</summary>
    public RelayCommand OverviewCommand => AsyncCmd(async () =>
    {
        if (Tabs.Count == 0)
        {
            StatusMessage = "Nessuna sessione aperta.";
            return;
        }
        if (await Ui.ShowOverviewAsync([.. Tabs], SelectedTab) is { } chosen && Tabs.Contains(chosen))
            SelectedTab = chosen;
    });

    // --- Spazi di lavoro ---

    /// <summary>Spazi di lavoro, Salva lo spazio attuale (#43).</summary>
    public RelayCommand SaveWorkspaceCommand => AsyncCmd(SaveWorkspaceAsync);

    /// <summary>Spazi di lavoro, Gestisci (#43).</summary>
    public RelayCommand ManageWorkspacesCommand => AsyncCmd(async () =>
        await Ui.ShowWorkspacesAsync(new WorkspacesViewModel(Document, Save, OpenWorkspace, _dialogs)));

    /// <summary>Il layout attuale, da salvare in uno spazio di lavoro.</summary>
    public WorkspaceLayout CurrentLayout(string? monitor = null) => new(
        Tabs.Select(t => t.Session.ConnectionId).ToList(),
        SelectedTab?.Session.ConnectionId,
        monitor ?? Document.Settings.PreferredMonitor,
        IsFullScreen,
        IsSplit ? _splitLeft!.Session.ConnectionId : null,
        IsSplit ? _splitRight!.Session.ConnectionId : null,
        SplitRatio);

    /// <summary>Il monitor su cui sta la finestra, per salvarlo negli spazi di lavoro (lo imposta <c>MainWindow</c>).</summary>
    public string? CurrentMonitor { get; set; }

    public async Task SaveWorkspaceAsync()
    {
        if (Tabs.Count == 0)
        {
            await _dialogs.ShowMessageAsync("Spazi di lavoro", "Apri prima le connessioni che vuoi salvare: lo spazio di lavoro ricorda le schede aperte.");
            return;
        }
        var name = await _dialogs.PromptAsync("Salva lo spazio di lavoro", "Nome dello spazio di lavoro", "");
        if (string.IsNullOrWhiteSpace(name))
            return;
        var existing = Document.Workspaces.Any(w => w.Name.Equals(name.Trim(), StringComparison.CurrentCultureIgnoreCase));
        if (existing && !await _dialogs.ConfirmAsync("Spazi di lavoro", $"Esiste già lo spazio «{name.Trim()}». Aggiornarlo con le schede attuali?"))
            return;
        var ws = Document.SaveWorkspace(name, CurrentLayout(CurrentMonitor));
        if (Save())
            StatusMessage = $"Spazio di lavoro «{ws.Name}» salvato ({ws.Connections.Count} connessioni).";
    }

    /// <summary>Riapre uno spazio di lavoro: apre le connessioni che mancano, sceglie la scheda, la vista affiancata, il monitor e lo schermo intero.</summary>
    public void OpenWorkspace(Workspace workspace)
    {
        var plan = Document.PlanWorkspace(workspace);
        foreach (var c in plan.Open)
            if (!Tabs.Any(t => t.Session.ConnectionId == c.Id))
                Connect(c);
        if (TabFor(plan.Selected) is { } selected)
            SelectedTab = selected;
        if (TabFor(plan.SplitLeft) is { } l && TabFor(plan.SplitRight) is { } r)
        {
            SplitRatio = plan.SplitRatio;
            SetSplit(l, r);
        }
        else
            SetSplit(null, null);
        if (plan.Monitor is not null)
            MonitorRequested?.Invoke(this, plan.Monitor);
        IsFullScreen = plan.FullScreen;
        StatusMessage = plan.Missing > 0
            ? $"Spazio «{workspace.Name}» aperto; {plan.Missing} connessioni non esistono più."
            : $"Spazio «{workspace.Name}» aperto.";
    }

    private SessionTabViewModel? TabFor(RdpConnection? c) => c is null ? null : Tabs.FirstOrDefault(t => t.Session.ConnectionId == c.Id);

    // --- Riapertura delle sessioni all'avvio ---

    /// <summary>Annota le connessioni aperte, nell'ordine delle schede (alla chiusura del programma).</summary>
    public void SaveOpenSessions()
    {
        var ids = Tabs.Select(t => t.Session.ConnectionId).Distinct().ToList();
        if (Document.Settings.OpenSessions.SequenceEqual(ids))
            return;
        Document.Settings.OpenSessions = ids;
        Save();
    }

    /// <summary>
    /// Riapre le sessioni lasciate aperte, se la riapertura è attiva (impostazione «Ricorda le ultime connessioni aperte»).
    /// Restituisce quante ne ha aperte.
    /// </summary>
    public int ReopenSessions()
    {
        var ids = Document.Settings.TakeSessionsToReopen();
        int opened = 0;
        foreach (var id in ids)
            if (Document.Find(id) is { } c && !Tabs.Any(t => t.Session.ConnectionId == id))
            {
                Connect(c);
                opened++;
            }
        if (opened > 0)
            StatusMessage = opened == 1 ? "Riaperta la sessione dell'ultima volta." : $"Riaperte {opened} sessioni dell'ultima volta.";
        return opened;
    }

    // --- Account, sincronizzazione, VPN ---

    /// <summary>Il servizio di sincronizzazione (creato al primo uso).</summary>
    public SyncService SyncService => _sync ??= new SyncService(SyncState.PathFor(_store), Services.KdfSettings.SyncIterations);

    /// <summary>Cartella dove l'import del file di configurazione salva <c>rdpmanager-config.json</c> (null = quella dell'app; nelle prove una temporanea).</summary>
    public string? ConfigDataFolder { get; set; }

    /// <summary>File di configurazione dato sulla riga di comando (<c>rdpmanager file.rdpmconfig</c>): si importa all'avvio.</summary>
    public string? StartupConfigFile { get; set; }

    /// <summary>
    /// Importa un file di configurazione (.rdpmconfig o .conf WireGuard): salva tutto, registra il PC, accende la VPN
    /// (<see cref="LinuxWireGuard.EnsureConnectedAsync"/>) e restituisce il riepilogo da mostrare.
    /// </summary>
    public async Task<string> ImportConfigFileAsync(string path)
    {
        var report = await LinuxConfigImport.ImportAsync(path, SyncService, VpnFactory(), VpnProfilePath, ConfigDataFolder, _shutdown.Token);
        if (SyncService.SignedIn)
            _ = RunSyncAsync(manual: false);
        Notice(report.Split('\n')[0]);
        return report;
    }

    /// <summary>Strumenti, Carica file di configurazione…: scelta del file, import e riepilogo.</summary>
    public RelayCommand LoadConfigFileCommand => AsyncCmd(async () =>
    {
        var path = await Ui.PickFileAsync("Carica file di configurazione", "File di configurazione RdpManager", "*.rdpmconfig", "*.conf");
        if (path is not null)
            await Ui.ShowTextAsync("Configurazione", await ImportConfigFileAsync(path));
    });

    private async Task RunStartupConfigFileAsync()
    {
        if (StartupConfigFile is not { } path)
            return;
        StartupConfigFile = null;
        try { await Ui.ShowTextAsync("Configurazione", await ImportConfigFileAsync(path)); }
        catch (OperationCanceledException) { }
    }

    /// <summary>Strumenti, Account e sincronizzazione (#60, #61, #62).</summary>
    public RelayCommand SyncAccountCommand => AsyncCmd(async () =>
    {
        var account = new AccountViewModel(SyncService, () => RunSyncAsync(manual: true), () => _lastSync, Ui, _dialogs,
            () => VpnViewModel.EnsureAsync(SyncService, VpnFactory(), VpnProfilePath, _shutdown.Token),
            importFile: ImportConfigFileAsync);
        await Ui.ShowAccountAsync(account);
    });

    /// <summary>Strumenti, VPN WireGuard (#63, #64, #65).</summary>
    public RelayCommand VpnCommand => AsyncCmd(async () =>
    {
        var vpn = new VpnViewModel(VpnFactory(), SyncService, Ui, _dialogs, VpnProfilePath, ConfigDataFolder);
        await vpn.RefreshStateAsync();
        try { await Ui.ShowVpnAsync(vpn); }
        finally { vpn.Persist(); }
    });

    /// <summary>Menu «Plancia» (prima di Aiuto): i PC della VPN; da uno si apre il desktop remoto.</summary>
    public RelayCommand VpnDashboardCommand => AsyncCmd(async () =>
    {
        var dashboard = new VpnDashboardViewModel(() => SyncService.SignedIn, async ct =>
            {
                var devices = await SyncService.GetVpnDevicesAsync(ct);
                if (VpnFolder.MigrateLegacyNames(Document, devices))
                    Save();
                return devices;
            },
            pickFile: to => Ui.PickFileAsync($"Invia a {to}", "Tutti i file", "*"),
            names: () => VpnFolder.CustomNames(Document),
            rename: (row, name) => RenameVpnPc(row, name),
            askName: (device, current) => _dialogs.PromptAsync("Rinomina PC", $"Nome da mostrare per «{device}» (vuoto = nome originale):", current),
            transfers: new VpnTransfersViewModel(Transfers, action => Ui.Post(action)),
            openAdmin: ct => SyncService.OpenVpnWebAdminAsync(_shell, ct),
            vpnUp: () => SyncService.VpnUp);
        _openDashboard = dashboard;
        try
        {
            await Ui.ShowVpnDashboardAsync(dashboard);
        }
        finally
        {
            _openDashboard = null;
            dashboard.Transfers?.Dispose();
        }
        if (dashboard.Chosen is { } pc)
            OpenVpnDashboardPc(pc.Name, pc.Address);
    });

    /// <summary>
    /// «Rinomina…» della Plancia: il nome va sulla connessione del PC nella cartella marshmelloVPN (sincronizzata), così si
    /// vede su tutti i PC, nell'elenco e nella barra della sessione.
    /// </summary>
    private bool RenameVpnPc(VpnDashboardRow row, string name)
    {
        if (!VpnFolder.Rename(Document, row.Device, name, row.Address))
            return false;
        Save();
        RebuildTree();
        return true;
    }

    /// <summary>Apre il desktop remoto verso l'IP VPN: usa la connessione salvata con quell'indirizzo, se c'è; altrimenti ne tiene una temporanea.</summary>
    internal void OpenVpnDashboardPc(string name, string address)
    {
        // Prima la connessione della cartella marshmelloVPN (ha il nome scelto nella Plancia), poi un'altra verso lo stesso IP.
        var connection = Document.Connections.FirstOrDefault(c => c.AutoVpnDevice is not null && string.Equals(c.Host, address, StringComparison.OrdinalIgnoreCase))
                         ?? Document.Connections.FirstOrDefault(c => string.Equals(c.Host, address, StringComparison.OrdinalIgnoreCase));
        if (connection is null && !_vpnDashboardConnections.TryGetValue(address, out connection))
        {
            connection = new RdpConnection { Name = name, Host = address };
            _vpnDashboardConnections[address] = connection;
        }
        OpenOrSwitch(connection);
    }

    private readonly Dictionary<string, RdpConnection> _vpnDashboardConnections = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>L'accesso al documento che usa la sincronizzazione (per le prove).</summary>
    internal ISyncDocumentAccess SyncDocumentAccess => new SyncAccess(this);

    private sealed class SyncAccess(MainWindowViewModel vm) : ISyncDocumentAccess
    {
        public ConnectionsDocument Snapshot() => vm.Ui.Invoke(() => SyncMerge.Snapshot(vm.Document));

        public bool Apply(Func<ConnectionsDocument, bool> change) => vm.Ui.Invoke(() =>
        {
            if (!change(vm.Document))
                return false;
            vm._syncApplying = true;
            try
            {
                // Se il salvataggio locale non riesce la sincronizzazione deve fallire: altrimenti la base avanzerebbe
                // senza che i dati siano su disco e il giro dopo il server verrebbe svuotato.
                if (!vm.Save())
                    throw new IOException("Salvataggio locale non riuscito");
                vm.RebuildTree();
            }
            finally
            {
                vm._syncApplying = false;
            }
            return true;
        });
    }

    /// <summary>Dopo ogni salvataggio: se c'è qualcosa da mandare al server, sincronizza fra poco (senza bloccare niente).</summary>
    partial void AfterSave()
    {
        if (!_autoSync || _syncApplying || _shutdown.IsCancellationRequested || _sync is not { SignedIn: true })
            return;
        if (_sync.HasLocalChanges(SyncMerge.Snapshot(Document)))
        {
            _syncDelay?.Dispose();
            _syncDelay = new Timer(_ => _ = RunSyncAsync(manual: false), null, TimeSpan.FromSeconds(4), Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Sincronizza ora (a mano) o in automatico. Mai un blocco: l'esito è un avviso discreto.</summary>
    public async Task<SyncOutcome> RunSyncAsync(bool manual)
    {
        if (!SyncService.SignedIn)
            return new SyncOutcome(SyncStatus.NotSignedIn, "Nessun account di sincronizzazione.");
        if (_shutdown.IsCancellationRequested)
            return new SyncOutcome(SyncStatus.Error, "Il programma si sta chiudendo.");
        if (!_canSave)
            return new SyncOutcome(SyncStatus.Error, "Il file dei dati locale non era leggibile: non sincronizzo per non svuotare il server.");
        SyncOutcome outcome;
        try
        {
            await SyncService.RefreshVpnFolderAsync(new SyncAccess(this), _shutdown.Token);
            // L'elenco appena letto porta anche l'indirizzo del server nella sua rete: se è cambiato, lo si segue.
            if (await VpnViewModel.FollowServerLanAsync(SyncService, VpnFactory(), VpnProfilePath, _shutdown.Token) is { Length: > 0 } lanLine)
                Notice(lanLine);
            outcome = await SyncService.SyncAsync(new SyncAccess(this), _shutdown.Token);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or OperationCanceledException or IOException)
        {
            return new SyncOutcome(SyncStatus.Error, "Sincronizzazione interrotta: " + ex.Message);
        }
        _lastSync = outcome;
        AppLog.Default?.Info($"Sincronizzazione: {outcome.Status} - {outcome.Message}");
        if (outcome.Status == SyncStatus.Offline)
        {
            // Una volta sola per volta che il server sparisce (VPN spenta): niente avvisi a ogni tentativo.
            if (manual || !_syncWasOffline)
                Notice("Sincronizzazione: server non raggiungibile (VPN spenta?). Lavoro in locale.");
            _syncWasOffline = true;
        }
        else
        {
            _syncWasOffline = false;
            if (manual || outcome.LocalChanged || outcome.Status is SyncStatus.AuthFailed or SyncStatus.Unreadable or SyncStatus.Error)
                Notice("Sincronizzazione: " + outcome.Message);
        }
        return outcome;
    }

    // --- Aiuto: scorciatoie e aggiornamenti ---

    /// <summary>Aiuto, Scorciatoie da tastiera (#50, F1).</summary>
    public RelayCommand ShortcutsHelpCommand => AsyncCmd(() => Ui.ShowTextAsync("Scorciatoie da tastiera", _shortcuts.SummaryText()));

    /// <summary>Aiuto, Controlla aggiornamenti (#58).</summary>
    public RelayCommand CheckUpdatesCommand => AsyncCmd(() => CheckUpdatesAsync(manual: true));

    /// <summary>
    /// Controlla se c'è una versione nuova su GitHub e, dopo la conferma, la installa (AppImage, .deb o .rpm); se l'installazione
    /// non è riconosciuta o qualcosa va storto, si apre la pagina della release. A mano mostra sempre un esito; in automatico
    /// (secondo l'impostazione) solo se c'è una novità.
    /// </summary>
    public async Task CheckUpdatesAsync(bool manual)
    {
        var mode = Document.Settings.UpdateMode;
        if (!manual && (mode == UpdateMode.Off || !_updatePlanner.IsCheckDue(DateTime.UtcNow)))
            return;
        var result = await UpdateCheck(_shutdown.Token);
        if (!manual && _shutdown.IsCancellationRequested)
            return;
        if (result.Status != UpdateCheckStatus.Unavailable)
            _updatePlanner.MarkChecked(DateTime.UtcNow);
        switch (result.Status)
        {
            case UpdateCheckStatus.Unavailable:
                if (manual)
                    Notice("Non riesco a controllare gli aggiornamenti: serve la connessione a Internet.");
                return;
            case UpdateCheckStatus.UpToDate:
                if (manual)
                    Notice($"RdpManager è aggiornato (versione {AppInfo.VersionText}).");
                return;
        }
        var release = result.Release!;
        var line = $"È disponibile la versione {release.Version.ToString(3)} (tu hai la {AppInfo.VersionText}): {release.PageUrl}";
        Notice(line);
        if (!manual && mode != UpdateMode.AutomaticWithConfirmation)
        {
            // «Solo avviso»: resta la riga nella barra di stato, con l'indicazione di come aggiornare.
            Notice($"È disponibile la versione {release.Version.ToString(3)}. Per installarla: Aiuto, Controlla aggiornamenti.");
            return;
        }
        var updater = Updater;
        var install = await updater.DetectAsync(_shutdown.Token);
        var asset = LinuxUpdater.PickAsset(release, install.Kind);
        bool canInstall = asset is not null && release.ChecksumsAsset is not null;
        if (!manual)
        {
            // Automatici (dalla 1.25): nessuna domanda.
            await InstallAutomaticallyAsync(updater, install, release, canInstall ? asset : null);
            return;
        }
        if (!await Ui.OfferUpdateAsync(release, AppInfo.VersionText, canInstall))
            return;
        if (!canInstall)
        {
            Ui.OpenUrl(release.PageUrl);
            return;
        }
        await InstallUpdateAsync(updater, install, release, asset!);
    }

    /// <summary>
    /// Scarica e verifica l'allegato (SHA256SUMS.txt), lo installa e riapre l'app. Ogni intoppo (rete, hash, permessi negati,
    /// pkexec assente) si dice in italiano e apre la pagina della release, come prima dell'aggiornamento automatico.
    /// </summary>
    private async Task InstallUpdateAsync(LinuxUpdater updater, LinuxInstallInfo install, ReleaseInfo release, ReleaseAsset asset)
    {
        var version = release.Version.ToString(3);
        Notice($"Scarico la nuova versione {version}…");
        UpdateDownloadResult download;
        LinuxInstallResult? result = null;
        bool cancelled;
        // La finestra di avanzamento resta aperta anche durante l'installazione (può chiedere la password e durare un po').
        using (var progress = Ui.ShowUpdateProgress(release))
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token, progress.Cancelled);
            download = await UpdateDownload(release, asset, new Progress<double>(f =>
            {
                progress.Report(f);
                progress.SetText($"Scarico RdpManager {version}… {Math.Clamp(f, 0, 1):P0}");
            }), linked.Token);
            cancelled = !download.IsVerified && progress.Cancelled.IsCancellationRequested;
            if (download.IsVerified && download.InstallerPath is not null)
            {
                progress.Report(1);
                progress.SetIndeterminate(true);
                progress.SetText(install.Kind == LinuxInstallKind.AppImage
                    ? $"Scaricato e verificato. Sostituisco il file di RdpManager con la versione {version}…"
                    : $"Scaricato e verificato. Installo la versione {version}: se compare la richiesta di password di sistema, inseriscila per continuare…");
                Notice($"Installo la versione {version}…");
                result = await updater.InstallAsync(install, download.InstallerPath, _shutdown.Token);
            }
        }

        if (cancelled)
        {
            Notice("Aggiornamento annullato: resta la versione " + AppInfo.VersionText + ".");
            return;
        }
        if (result is null)
        {
            await UpdateFallbackAsync(release, $"Non sono riuscito a scaricare la versione {version}: {download.Message}");
            return;
        }
        if (!result.IsInstalled)
        {
            var text = result.Status switch
            {
                LinuxInstallStatus.Cancelled => "Aggiornamento non installato: non hai autorizzato l'operazione.",
                LinuxInstallStatus.NoPrivilegeTool => "Aggiornamento non installato: " + result.Message + " Installa il file a mano dalla pagina della release.",
                _ => "Aggiornamento non installato. " + result.Message,
            };
            await UpdateFallbackAsync(release, text);
            return;
        }
        // Le sessioni aperte non si chiudono mai: con sessioni aperte si riapre quando si chiude l'ultima.
        if (Ui.Invoke(() => Tabs.Count) > 0)
        {
            Notice($"RdpManager {version} installato: si riapre da solo quando chiudi l'ultima sessione.");
            await Ui.ShowUpdateMessageAsync("Aggiornamento riuscito",
                $"RdpManager {version} è stato installato.\nLe sessioni aperte restano: il programma si riapre da solo con la nuova versione quando chiudi l'ultima.");
            WatchForRelaunch(install, release.Version);
            return;
        }
        Notice($"RdpManager {version} installato: riavvio.");
        await Ui.ShowUpdateMessageAsync("Aggiornamento riuscito",
            $"RdpManager {version} è stato installato.\nPremi OK: il programma si chiude e si riapre da solo con la nuova versione.");
        updater.Relaunch(install);
        ExitCommand.Execute(null);
    }

    // --- Aggiornamento automatico senza domande (dalla 1.25) ---

    /// <summary>I tentativi dell'aggiornamento automatico, uno al giorno (nelle prove un file temporaneo).</summary>
    public AutoInstallAttempts AutoInstallAttempts { get; set; } = new(AutoInstallAttempts.DefaultPath);

    /// <summary>Quanto deve restare senza sessioni prima di riaprire il programma aggiornato.</summary>
    public TimeSpan RelaunchQuietTime { get; set; } = AutoInstallPolicy.QuietTime;

    /// <summary>Ogni quanto si guarda se si può riaprire.</summary>
    public TimeSpan RelaunchCheckInterval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Vero se la versione nuova è installata e si aspetta il momento buono per riaprire.</summary>
    public bool RelaunchPending => _relaunchInstall is not null;

    private LinuxInstallInfo? _relaunchInstall;
    private Version? _relaunchVersion;
    private DateTime _relaunchQuietSinceUtc = DateTime.UtcNow;
    private Timer? _relaunchWatch;

    /// <summary>
    /// Automatici, su Linux quello che il pacchetto permette senza chiedere: l'AppImage è un file dell'utente e si sostituisce
    /// in silenzio (scaricata e verificata con SHA256SUMS), poi il programma si riapre appena non ci sono sessioni aperte, o
    /// parte nuovo alla prossima apertura. I pacchetti .deb e .rpm stanno in /opt e chiedono la password di amministratore
    /// (pkexec): restano a mano, con una riga nella barra di stato. Se qualcosa non va: una riga nel registro, nessuna
    /// finestra, e un altro tentativo dopo 24 ore.
    /// </summary>
    private async Task InstallAutomaticallyAsync(LinuxUpdater updater, LinuxInstallInfo install, ReleaseInfo release, ReleaseAsset? asset)
    {
        var version = release.Version.ToString(3);
        if (asset is null)
        {
            Notice($"È disponibile la versione {version}: questa installazione non si aggiorna da sola. Pagina della release: {release.PageUrl}");
            return;
        }
        if (install.Kind != LinuxInstallKind.AppImage)
        {
            Notice($"È disponibile la versione {version}: per installarla serve la password di amministratore. Aiuto, Controlla aggiornamenti.");
            return;
        }
        if (_relaunchInstall is not null && _relaunchVersion is { } waiting && waiting >= release.Version)
            return; // già sostituita: si aspetta solo di riaprire
        var now = DateTime.UtcNow;
        if (!AutoInstallAttempts.CanTry(AppInfo.Version, now))
            return;
        AutoInstallAttempts.Record(release.Version, now);
        var download = await UpdateDownload(release, asset, new Progress<double>(), _shutdown.Token);
        if (!download.IsVerified || download.InstallerPath is null)
        {
            AutoInstallFailed(version, "scaricamento non riuscito: " + download.Message);
            return;
        }
        var result = await updater.InstallAsync(install, download.InstallerPath, _shutdown.Token);
        if (!result.IsInstalled)
        {
            AutoInstallFailed(version, result.Message);
            return;
        }
        AppLog.Default?.Info($"Aggiornamento automatico: AppImage sostituita con la {version}, si riapre quando non ci sono sessioni aperte");
        Notice($"RdpManager {version} è installato: si riapre da solo quando non ci sono sessioni aperte.");
        WatchForRelaunch(install, release.Version);
    }

    private void AutoInstallFailed(string version, string reason) =>
        AppLog.Default?.Warning($"Aggiornamento automatico a {version} non riuscito: {reason.TrimEnd()} Resta la versione {AppInfo.VersionText}; riprovo fra 24 ore.");

    private void WatchForRelaunch(LinuxInstallInfo install, Version version)
    {
        _relaunchInstall = install;
        _relaunchVersion = version;
        _relaunchQuietSinceUtc = DateTime.UtcNow;
        _relaunchWatch ??= new Timer(_ => TryRelaunchAfterUpdate(), null, RelaunchCheckInterval, RelaunchCheckInterval);
    }

    /// <summary>
    /// Riapre il programma aggiornato se non ci sono sessioni da almeno <see cref="RelaunchQuietTime"/> e la finestra non è
    /// in uso (o è bloccata). Vero se l'ha fatto. Le sessioni aperte non si chiudono mai.
    /// </summary>
    public bool TryRelaunchAfterUpdate()
    {
        if (_relaunchInstall is not { } install || _shutdown.IsCancellationRequested)
            return false;
        var now = DateTime.UtcNow;
        int tabs = Ui.Invoke(() => Tabs.Count);
        if (tabs > 0)
            _relaunchQuietSinceUtc = now;
        // File che vanno o vengono: la chiusura li metterebbe in attesa fino al prossimo avvio.
        bool busy = _transfers is { AnyActive: true };
        if (busy)
            _relaunchQuietSinceUtc = now;
        bool inUse = !IsLocked && Ui.IsInUse;
        var wait = AutoInstallPolicy.Check(new AutoInstallState(true, false, busy, tabs, false, now - _relaunchQuietSinceUtc,
            inUse, TimeSpan.Zero), RelaunchQuietTime);
        if (wait != AutoInstallWait.None)
            return false;
        _relaunchInstall = null;
        _relaunchWatch?.Dispose();
        _relaunchWatch = null;
        AppLog.Default?.Info($"Aggiornamento: riapro RdpManager {_relaunchVersion?.ToString(3)}");
        Updater.Relaunch(install);
        Ui.Invoke(() =>
        {
            ExitCommand.Execute(null);
            return 0;
        });
        return true;
    }

    private async Task UpdateFallbackAsync(ReleaseInfo release, string message)
    {
        Notice(message);
        await Ui.ShowUpdateMessageAsync("Aggiornamento non riuscito", message + "\n\nPremi OK per aprire la pagina della release e scaricare il file a mano.");
        Ui.OpenUrl(release.PageUrl);
    }

    /// <summary>Controllo automatico all'avvio: un errore imprevisto non si perde in silenzio, finisce nel registro e in un avviso.</summary>
    private async Task CheckUpdatesAtStartupAsync()
    {
        try
        {
            await CheckUpdatesAsync(manual: false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Default?.Info("Aggiornamento automatico non riuscito: " + ex);
            Notice("Aggiornamento automatico non riuscito: " + ex.Message);
        }
    }

    // --- Elenco rapido per l'area di notifica ---

    /// <summary>Connessioni da offrire nel menu dell'area di notifica: aperte, preferite, recenti.</summary>
    public IReadOnlyList<RdpConnection> OpenConnections() =>
        Tabs.Select(t => Document.Find(t.Session.ConnectionId)).OfType<RdpConnection>().ToList();
}
