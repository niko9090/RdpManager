using RdpManager.Core;
using RdpManager.Linux.ViewModels;
using RdpManager.Platform.Linux;

namespace RdpManager.Linux.Features;

/// <summary>
/// Pannello «VPN (WireGuard)»: chiavi, frammento per il server, endpoint e accensione del tunnel (NetworkManager o
/// wg-quick con pkexec, via <see cref="LinuxWireGuard"/>), più il profilo automatico dal server (provisioning).
/// </summary>
public sealed class VpnViewModel : ViewModelBase
{
    private readonly VpnProfile _profile;
    private readonly string _profilePath;
    private readonly LinuxWireGuard _tunnel;
    private readonly SyncService? _sync;
    private readonly IShellUi _ui;
    private readonly IDialogService _dialogs;
    private string _pcName, _address, _endpoint, _serverKey;
    private string _publicKey = "", _fragment = "", _status = "Spenta", _message = "";
    private bool _connected, _busy;

    private readonly string? _dataFolder;
    private readonly LinuxWireGuardInstaller _installer;
    private bool _toolsMissing, _installing;
    private string _installMessage = "";

    public RelayCommand InstallCommand { get; }

    /// <summary>Vero se mancano wg / wg-quick (pacchetto wireguard-tools): la finestra lo dice e offre «Installa WireGuard».</summary>
    public bool ToolsMissing
    {
        get => _toolsMissing;
        private set { if (Set(ref _toolsMissing, value)) { OnPropertyChanged(nameof(InstallNotice)); InstallCommand.RaiseCanExecuteChanged(); } }
    }

    public string InstallNotice => ToolsMissing
        ? "WireGuard non è installato su questo PC (mancano wg e wg-quick). Senza, la VPN non si può accendere con wg-quick."
        : "";

    /// <summary>Avanzamento ed esito dell'installazione.</summary>
    public string InstallMessage
    {
        get => _installMessage;
        private set { if (Set(ref _installMessage, value)) OnPropertyChanged(nameof(HasInstallMessage)); }
    }

    public bool HasInstallMessage => _installMessage.Length > 0;

    public bool Installing { get => _installing; private set => Set(ref _installing, value); }

    /// <summary>Connessione automatica (all'avvio e se cade): attiva di default.</summary>
    public bool AutoConnect
    {
        get => _profile.AutoConnect;
        set
        {
            if (_profile.AutoConnect == value)
                return;
            _profile.AutoConnect = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// «Collegamento»: 0 = automatico (WireGuard in UDP e, se la rete lo blocca, via HTTPS), 1 = sempre via HTTPS. Salvato
    /// nel profilo (i profili vecchi sono automatici); con la VPN accesa vale subito (<see cref="ModeChange"/>).
    /// </summary>
    public int ConnectionModeIndex
    {
        get => _profile.SempreViaHttps ? 1 : 0;
        set
        {
            var always = value == 1;
            if (_profile.SempreViaHttps == always)
                return;
            _profile.SempreViaHttps = always;
            OnPropertyChanged();
            ModeChange = ApplyConnectionModeAsync();
        }
    }

    /// <summary>L'ultimo cambio di <see cref="ConnectionModeIndex"/> (salvataggio e, con la VPN accesa, riaccensione).</summary>
    public Task ModeChange { get; private set; } = Task.CompletedTask;

    private async Task ApplyConnectionModeAsync()
    {
        Persist();
        if (Busy)
            return; // un'altra operazione in corso: il collegamento scelto vale dalla prossima accensione
        Busy = true;
        try
        {
            if (!await _tunnel.IsConnectedAsync())
                return;
            Status = "In avvio…";
            var r = await _tunnel.RestartAsync(_profile.ToConfig());
            Message = !r.Success ? "Collegamento non cambiato: " + r.Message
                : _tunnel.CurrentPath == LinuxVpnPath.Relay ? "VPN ricollegata via HTTPS."
                : "VPN ricollegata: WireGuard in UDP, via HTTPS solo se la rete lo blocca.";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException
                                       or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            Message = ex.Message;
        }
        finally
        {
            Busy = false;
        }
        await RefreshStateAsync();
    }

    /// <summary>Installa wireguard-tools col gestore pacchetti (password con pkexec); poi, con un profilo pronto, accende la VPN.</summary>
    public async Task InstallWireGuardAsync()
    {
        if (Busy || !ToolsMissing)
            return;
        Busy = true;
        Installing = true;
        try
        {
            var progress = new Progress<string>(m => InstallMessage = m);
            var r = await _installer.InstallAsync(progress);
            InstallMessage = r.Message;
            ToolsMissing = !_installer.ToolsPresent;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException
                                       or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            InstallMessage = "Installazione di WireGuard non riuscita: " + ex.Message;
        }
        finally
        {
            Installing = false;
            Busy = false;
        }
        if (!ToolsMissing && VpnProvisioning.ShouldAutoConnect(_profile) && !IsConnected)
        {
            InstallMessage += " Collego la VPN…";
            await ToggleAsync();
        }
    }

    public VpnViewModel(LinuxWireGuard tunnel, SyncService? sync, IShellUi ui, IDialogService dialogs, string? profilePath = null,
        string? dataFolder = null, LinuxWireGuardInstaller? installer = null)
    {
        _installer = installer ?? new LinuxWireGuardInstaller();
        _toolsMissing = !_installer.ToolsPresent;
        InstallCommand = new RelayCommand(() => _ = InstallWireGuardAsync(), () => !Busy && ToolsMissing);
        _dataFolder = dataFolder;
        _tunnel = tunnel;
        _sync = sync;
        _ui = ui;
        _dialogs = dialogs;
        _profilePath = profilePath ?? VpnProfile.DefaultPath;
        _profile = VpnProfile.Load(_profilePath);
        if (_profile.PcName.Length == 0)
            _profile.PcName = Environment.MachineName;
        if (_profile.Address.Length == 0)
            _profile.Address = WireGuardConfig.AddressFromName(_profile.PcName) ?? "";
        _pcName = _profile.PcName;
        _address = _profile.Address;
        _endpoint = _profile.Endpoint;
        _serverKey = _profile.ServerPublicKey;

        GenerateKeysCommand = new RelayCommand(() => _ = GenerateKeysAsync(), () => !Busy);
        CopyFragmentCommand = new RelayCommand(() => _ = _ui.SetClipboardTextAsync(Fragment), () => Fragment.Length > 0);
        ToggleCommand = new RelayCommand(() => _ = ToggleAsync(), () => !Busy);
        ProvisionCommand = new RelayCommand(() => _ = ProvisionAsync(), () => !Busy && _sync is { SignedIn: true });
        ImportConfigCommand = new RelayCommand(() => _ = PickAndImportAsync(), () => !Busy && _sync is not null);
        RefreshKeys();
    }

    /// <summary>«Carica file di configurazione…»: il percorso normale, senza campi da compilare.</summary>
    public RelayCommand ImportConfigCommand { get; }

    public string ImportExplanation =>
        "Per usare marshmelloVPN basta caricare il file di configurazione che ti ha dato chi gestisce il server: "
        + "il programma registra questo PC e accende marshmelloVPN. Niente da compilare.";

    private async Task PickAndImportAsync()
    {
        var path = await _ui.PickFileAsync("Carica file di configurazione", "File di configurazione RdpManager", "*.rdpmconfig", "*.conf");
        if (path is not null)
            await ImportConfigFileAsync(path);
    }

    /// <summary>
    /// Importa un file .rdpmconfig (o un .conf WireGuard): salva server e profilo VPN, registra il PC e accende la VPN
    /// con <see cref="LinuxWireGuard.EnsureConnectedAsync"/>. Il riepilogo finisce in <see cref="Message"/>.
    /// </summary>
    public async Task ImportConfigFileAsync(string path)
    {
        if (_sync is null || Busy)
            return;
        Persist();
        Busy = true;
        try
        {
            Message = await LinuxConfigImport.ImportAsync(path, _sync, _tunnel, _profilePath, _dataFolder);
            var fresh = VpnProfile.Load(_profilePath);
            _profile.PcName = fresh.PcName;
            _profile.Address = fresh.Address;
            _profile.Endpoint = fresh.Endpoint;
            _profile.ServerPublicKey = fresh.ServerPublicKey;
            _profile.Dns = fresh.Dns;
            _profile.AllowedIPs = fresh.AllowedIPs;
            _profile.PersistentKeepalive = fresh.PersistentKeepalive;
            _profile.PrivateKeyProtected = fresh.PrivateKeyProtected;
            _profile.Relay = fresh.Relay;
            _profile.LanEndpoint = fresh.LanEndpoint;
            PcName = _profile.PcName;
            Address = _profile.Address;
            Endpoint = _profile.Endpoint;
            ServerPublicKey = _profile.ServerPublicKey;
        }
        finally
        {
            Busy = false;
        }
        try { RefreshKeys(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        await RefreshStateAsync();
    }

    public RelayCommand GenerateKeysCommand { get; }
    public RelayCommand CopyFragmentCommand { get; }
    public RelayCommand ToggleCommand { get; }
    public RelayCommand ProvisionCommand { get; }

    public string PcName { get => _pcName; set => Set(ref _pcName, value); }
    public string Address { get => _address; set => Set(ref _address, value); }
    public string Endpoint { get => _endpoint; set => Set(ref _endpoint, value); }
    public string ServerPublicKey { get => _serverKey; set => Set(ref _serverKey, value); }
    public string PublicKey { get => _publicKey; private set => Set(ref _publicKey, value); }
    public string Fragment { get => _fragment; private set { if (Set(ref _fragment, value)) CopyFragmentCommand.RaiseCanExecuteChanged(); } }
    public string Status { get => _status; private set => Set(ref _status, value); }

    /// <summary>Ultimo errore o esito (avvio, arresto, provisioning).</summary>
    public string Message { get => _message; private set => Set(ref _message, value); }

    public bool IsConnected { get => _connected; private set { if (Set(ref _connected, value)) OnPropertyChanged(nameof(ToggleText)); } }

    public string ToggleText => IsConnected ? "Spegni marshmelloVPN" : "Accendi marshmelloVPN";

    public bool Busy
    {
        get => _busy;
        private set
        {
            if (!Set(ref _busy, value))
                return;
            GenerateKeysCommand.RaiseCanExecuteChanged();
            ToggleCommand.RaiseCanExecuteChanged();
            ProvisionCommand.RaiseCanExecuteChanged();
            ImportConfigCommand.RaiseCanExecuteChanged();
            InstallCommand.RaiseCanExecuteChanged();
        }
    }

    public bool CanProvision => _sync is { SignedIn: true };

    public string BackendNote =>
        "Su Linux la VPN usa NetworkManager (nmcli) se c'è, altrimenti wg-quick: in quel caso il sistema chiede la password di "
        + "amministratore (pkexec). Se la rete blocca WireGuard la VPN passa da sola al collegamento via HTTPS (stesso server, "
        + "porta della sincronizzazione): con wg-quick anche i cambi chiedono la password, al massimo due volte per accensione "
        + "(il passaggio e il ritorno all'UDP).";

    /// <summary>Scrive i campi nel profilo e lo salva (alla chiusura del pannello e prima di accendere).</summary>
    public void Persist()
    {
        _profile.PcName = PcName.Trim();
        _profile.Address = Address.Trim();
        var endpoint = Endpoint.Trim();
        if (!string.Equals(VpnRelay.EndpointHost(_profile.Endpoint), VpnRelay.EndpointHost(endpoint), StringComparison.OrdinalIgnoreCase))
            _profile.Relay = ""; // altro server: il collegamento via HTTPS di quello di prima non vale, si ricava dall'endpoint
        _profile.Endpoint = endpoint;
        _profile.ServerPublicKey = ServerPublicKey.Trim();
        _profile.Save(_profilePath);
        RefreshKeys();
    }

    public async Task GenerateKeysAsync()
    {
        if (Busy)
            return;
        VpnRegistrar? register = _sync is { SignedIn: true } ? _sync.RequestVpnAsync : null;
        if (_profile.HasKey && !await _dialogs.ConfirmAsync("marshmelloVPN",
                register is not null && VpnKeySync.IsRegistered(_profile)
                    ? "Esiste già una chiave. Ne creo una nuova e la registro sul server: se il server non risponde resta quella attuale. Continuare?"
                    : "Esiste già una chiave. Crearne una nuova scollega questo PC dal server finché non aggiungi il nuovo frammento. Continuare?"))
            return;
        Busy = true;
        VpnKeyResult result;
        try
        {
            result = await VpnKeySync.RotateAsync(_profile, _profilePath, register);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result = new VpnKeyResult(false, "Impossibile salvare le chiavi: " + ex.Message);
        }
        finally
        {
            Busy = false;
        }
        if (result.Ok)
        {
            PcName = _profile.PcName;
            Address = _profile.Address;
            Endpoint = _profile.Endpoint;
            ServerPublicKey = _profile.ServerPublicKey;
            Persist();
        }
        else
            RefreshKeys();
        Message = result.Message;
        if (result.Ok && result.RegisteredOnServer)
            await RestartTunnelIfUpAsync();
    }

    /// <summary>
    /// Chiave nuova registrata: il tunnel acceso ha ancora la vecchia e non farebbe handshake. Lo si ferma e lo si riaccende
    /// col profilo nuovo, sulla stessa istanza (<see cref="LinuxWireGuard"/> serializza i comandi).
    /// </summary>
    private async Task RestartTunnelIfUpAsync()
    {
        Busy = true;
        try
        {
            if (!await _tunnel.IsConnectedAsync())
                return;
            await _tunnel.DisconnectAsync();
            var r = await _tunnel.ConnectAsync(_profile.ToConfig());
            Message += r.Success ? " Ho ricollegato la VPN con la chiave nuova." : " Non sono riuscito a ricollegare la VPN: " + r.Message;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException
                                       or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            Message += " Non sono riuscito a ricollegare la VPN: " + ex.Message;
        }
        finally
        {
            Busy = false;
        }
        await RefreshStateAsync();
    }

    private void RefreshKeys()
    {
        var pub = _profile.PublicKey;
        PublicKey = pub ?? "";
        var addrOk = IsCidr(_profile.Address);
        Fragment = pub is not null && addrOk ? WireGuardConfig.BuildServerPeerFragment(pub, _profile.Address, _profile.PcName) : "";
        OnPropertyChanged(nameof(CanProvision));
        ProvisionCommand.RaiseCanExecuteChanged();
    }

    /// <summary>Indirizzo IPv4 con prefisso, per esempio 10.66.0.2/32.</summary>
    internal static bool IsCidr(string? text)
    {
        var parts = (text ?? "").Trim().Split('/');
        return parts.Length == 2 && System.Net.IPAddress.TryParse(parts[0], out var ip)
               && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
               && int.TryParse(parts[1], out var prefix) && prefix is >= 0 and <= 32;
    }

    public async Task ToggleAsync()
    {
        if (Busy)
            return;
        Persist();
        Busy = true;
        try
        {
            if (await _tunnel.IsConnectedAsync())
            {
                Status = "In arresto…";
                var r = await _tunnel.DisconnectAsync();
                Message = r.Message;
            }
            else
            {
                if (!_profile.HasKey)
                {
                    Message = "Prima crea le chiavi.";
                    return;
                }
                Status = "In avvio…";
                var r = await _tunnel.EnsureConnectedAsync(_profile.ToConfig());
                Message = r.Message;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException
                                       or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            Message = ex.Message;
        }
        finally
        {
            Busy = false;
        }
        await RefreshStateAsync();
    }

    public async Task RefreshStateAsync()
    {
        try
        {
            IsConnected = await _tunnel.IsConnectedAsync();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException
                                       or UnauthorizedAccessException or OperationCanceledException)
        {
            IsConnected = false;
        }
        Status = !IsConnected ? "Spenta" : _tunnel.CurrentPath == LinuxVpnPath.Relay ? "Accesa via HTTPS" : "Accesa";
    }

    /// <summary>Chiede al server il profilo di questo PC (chiavi create qui, al server va solo la pubblica).</summary>
    public async Task ProvisionAsync()
    {
        if (_sync is not { SignedIn: true } || Busy)
            return;
        Persist();
        Busy = true;
        try
        {
            var profile = await VpnProvisioning.EnsureAsync(_sync, _profilePath, PcName);
            if (profile is null)
            {
                Message = "Per ottenere la VPN dal server devi prima accedere all'account.";
                return;
            }
            Address = profile.Address;
            Endpoint = profile.Endpoint;
            ServerPublicKey = profile.ServerPublicKey;
            PcName = profile.PcName;
            _profile.Address = profile.Address;
            _profile.Endpoint = profile.Endpoint;
            _profile.ServerPublicKey = profile.ServerPublicKey;
            _profile.PcName = profile.PcName;
            _profile.Relay = profile.Relay;
            _profile.LanEndpoint = profile.LanEndpoint;
            Message = "Profilo ottenuto dal server (indirizzo " + profile.Address + "). Ora puoi accendere la VPN.";
        }
        catch (SyncServerException ex) when (ex.Code == "vpn_disabled")
        {
            Message = "Questo server non offre la VPN automatica: usa il frammento qui sopra.";
        }
        catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or ArgumentException
                                       or InvalidOperationException or FormatException or IOException
                                       or UnauthorizedAccessException or OperationCanceledException)
        {
            Message = "VPN non configurata: " + ex.Message;
        }
        finally
        {
            Busy = false;
            try { RefreshKeys(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        }
    }

    /// <summary>
    /// VPN automatica dopo l'accesso: se questo PC non ha ancora un profilo e si è nell'account, lo ottiene dal server e accende
    /// il tunnel. Restituisce una riga di stato ("" = niente da fare).
    /// </summary>
    public static async Task<string> EnsureAsync(SyncService sync, LinuxWireGuard tunnel, string? profilePath = null, CancellationToken ct = default)
    {
        try
        {
            if (!sync.SignedIn)
                return "";
            var before = VpnProfile.Load(profilePath);
            if (!VpnProvisioning.NeedsProvisioning(before))
            {
                // Profilo nato prima dell'endpoint LAN: lo si chiede una volta al server; se arriva e la VPN è accesa si
                // ricollega (con NetworkManager non chiede la password; con wg-quick vale dalla prossima accensione). Via
                // HTTPS no: il ponte non usa l'endpoint LAN (vedi FollowServerLanAsync).
                if (before.LanEndpointAsked)
                    return "";
                var refreshed = await VpnProvisioning.EnsureAsync(sync, profilePath, ct: ct);
                if (refreshed is null || refreshed.LanEndpoint.Length == 0 || refreshed.LanEndpoint == before.LanEndpoint)
                    return "";
                AppLog.Default?.Info("VPN: endpoint LAN ricevuto dal server (" + refreshed.LanEndpoint + ")");
                if (tunnel.RelayInUse || await tunnel.GetBackendAsync(ct) != LinuxVpnBackend.NetworkManager || !await tunnel.IsConnectedAsync(ct))
                    return "";
                var again = await tunnel.ConnectAsync(refreshed.ToConfig(), ct);
                return again.Success ? "VPN aggiornata con l'endpoint LAN del server." : "";
            }
            var profile = await VpnProvisioning.EnsureAsync(sync, profilePath, ct: ct);
            if (profile is null)
                return "";
            AppLog.Default?.Info("VPN: profilo ottenuto dal server, indirizzo " + profile.Address);
            var result = await tunnel.EnsureConnectedAsync(profile.ToConfig(), ct);
            return result.Success
                ? "VPN configurata e accesa (indirizzo " + profile.Address + ")."
                : "VPN configurata ma non accesa: " + result.Message;
        }
        catch (SyncServerException ex) when (ex.Code == "vpn_disabled")
        {
            return ""; // il server non offre la VPN automatica
        }
        catch (OperationCanceledException)
        {
            return "";
        }
        catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or ArgumentException
                                       or InvalidOperationException or FormatException or IOException
                                       or UnauthorizedAccessException)
        {
            AppLog.Default?.Info("VPN automatica non riuscita: " + ex.Message);
            return "VPN non configurata: " + ex.Message;
        }
    }

    /// <summary>
    /// Dopo una riconferma (<see cref="VpnReconfirm"/>) con un indirizzo nuovo per questo PC: col tunnel acceso e
    /// NetworkManager lo si reimporta col profilo nuovo, nello stesso modo di adesso (UDP o via HTTPS), senza password. Con
    /// wg-quick servono due richieste della password: lo fa il supervisore <paramref name="auto"/> al suo prossimo giro,
    /// dentro il suo pacchetto (avvisa lui se non basta); senza supervisore si avvisa soltanto. Spento resta spento (il
    /// profilo nuovo vale dalla prossima accensione). Restituisce una riga di stato ("" = niente da dire).
    /// </summary>
    public static async Task<string> ApplyReconfirmAsync(VpnReconfirmResult result, LinuxWireGuard tunnel, CancellationToken ct = default,
        LinuxVpnAutoConnector? auto = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(tunnel);
        if (!result.TunnelChanged || result.Profile is not { } profile)
            return "";
        try
        {
            if (!await tunnel.IsConnectedAsync(ct))
                return "";
            if (await tunnel.GetBackendAsync(ct) != LinuxVpnBackend.NetworkManager)
            {
                if (auto is null)
                    return LinuxVpnAutoConnector.ReapplyNotice(result.PcAddress);
                auto.RequestReapply(result.PcAddress);
                return "";
            }
            var again = await tunnel.ReapplyAsync(profile.ToConfig(), ct);
            if (again.Success)
                return "VPN aggiornata: il server ha dato a questo PC l'indirizzo " + result.PcAddress + ".";
            AppLog.Default?.Info("VPN: il nuovo indirizzo di questo PC non è stato applicato al tunnel: " + again.Message);
            return "";
        }
        catch (OperationCanceledException)
        {
            return "";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException or IOException
                                       or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            AppLog.Default?.Info("VPN: il nuovo indirizzo di questo PC non è stato applicato al tunnel: " + ex.Message);
            return "";
        }
    }

    /// <summary>
    /// Il server può traslocare su un'altra macchina della sua rete: con l'elenco dei PC pubblica l'indirizzo che ha adesso
    /// (<see cref="VpnServerLan"/>, letto a ogni sincronizzazione). Se è diverso da quello del profilo lo si salva e, con la
    /// VPN accesa, ci si ricollega (con NetworkManager non chiede la password; con wg-quick vale dalla prossima accensione e
    /// lo si dice). Col collegamento via HTTPS in uso non si tocca niente: il ponte non usa l'indirizzo LAN, e ricollegarsi
    /// rimetterebbe l'UDP che la rete blocca. Il supervisore rilegge il profilo, quindi l'indirizzo nuovo vale quando il
    /// tunnel torna in UDP. Restituisce una riga di stato ("" = niente da dire).
    /// </summary>
    public static Task<string> FollowServerLanAsync(SyncService sync, LinuxWireGuard tunnel, string? profilePath = null, CancellationToken ct = default)
        => FollowServerLanAsync(sync.VpnServerLanEndpoint, tunnel, profilePath, ct);

    /// <summary>Come sopra, con l'indirizzo pubblicato dal server già letto (prove).</summary>
    internal static async Task<string> FollowServerLanAsync(string? published, LinuxWireGuard tunnel, string? profilePath, CancellationToken ct = default)
    {
        try
        {
            if (VpnServerLan.Follow(published, profilePath) is not { } profile)
                return "";
            AppLog.Default?.Info("VPN: il server ha un nuovo indirizzo nella sua rete (" + profile.LanEndpoint + ")");
            if (tunnel.RelayInUse || !await tunnel.IsConnectedAsync(ct))
                return "";
            if (await tunnel.GetBackendAsync(ct) != LinuxVpnBackend.NetworkManager)
                return "Il server di marshmelloVPN ha un nuovo indirizzo nella sua rete: spegni e riaccendi marshmelloVPN per usarlo.";
            var again = await tunnel.ConnectAsync(profile.ToConfig(), ct);
            return again.Success ? "VPN aggiornata: il server ha un nuovo indirizzo nella sua rete." : "";
        }
        catch (OperationCanceledException)
        {
            return "";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException or IOException
                                       or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            AppLog.Default?.Info("VPN: il nuovo indirizzo del server non è stato applicato: " + ex.Message);
            return "";
        }
    }
}
