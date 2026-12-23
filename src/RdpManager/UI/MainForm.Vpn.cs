using RdpManager.Core;
using RdpManager.Vpn;

namespace RdpManager.UI;

/// <summary>Voce «VPN (WireGuard)…» del menu Strumenti.</summary>
public sealed partial class MainForm
{
    private VpnForm? _vpn;

    internal void ShowVpn()
    {
        ResetVpnAutoReconnect();
        if (_vpn is { IsDisposed: false } open)
        {
            open.Activate();
            return;
        }
        _vpn = new VpnForm(CreateTunnel(), importFile: (owner, path) => ImportConfigFileAsync(path, owner))
        {
            Registrar = () => _sync.SignedIn ? _sync.RequestVpnAsync : null,
            SwitchToClient = SwitchToMarshmelloVpnAsync,
        };
        _vpn.FormClosed += (_, _) => _vpn = null;
        _vpn.Show(this);
    }

    internal static WireGuardNtTunnel CreateTunnel()
    {
        var staging = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RdpManager", "vpn");
        var exe = Environment.ProcessPath ?? Application.ExecutablePath;
        var programData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RdpManager");
        return new WireGuardNtTunnel(new ProcessElevator(exe), new ScControl(), staging,
            VpnPaths.InstalledHash(programData), VpnPaths.Status(programData),
            VpnPaths.InboxConf(programData, VpnDefaults.TunnelName));
    }

    /// <summary>File di configurazione dato sulla riga di comando (<c>RdpManager.exe file.rdpmconfig</c>, doppio clic): si importa all'apertura.</summary>
    internal string? PendingConfigFile { get; set; }

    /// <summary>Chiede il file con la finestra «Apri» e lo importa; null se si annulla.</summary>
    internal static string? PickConfigFile(IWin32Window owner)
    {
        using var open = new OpenFileDialog
        {
            Title = "Carica file di configurazione",
            Filter = "File di configurazione RdpManager (*.rdpmconfig)|*.rdpmconfig|Configurazione WireGuard (*.conf)|*.conf|Tutti i file (*.*)|*.*",
            CheckFileExists = true,
        };
        return open.ShowDialog(owner) == DialogResult.OK ? open.FileName : null;
    }

    private void RunPendingConfigFile()
    {
        if (PendingConfigFile is not { } path)
            return;
        PendingConfigFile = null;
        BeginInvoke(async () => await ImportConfigFileAsync(path, this));
    }

    /// <summary>
    /// Importa un file di configurazione: salva tutto, registra il PC col server se serve, accende la VPN
    /// (servizio o inbox, nessun UAC in più di quelli già previsti) e mostra il riepilogo «Fatto».
    /// </summary>
    internal async Task ImportConfigFileAsync(string path, IWin32Window? owner = null)
    {
        owner ??= this;
        ConfigImportReport report;
        try
        {
            UseWaitCursor = true;
            report = await ImportWithClientAsync(path) ?? await ConfigFileImporter.ImportFileAsync(path, _sync, ConnectTunnelAsync, ct: _shutdownCts.Token);
        }
        catch (ConfigFileException ex)
        {
            MessageBox.Show(owner, "Il file di configurazione non è valido.\n\n" + ex.Message, "Configurazione", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        catch (FileNotFoundException ex)
        {
            MessageBox.Show(owner, ex.Message, "Configurazione", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (!IsDisposed)
                UseWaitCursor = false;
        }
        AppLog.Default?.Info("File di configurazione importato: " + (report.Complete ? "completo" : "da completare"));
        if (_sync.SignedIn && !IsDisposed)
            _ = RunSyncAsync(manual: false);
        MessageBox.Show(owner, report.Text, "Configurazione: " + report.Title, MessageBoxButtons.OK,
            report.Complete ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    /// <summary>
    /// marshmelloVPN installata e file con la sezione VPN: qui si importa il resto (server, account) e la VPN la configura
    /// marshmelloVPN (<c>marshmelloVPN.exe --configura file</c>). Null = niente marshmelloVPN o file senza VPN: import normale.
    /// </summary>
    private async Task<ConfigImportReport?> ImportWithClientAsync(string path)
    {
        if (!await Task.Run(() => MarshmelloVpnInstall.IsInstalled(new ScControl())))
            return null;
        var file = RdpmConfigFile.Load(path);
        if (file.Vpn is null)
            return null;
        var report = await ConfigFileImporter.ImportAsync(file with { Vpn = null }, _sync, null, ct: _shutdownCts.Token);
        var line = MarshmelloVpnInstall.Configure(path, VpnLog)
            ? "La VPN la configura marshmelloVPN: segui la sua finestra."
            : "Questo file contiene la VPN: aprilo con marshmelloVPN (icona di marshmelloVPN › «Carica file di configurazione…»).";
        return report with { Lines = [.. report.Lines, line] };
    }

    private static Task<string?> ConnectTunnelAsync(WireGuardConfig config, CancellationToken ct) => Task.Run<string?>(() =>
    {
        if (!Vpn.WireGuardNative.DllPresent)
            return "manca wireguard.dll accanto al programma.";
        try
        {
            CreateTunnel().Accendi(config);
            return null;
        }
        catch (Exception ex) when (ex is Vpn.VpnException or ArgumentException or InvalidOperationException)
        {
            return ex.Message;
        }
    }, ct);

    /// <summary>
    /// Connessione automatica all'avvio: con un profilo completo e l'opzione attiva accende il tunnel (wireguard-nt è già
    /// dentro il programma, niente da installare), anche senza account. Restituisce una riga di stato ("" = niente da dire).
    /// </summary>
    internal async Task<string> AutoConnectVpnAsync()
    {
        try
        {
            if (IsDisposed || _shutdownCts.IsCancellationRequested)
                return "";
            var profile = VpnProfile.Load();
            if (!VpnProvisioning.ShouldAutoConnect(profile))
                return "";
            if (VpnClientGuard.IsManagedByClient(new ScControl(), msg => AppLog.Default?.Info(msg)))
            {
                AppLog.Default?.Info(VpnClientGuard.SkipMessage);
                return "";
            }
            if (!Vpn.WireGuardNative.DllPresent)
                return "VPN non collegata: manca wireguard.dll accanto al programma.";
            return await Task.Run(() => VpnAutoStart.Run(profile, CreateTunnel(), new ScControl(), p => p.Save()));
        }
        catch (Exception ex) when (ex is Vpn.VpnException or ArgumentException or InvalidOperationException)
        {
            AppLog.Default?.Info("Connessione automatica della VPN non riuscita: " + ex.Message);
            return "VPN non collegata: " + ex.Message;
        }
    }

    private async Task AfterVpnUpAsync()
    {
        await WaitForVpnHandshakeAsync();
        await RefreshVpnFolderAsync();
    }

    private readonly VpnKeyWatchdog _keyWatchdog = new();

    /// <summary>
    /// Tunnel acceso ma senza handshake: una volta sola (finché il programma resta aperto) si rimanda al server la chiave
    /// pubblica attuale, nel caso il server abbia una chiave vecchia. Nessuna chiave nuova, nessun segreto nel log.
    /// </summary>
    internal async Task RecoverVpnKeyAsync()
    {
        try
        {
            if (IsDisposed || !_sync.SignedIn || _shutdownCts.IsCancellationRequested)
                return;
            if (VpnClientGuard.IsManagedByClient(new ScControl()))
                return; // la chiave di marshmelloVPN la gestisce marshmelloVPN
            var unreachable = CreateTunnel().Dettagli is { } d
                && d.ServerUnreachable(DateTime.UtcNow, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5));
            if (!unreachable || !_keyWatchdog.TryBegin(true))
                return;
            var profile = VpnProfile.Load();
            var result = await VpnKeySync.ReRegisterAsync(profile, _sync.RequestVpnAsync, _shutdownCts.Token);
            AppLog.Default?.Info("VPN senza handshake: " + result.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Profilo nato prima dell'endpoint LAN: lo si chiede una volta al server e, se arriva e il tunnel è acceso, si rimette la
    /// configurazione (dalla cartella d'ingresso, senza UAC). Senza, un PC nella LAN del server passa dal nome pubblico e
    /// dipende dall'hairpin NAT del router, che il FRITZ!Box perde dopo un'interruzione.
    /// </summary>
    private async Task<string> RefreshLanEndpointAsync(VpnProfile before)
    {
        if (VpnClientGuard.IsManagedByClient(new ScControl(), msg => AppLog.Default?.Info(msg)))
            return "";
        var profile = await VpnProvisioning.EnsureAsync(_sync, ct: _shutdownCts.Token);
        if (profile is null || profile.LanEndpoint.Length == 0 || profile.LanEndpoint == before.LanEndpoint)
            return "";
        AppLog.Default?.Info("VPN: endpoint LAN ricevuto dal server (" + profile.LanEndpoint + ")");
        if (!Vpn.WireGuardNative.DllPresent)
            return "";
        var tunnel = CreateTunnel();
        if (tunnel.Stato is not (TunnelState.Acceso or TunnelState.InAvvio))
            return "";
        var config = profile.ToConfig();
        await Task.Run(() =>
        {
            tunnel.Spegni();
            tunnel.Accendi(config);
        });
        return "VPN aggiornata: nella rete del server si collega direttamente (" + profile.LanEndpoint + ").";
    }

    /// <summary>
    /// Il server può traslocare su un'altra macchina della sua rete: con l'elenco dei PC pubblica l'indirizzo che ha adesso
    /// (<see cref="VpnServerLan"/>, letto a ogni giro della cartella marshmelloVPN). Se è diverso da quello del profilo lo si
    /// salva e, col tunnel acceso, si rimette la configurazione come in <see cref="RefreshLanEndpointAsync"/>. Con
    /// marshmelloVPN installato non si tocca niente: il suo profilo lo segue lui.
    /// </summary>
    private async Task FollowServerLanAsync()
    {
        try
        {
            var lan = _sync.VpnServerLanEndpoint;
            if (lan.Length == 0 || IsDisposed || _shutdownCts.IsCancellationRequested || VpnProfile.Load().LanEndpoint == lan)
                return;
            if (VpnClientGuard.IsManagedByClient(new ScControl()))
                return;
            if (VpnServerLan.Follow(lan) is not { } profile)
                return;
            AppLog.Default?.Info("VPN: il server ha un nuovo indirizzo nella sua rete (" + profile.LanEndpoint + ")");
            if (!Vpn.WireGuardNative.DllPresent)
                return;
            var tunnel = CreateTunnel();
            if (tunnel.Stato is not (TunnelState.Acceso or TunnelState.InAvvio))
                return;
            var config = profile.ToConfig();
            await Task.Run(() =>
            {
                tunnel.Spegni();
                tunnel.Accendi(config);
            });
            if (!IsDisposed)
                ShowNotice("VPN aggiornata: il server ha un nuovo indirizzo nella sua rete (" + profile.LanEndpoint + ").");
        }
        catch (Exception ex) when (ex is Vpn.VpnException or ArgumentException or InvalidOperationException
                                       or System.IO.IOException or UnauthorizedAccessException)
        {
            AppLog.Default?.Info("VPN: il nuovo indirizzo del server non è stato applicato: " + ex.Message);
        }
    }

    private VpnReconfirm? _vpnReconfirm;

    /// <summary>
    /// La riconferma del profilo (<see cref="VpnReconfirm"/>), nel giro di controllo della VPN: un minuto dopo l'avvio o
    /// dopo un'accensione, poi ogni 15 minuti, solo nell'account e senza marshmelloVPN installato. Con un indirizzo nuovo il
    /// tunnel integrato acceso si riaccende col profilo salvato (<see cref="VpnReconfirmTunnel"/>).
    /// </summary>
    private async Task ReconfirmVpnAsync()
    {
        if (_vpnReconfirm is not { } reconfirm || IsDisposed || _shutdownCts.IsCancellationRequested)
            return;
        try
        {
            var result = await reconfirm.TickAsync(_shutdownCts.Token);
            if (!result.TunnelChanged || IsDisposed || !Vpn.WireGuardNative.DllPresent)
                return;
            var line = await Task.Run(() => VpnReconfirmTunnel.Apply(result, CreateTunnel()));
            if (line.Length > 0 && !IsDisposed)
                ShowNotice(line);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is Vpn.VpnException or ArgumentException or InvalidOperationException
                                       or System.IO.IOException or UnauthorizedAccessException)
        {
            AppLog.Default?.Info("VPN: il nuovo indirizzo di questo PC non è stato applicato al tunnel: " + ex.Message);
        }
    }

    /// <summary>
    /// VPN automatica: se questo PC non ha ancora un profilo e si è nell'account, lo ottiene dal server (chiavi create qui,
    /// al server va solo la pubblica) e accende il tunnel. Restituisce una riga di stato per chi l'ha chiamata ("" = niente da fare).
    /// </summary>
    internal async Task<string> EnsureVpnAsync()
    {
        try
        {
            if (IsDisposed || !_sync.SignedIn || _shutdownCts.IsCancellationRequested)
                return "";
            var before = VpnProfile.Load();
            if (!VpnProvisioning.NeedsProvisioning(before))
                return before.LanEndpointAsked ? "" : await RefreshLanEndpointAsync(before);
            if (VpnClientGuard.IsManagedByClient(new ScControl(), msg => AppLog.Default?.Info(msg)))
            {
                AppLog.Default?.Info(VpnClientGuard.SkipMessage);
                return "";
            }
            var profile = await VpnProvisioning.EnsureAsync(_sync, ct: _shutdownCts.Token);
            if (profile is null)
                return "";
            AppLog.Default?.Info("VPN: profilo ottenuto dal server, indirizzo " + profile.Address);
            if (!Vpn.WireGuardNative.DllPresent)
                return "VPN configurata. Manca wireguard.dll accanto al programma: la VPN non si può accendere.";
            var config = profile.ToConfig();
            await Task.Run(() => CreateTunnel().Accendi(config));
            // Registrata e accesa: la cartella si rifà subito, senza aspettare il giro dei 5 minuti.
            _ = AfterVpnUpAsync();
            return "VPN configurata e accesa (indirizzo " + profile.Address + ").";
        }
        catch (SyncServerException ex) when (ex.Code == "vpn_disabled")
        {
            return ""; // il server non offre la VPN automatica: niente avviso a ogni avvio
        }
        catch (OperationCanceledException) when (IsDisposed || _shutdownCts.IsCancellationRequested)
        {
            return ""; // il programma si sta chiudendo: non è un errore della VPN
        }
        catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or Vpn.VpnException
                                       or ArgumentException or InvalidOperationException or FormatException or OperationCanceledException)
        {
            AppLog.Default?.Info("VPN automatica non riuscita: " + ex.Message);
            return "VPN non configurata: " + ex.Message;
        }
    }
}
