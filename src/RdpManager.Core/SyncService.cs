using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RdpManager.Core;

/// <summary>
/// Stato della sincronizzazione con l'account su questo PC (sync.json accanto all'elenco delle connessioni).
/// Password dell'account e token sono cifrati con DPAPI come le altre password del programma; la chiave di cifratura
/// del documento non si scrive mai: si ricava dalla password quando serve.
/// </summary>
public sealed class SyncState
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string ServerUrl { get; set; } = "";
    public string Username { get; set; } = "";
    public string? ProtectedPassword { get; set; }
    public string? ProtectedToken { get; set; }

    /// <summary>ETag del documento all'ultima sincronizzazione.</summary>
    public string? Etag { get; set; }

    /// <summary>Chiave (DPAPI) delle impronte; casuale, una per PC.</summary>
    public string? ProtectedHashKey { get; set; }

    /// <summary>Impronte degli elementi all'ultima sincronizzazione (null = mai sincronizzato).</summary>
    public Dictionary<string, string>? Base { get; set; }

    public DateTime? LastSyncUtc { get; set; }

    /// <summary>Generazione dell'account vista dal server all'ultimo accesso/sincronizzazione (null = server o file vecchi).</summary>
    public long? Generation { get; set; }

    /// <summary>Il server ha chiesto di cambiare la password (provvisoria) all'ultimo accesso; lo azzera il cambio password.</summary>
    public bool MustChangePassword { get; set; }

    /// <summary>
    /// Il server ha risposto <c>password_changed</c>: la password salvata è quella di prima (cambiata da un altro PC o
    /// reimpostata). Niente più accessi automatici finché l'utente non rifà l'accesso (lo azzera <c>SignInAsync</c>).
    /// </summary>
    public bool PasswordChanged { get; set; }

    /// <summary>
    /// Il server ha risposto <c>invalid_credentials</c> a un accesso automatico con la password salvata (per esempio cambiata
    /// due volte da un altro PC). Ogni tentativo sbagliato conta nei limiti del server per l'utente: come per
    /// <see cref="PasswordChanged"/>, niente più accessi automatici finché l'utente non rifà l'accesso.
    /// </summary>
    public bool CredentialsRejected { get; set; }

    public bool SignedIn => Username.Length > 0 && !string.IsNullOrEmpty(ProtectedPassword);

    public static string PathFor(ConnectionStore store) => store.FilePath + ".sync";

    public static SyncState Load(string path)
    {
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<SyncState>(File.ReadAllText(path), JsonOptions) is { } s)
                return s;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // file illeggibile: si riparte da "non collegato"
        }
        return new SyncState();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }

    internal byte[] HashKey()
    {
        if (PasswordProtector.TryUnprotect(ProtectedHashKey, out var text) && text is not null)
            return Convert.FromBase64String(text);
        var key = RandomNumberGenerator.GetBytes(32);
        ProtectedHashKey = PasswordProtector.Protect(Convert.ToBase64String(key));
        Base = null; // impronte fatte con un'altra chiave: non valgono più
        return key;
    }
}

/// <summary>Come il servizio legge e modifica l'elenco vivo (dall'interfaccia: sempre sul suo thread).</summary>
public interface ISyncDocumentAccess
{
    /// <summary>Copia del documento (vedi <see cref="SyncMerge.Snapshot"/>).</summary>
    ConnectionsDocument Snapshot();

    /// <summary>Esegue <paramref name="change"/> sul documento vivo; restituisce ciò che essa restituisce (vero = cambiato).</summary>
    bool Apply(Func<ConnectionsDocument, bool> change);
}

/// <summary>Esito dell'accesso.</summary>
/// <param name="MustChangePassword">Il server chiede di scegliere una password nuova (accesso con la provvisoria).</param>
public sealed record SignInResult(bool MustChangePassword);

/// <summary>Esito della sincronizzazione. <see cref="TemporaryPassword"/>: si usa la password provvisoria dell'amministratore e
/// finché non si sceglie la propria non si sincronizza (niente rete, niente scritture).</summary>
public enum SyncStatus { NotSignedIn, UpToDate, Synced, Offline, AuthFailed, Unreadable, Error, TemporaryPassword }

/// <param name="LocalChanged">L'elenco di questo PC è stato modificato dalla sincronizzazione (da salvare e ridisegnare).</param>
/// <param name="Pushed">Le modifiche di questo PC sono state mandate al server.</param>
public sealed record SyncOutcome(SyncStatus Status, string Message, bool LocalChanged = false, bool Pushed = false)
{
    public bool Ok => Status is SyncStatus.UpToDate or SyncStatus.Synced;
}

/// <summary>
/// Sincronizzazione con l'account sul server rdpm-sync (docs/sync-server-api.md): accesso, cifratura del documento sul
/// PC, lettura/scrittura con ETag (se un altro PC ha salvato nel frattempo: si rilegge, si unisce, si rimanda).
/// </summary>
public sealed class SyncService : IDisposable, IVpnFileCaller
{
    private const int MaxAttempts = 5;

    /// <summary>Testo quando la password salvata è quella di prima (cambiata da un altro PC o reimpostata).</summary>
    internal const string PasswordChangedMessage = "La password dell'account è cambiata: esci e accedi con quella nuova";

    /// <summary>Testo quando il server rifiuta la password salvata (né l'attuale né quella di prima).</summary>
    internal const string CredentialsRejectedMessage = "Utente o password dell'account non più validi: esci e accedi di nuovo.";

    internal const string WrongCurrentPasswordMessage = "La password attuale non è giusta";

    /// <summary>Testo finché si usa la password provvisoria dell'amministratore: il documento non si scrive (vedi
    /// <see cref="RunAsync"/>).</summary>
    internal const string TemporaryPasswordMessage = "Scegli la tua password per sincronizzare le connessioni.";

    private static SyncOutcome TemporaryPasswordOutcome => new(SyncStatus.TemporaryPassword, TemporaryPasswordMessage);

    private const string ChangeConflictMessage =
        "Le connessioni cambiano di continuo su un altro PC: riprova tra poco. La password non è cambiata.";

    /// <summary>Nuovi tentativi del cambio password quando un altro PC salva il documento nel frattempo.</summary>
    private const int ChangePasswordRetries = 3;

    private static readonly IReadOnlyDictionary<string, string> NoBase = new Dictionary<string, string>();

    private readonly string _statePath;
    private readonly int _iterations;
    // Il semaforo non si elimina mai: non ha risorse da liberare (non si usa AvailableWaitHandle) e una chiamata ancora in corso
    // alla chiusura, nel suo finally, farebbe Release su un semaforo eliminato («Cannot access a disposed object»).
    // La chiusura si segnala con _lifetime: chi aspetta o arriva dopo riceve OperationCanceledException.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private SyncHttp? _http;
    private string? _httpUrl;
    private byte[]? _key;
    private string? _auth;
    private string? _keyFor; // utente+password per cui _key vale

    public SyncState State { get; private set; }

    /// <summary>Per le prove: eseguito dopo aver letto il server e prima di scrivere, documento o cambio password (simula un altro
    /// PC che salva nel frattempo).</summary>
    internal Func<Task>? BeforePutForTests { get; set; }

    /// <summary>Per le prove: eseguito a cambio password riuscito, ancora dentro il blocco (simula il token che scade subito dopo).</summary>
    internal Action? AfterChangeForTests { get; set; }

    /// <param name="iterations">Costo delle derivazioni (PBKDF2): solo le prove lo abbassano.</param>
    public SyncService(string statePath, int iterations = SyncCrypto.Iterations)
    {
        _statePath = statePath;
        _iterations = iterations;
        State = SyncState.Load(statePath);
    }

    public bool SignedIn => State.SignedIn;

    private SyncHttp Http(string url)
    {
        url = SyncHttp.NormalizeUrl(url);
        if (_http is null || _httpUrl != url)
        {
            _http?.Dispose();
            _http = new SyncHttp(url);
            _httpUrl = url;
        }
        return _http;
    }

    private (string Auth, byte[] Key) Keys(string user, string password)
    {
        var id = SyncCrypto.NormalizeUser(user) + "\0" + password;
        if (_key is null || _auth is null || _keyFor != id)
        {
            (_auth, _key) = SyncCrypto.Derive(user, password, _iterations);
            _keyFor = id;
        }
        return (_auth, _key);
    }

    /// <summary>Registra l'account dall'app (la password non lascia il PC: parte solo il segreto derivato).</summary>
    public async Task RegisterAsync(string url, string username, string password, string? registrationCode, CancellationToken ct = default)
    {
        ValidateCredentials(username, password);
        var (auth, _) = await Task.Run(() => SyncCrypto.Derive(username, password, _iterations), ct);
        await Http(url).RegisterAsync(username.Trim(), auth, string.IsNullOrWhiteSpace(registrationCode) ? null : registrationCode.Trim(), ct);
    }

    /// <summary>Chiede al server la VPN per questo PC con l'account attuale (rifà il login se il token è scaduto).</summary>
    public Task<VpnGrant> RequestVpnAsync(string pcName, string publicKey, CancellationToken ct = default)
        => RequestVpnAsync(pcName, publicKey, null, ct);

    /// <summary>
    /// Come sopra, con l'indirizzo che il PC ha già (riconferma, senza «/32»: <see cref="VpnReconfirm"/>). Con un 401
    /// <c>unauthorized</c> rifà l'accesso e riprova una volta sola.
    /// </summary>
    public Task<VpnGrant> RequestVpnAsync(string pcName, string publicKey, string? address, CancellationToken ct = default)
        => RequestVpnAsync(pcName, publicKey, address, null, ct);

    /// <summary>
    /// Come sopra, mandata a <paramref name="serverUrl"/> invece che all'indirizzo dell'account (null o vuoto = quello
    /// dell'account): un indirizzo pubblico dello stesso server quando quello dell'account passa dalla VPN
    /// (<see cref="VpnReconfirmServer"/>). Il token dell'account vale anche lì; il nuovo accesso dopo un 401 si fa lì.
    /// </summary>
    public async Task<VpnGrant> RequestVpnAsync(string pcName, string publicKey, string? address, string? serverUrl,
        CancellationToken ct = default)
    {
        if (!SignedIn)
            throw new InvalidOperationException("Per la VPN serve prima l'accesso all'account.");
        await EnterAsync(ct);
        try
        {
            // La password si legge dentro il blocco: un cambio password finito mentre si aspettava l'ha già sostituita, e
            // rifare l'accesso con quella vecchia farebbe bloccare il PC («password cambiata»).
            if (!SignedIn || !PasswordProtector.TryUnprotect(State.ProtectedPassword, out var password) || password is null)
                throw new InvalidOperationException("Per la VPN serve prima l'accesso all'account.");
            if (SavedPasswordRefused() is { } refused)
                throw refused; // il token è revocato e la password salvata non vale più: niente rete
            // Un altro indirizzo ha un client suo, chiuso alla fine: quello dell'account resta per il resto.
            var other = string.IsNullOrWhiteSpace(serverUrl) || SyncHttp.NormalizeUrl(serverUrl) == SyncHttp.NormalizeUrl(State.ServerUrl)
                ? null
                : new SyncHttp(serverUrl);
            using var owned = other;
            var http = other ?? Http(State.ServerUrl);
            var token = PasswordProtector.TryUnprotect(State.ProtectedToken, out var saved) && saved is not null
                ? saved
                : await LoginAsync(http, State.Username, password, ct);
            try
            {
                return await http.RequestVpnDeviceAsync(token, pcName, publicKey, address, ct);
            }
            catch (SyncServerException ex) when (ex.Code == "unauthorized")
            {
                token = await LoginAsync(http, State.Username, password, ct);
                return await http.RequestVpnDeviceAsync(token, pcName, publicKey, address, ct);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Legge i PC della VPN con l'account attuale, sempre e solo dall'indirizzo interno del server
    /// (<see cref="VpnInsideUrl"/>, con lo stesso token): rdpm-sync 1.6.0 dà l'elenco solo a chi arriva dalla VPN.
    /// <list type="bullet">
    /// <item>Prima si guarda dal vivo se una scheda di questo PC è nella VPN (<see cref="VpnUp"/>): se no, nessuna richiesta
    /// all'indirizzo interno (fuori dal tunnel il token andrebbe in chiaro a chi risponde) e <see cref="VpnListProblem.NoVpn"/>.</item>
    /// <item>La richiesta parte dall'indirizzo di questo PC nella VPN, senza proxy (<see cref="InsideHandler"/>). Se non risponde
    /// entro <see cref="VpnInsideServer.Timeout"/>: <see cref="VpnListProblem.NoAnswer"/>.</item>
    /// <item>Un 401 o <c>vpnRequired</c> dall'indirizzo interno: <see cref="VpnListProblem.Refused"/>, senza rifare l'accesso
    /// (il token si rinnova solo dalle chiamate all'indirizzo dell'account).</item>
    /// </list>
    /// Mai l'elenco dell'indirizzo pubblico. Con la VPN spenta o muta l'indirizzo del server nella sua rete si legge lo stesso
    /// dall'indirizzo dell'account (vedi <see cref="VpnServerLanEndpoint"/>). Un server di prima, che non dice
    /// <c>vpnRequired</c>, va bene come sempre. Senza account lancia <see cref="InvalidOperationException"/>.
    /// </summary>
    public async Task<IReadOnlyList<VpnDashboardDevice>> GetVpnDevicesAsync(CancellationToken ct = default)
    {
        var inside = VpnInsideUrl;
        if (VpnInsideServer.LocalVpnAddress(VpnAddresses()) is not { } local)
        {
            if (!SignedIn)
                throw new InvalidOperationException("Serve prima l'accesso all'account.");
            await ReadLanEndpointOutsideAsync(inside, ct);
            throw new VpnListNeedsVpnException(VpnListProblem.NoVpn, "nessuna scheda della VPN con un indirizzo 10.66.0.N, nessuna richiesta all'indirizzo interno");
        }
        VpnDashboardOverview overview;
        try
        {
            overview = await WithSavedTokenAsync(async token =>
            {
                using var handler = InsideHandler(local);
                using var client = new VpnDashboardClient(inside, handler, VpnInsideTimeout);
                try
                {
                    return await client.GetOverviewAsync(token, ct);
                }
                catch (SyncServerException ex) when (ex.Status == HttpStatusCode.Unauthorized)
                {
                    throw Refused(inside, "risponde 401 dall'indirizzo interno: non si rifà l'accesso", ex);
                }
            }, ct);
        }
        catch (SyncUnreachableException ex)
        {
            await ReadLanEndpointOutsideAsync(inside, ct);
            throw new VpnListNeedsVpnException(VpnListProblem.NoAnswer, "l'indirizzo interno del server non risponde: " + ex.Message, ex);
        }
        VpnServerLanEndpoint = overview.LanEndpoint;
        if (overview.VpnRequired)
            throw Refused(inside, "risponde dall'indirizzo interno ma non vede arrivare la richiesta dal tunnel");
        _vpnRefusalLogged = false;
        LearnVpnDeviceName(overview.Devices);
        return overview.Devices;
    }

    /// <summary>Il server non riconosce la VPN: una riga nel registro (una volta, fino al prossimo elenco letto bene).</summary>
    private VpnListNeedsVpnException Refused(string inside, string why, Exception? inner = null)
    {
        if (!_vpnRefusalLogged)
            VpnListLog("Elenco dei PC: il server non riconosce la VPN (" + new Uri(inside).Authority + " " + why + ")");
        _vpnRefusalLogged = true;
        return new VpnListNeedsVpnException(VpnListProblem.Refused, "il server non riconosce la VPN: " + why, inner);
    }

    /// <summary>
    /// Una scheda della VPN nostra (<see cref="VpnThisDevice.IsVpnAdapter"/>) ha adesso un indirizzo 10.66.0.N: guardato dal
    /// vivo, non dall'ultimo elenco. Lo stesso indirizzo su un'altra scheda non conta.
    /// </summary>
    public bool VpnUp => VpnInsideServer.LocalVpnAddress(VpnAddresses()) is not null;

    /// <summary>
    /// Il gestore delle richieste all'indirizzo interno, legato all'indirizzo di questo PC nella VPN e senza proxy
    /// (<see cref="VpnInsideServer.CreateHandler"/>). Le prove lo sostituiscono: sul loro PC 10.66.0.N non c'è.
    /// </summary>
    internal Func<IPAddress, HttpMessageHandler> InsideHandler { get; set; } = VpnInsideServer.CreateHandler;

    /// <summary>
    /// Con la VPN spenta: l'indirizzo del server nella sua rete (<c>lanEndpoint</c>) si legge dall'indirizzo dell'account,
    /// che lo dà a tutti, così chi ha il tunnel giù segue lo stesso il server quando cambia macchina. I PC di quella
    /// risposta non si guardano mai. Un errore qui non conta: si riprova alla prossima lettura.
    /// </summary>
    private async Task ReadLanEndpointOutsideAsync(string inside, CancellationToken ct)
    {
        try
        {
            if (SyncHttp.NormalizeUrl(State.ServerUrl) == SyncHttp.NormalizeUrl(inside))
                return; // l'account usa già l'indirizzo interno, e non risponde
            var overview = await WithTokenAsync(async (url, token) =>
            {
                using var client = new VpnDashboardClient(url);
                return await client.GetOverviewAsync(token, ct);
            }, ct, holdGate: false);
            if (overview.LanEndpoint.Length > 0)
                VpnServerLanEndpoint = overview.LanEndpoint;
        }
        catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or InvalidOperationException
                                       or ArgumentException or HttpRequestException)
        {
        }
    }

    private string? _vpnInsideUrl;

    /// <summary>
    /// L'indirizzo del server dentro la VPN, da cui si leggono l'elenco dei PC e si apre la plancia web: quello del file di
    /// configurazione del client (<c>urlInterno</c>), se no quello dell'account se è già interno, se no
    /// <c>http://10.66.0.1:8787</c> (<see cref="VpnInsideServer.Choose"/>). Le prove lo impostano.
    /// </summary>
    public string VpnInsideUrl
    {
        get => _vpnInsideUrl ?? VpnInsideServer.Choose(ConfiguredInsideUrl(), SignedIn ? State.ServerUrl : null);
        internal set => _vpnInsideUrl = value;
    }

    /// <summary>L'indirizzo interno scritto nel file di configurazione del client (<see cref="ClientConfig.InsideUrl"/>), se c'è.</summary>
    internal Func<string?> ConfiguredInsideUrl { get; set; } = () => ClientConfig.FindDefault()?.InsideUrl;

    /// <summary>Quanto si aspetta l'indirizzo interno (<see cref="VpnInsideServer.Timeout"/>; le prove lo accorciano).</summary>
    internal TimeSpan VpnInsideTimeout { get; set; } = VpnInsideServer.Timeout;

    /// <summary>Dove va la riga «il server non riconosce la VPN» (le prove la leggono).</summary>
    internal Action<string> VpnListLog { get; set; } = line => AppLog.Default?.Warning(line);

    /// <summary>La riga «il server non riconosce la VPN» è già nel registro: la si riscrive solo dopo un elenco letto bene.</summary>
    private bool _vpnRefusalLogged;

    /// <summary>
    /// L'indirizzo del server nella sua rete come l'ha pubblicato con l'ultimo elenco dei PC letto (<see cref="VpnServerLan"/>);
    /// vuoto finché l'elenco non si è letto o se il server non lo pubblica. Chi tiene acceso il tunnel lo porta nel profilo
    /// con <see cref="VpnServerLan.Follow"/>.
    /// </summary>
    public string VpnServerLanEndpoint { get; private set; } = "";

    private string? _vpnDeviceName;

    /// <summary>
    /// Gli IPv4 di questo PC sulle schede della VPN nostra (<see cref="VpnThisDevice.VpnAddresses()"/>): dicono se la VPN è
    /// accesa, da dove partono le richieste all'indirizzo interno e chi è questo PC nell'elenco.
    /// </summary>
    internal Func<IReadOnlyCollection<string>> VpnAddresses { get; set; } = VpnThisDevice.VpnAddresses;

    /// <summary>L'indirizzo VPN del profilo di questo PC («10.66.0.N/32»), se c'è: per riconoscersi anche col tunnel giù.</summary>
    internal Func<string?> ProfileVpnAddress { get; set; } = () =>
    {
        try
        {
            return VpnProfile.Load().Address;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or System.Text.Json.JsonException or NotSupportedException or CryptographicException)
        {
            return null;
        }
    };

    /// <summary>Dall'elenco dei PC: il nome di questo PC nella VPN è quello del PC con uno dei suoi indirizzi.</summary>
    private void LearnVpnDeviceName(IReadOnlyList<VpnDashboardDevice> devices)
    {
        if (VpnThisDevice.Find(devices, VpnAddresses()) is { } name)
            _vpnDeviceName = name;
    }

    /// <summary>
    /// Rinomina sul server un PC della VPN del proprio account (rifà il login se il token è scaduto): il nome nuovo lo vedono
    /// tutti i PC dell'account. Errori come <see cref="VpnDashboardClient.RenameDeviceAsync"/>; senza account
    /// <see cref="InvalidOperationException"/>.
    /// </summary>
    public async Task<VpnDeviceRenamed> RenameVpnDeviceAsync(string name, string newName, CancellationToken ct = default)
    {
        return await WithTokenAsync(async (url, token) =>
        {
            using var client = new VpnDashboardClient(url);
            var renamed = await client.RenameDeviceAsync(token, name, newName, ct);
            // se era questo PC, il nome per lo scambio di file si rilegge dall'elenco
            if (string.Equals(_vpnDeviceName, name, StringComparison.OrdinalIgnoreCase))
                _vpnDeviceName = null;
            return renamed;
        }, ct);
    }

    /// <summary>Vero se <paramref name="owner"/> (il proprietario di un PC nella plancia) è l'account con cui si è entrati.</summary>
    public bool IsOwnVpnDevice(string? owner) => VpnDashboardModel.IsOwner(owner, SignedIn ? State.Username : null);

    /// <summary>
    /// «Amministrazione» della Plancia: chiede al server un codice monouso dall'indirizzo dell'account (rifà il login se il
    /// token è scaduto) e apre con <paramref name="opener"/> la plancia web con l'accesso già fatto, sull'indirizzo interno
    /// (<see cref="VpnInsideUrl"/>): dalla 1.6.0 il server la mostra solo a chi arriva dalla VPN. Con un server più vecchio
    /// della 1.5.0 apre la pagina di accesso; con la rete giù o un errore del server non apre niente. Il risultato ha il
    /// messaggio per l'utente.
    /// </summary>
    public Task<VpnWebAdminResult> OpenVpnWebAdminAsync(IUrlOpener opener, CancellationToken ct = default)
    {
        var inside = SignedIn ? VpnInsideUrl : null;
        return VpnWebAdmin.OpenAsync(inside, () => VpnUp, linkCt => WithTokenAsync(async (url, token) =>
        {
            using var client = new VpnDashboardClient(url);
            var link = await client.CreateWebLinkAsync(token, VpnDeviceName, linkCt);
            return VpnWebAdmin.PageUrl(inside!, link.Path);
        }, linkCt), opener, WebAdminLog, ct);
    }

    /// <summary>Dove va la riga del registro di «Amministrazione» (le prove la leggono): mai l'indirizzo con il codice.</summary>
    internal Action<string> WebAdminLog { get; set; } = line => AppLog.Default?.Info(line);

    /// <summary>
    /// Tiene aggiornata la cartella «marshmelloVPN» con i PC della plancia VPN (vedi <see cref="VpnFolder"/>). Senza account,
    /// senza VPN o con il server non raggiungibile non fa niente e non segnala errori. Vero se l'elenco è cambiato
    /// (l'interfaccia lo salva dentro <see cref="ISyncDocumentAccess.Apply"/>).
    /// </summary>
    public async Task<bool> RefreshVpnFolderAsync(ISyncDocumentAccess access, CancellationToken ct = default) =>
        (await TryRefreshVpnFolderAsync(access, ct)).Changed;

    /// <summary>
    /// Come <see cref="RefreshVpnFolderAsync"/> ma dice anche perché non è riuscito (<see cref="VpnFolderRefresh.Failure"/>):
    /// chi chiama lo scrive nel registro e ritenta presto (<see cref="VpnFolderRetry"/>). Una risposta vuota o un errore
    /// non cancellano mai connessioni (<see cref="VpnFolder.Apply"/> con elenco vuoto non fa niente).
    /// </summary>
    public async Task<VpnFolderRefresh> TryRefreshVpnFolderAsync(ISyncDocumentAccess access, CancellationToken ct = default)
    {
        if (!SignedIn)
            return new VpnFolderRefresh(false, null);
        IReadOnlyList<VpnDashboardDevice> devices;
        try
        {
            devices = await GetVpnDevicesAsync(ct);
        }
        catch (VpnListNeedsVpnException ex)
        {
            return new VpnFolderRefresh(false, ex.Problem == VpnListProblem.NoVpn
                ? "VPN spenta, l'elenco dei PC si legge solo con la VPN accesa (" + ex.Detail + ")"
                : ex.Message + " (" + ex.Detail + ")");
        }
        catch (SyncServerException ex)
        {
            return new VpnFolderRefresh(false, $"il server ha risposto {(int)ex.Status} ({ex.Code}): {ex.Message}");
        }
        catch (SyncUnreachableException ex)
        {
            return new VpnFolderRefresh(false, "server non raggiungibile: " + ex.Message);
        }
        catch (Exception ex) when (ex is InvalidOperationException
            or ObjectDisposedException or OperationCanceledException or IOException or HttpRequestException
            or ArgumentException or CryptographicException)
        {
            return new VpnFolderRefresh(false, ex.Message);
        }
        try
        {
            return new VpnFolderRefresh(access.Apply(doc => VpnFolder.Apply(doc, devices)), null);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // Finestra in chiusura o salvataggio non riuscito: la cartella è un di più, ci si riprova al giro dopo.
            return new VpnFolderRefresh(false, "elenco non aggiornato: " + ex.Message);
        }
    }

    /// <summary>
    /// Nome di questo PC nella VPN, con cui ci si presenta al server per i file: quello del PC dell'elenco che ha un indirizzo
    /// di questo PC (può essere diverso dal nome di Windows: registrato con un altro nome, o rinominato dalla plancia); finché
    /// l'elenco non si è letto, il nome di Windows come lo registra la VPN (<see cref="VpnProvisioning.SafeName"/>).
    /// </summary>
    public string VpnDeviceName => _vpnDeviceName ?? VpnProvisioning.SafeName(Environment.MachineName);

    /// <summary>
    /// Prima di uno scambio di file: se il nome non è ancora noto lo si cerca fra i PC dell'account (<c>GET v1/vpn/devices</c>,
    /// dall'indirizzo dell'account, anche col tunnel giù), riconoscendo questo PC dall'indirizzo del profilo o da quelli
    /// delle schede. Non dipende dall'elenco di tutti i PC, che si legge solo con la VPN accesa. Errori ignorati.
    /// </summary>
    private async Task EnsureVpnDeviceNameAsync(CancellationToken ct)
    {
        if (_vpnDeviceName is not null)
            return;
        try
        {
            var mine = await WithTokenAsync(async (url, token) =>
            {
                using var client = new VpnDashboardClient(url);
                return await client.GetAccountDevicesAsync(token, ct);
            }, ct, holdGate: false);
            var addresses = new List<string>(VpnAddresses());
            if (ProfileVpnAddress() is { Length: > 0 } profile)
                addresses.Add(VpnDashboardModel.StripMask(profile));
            if (VpnThisDevice.Find(mine, addresses) is { } name)
                _vpnDeviceName = name;
        }
        catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or InvalidOperationException or HttpRequestException)
        {
            // si prova col nome di Windows: il server dirà se non lo conosce
        }
    }

    /// <summary>Invia un file a un altro PC dell'account (che dovrà accettarlo).</summary>
    public async Task SendVpnFileAsync(string to, string path, CancellationToken ct = default)
    {
        await EnsureVpnDeviceNameAsync(ct);
        await WithTokenAsync(async (url, token) =>
        {
            using var client = new VpnFileTransferClient(url, VpnDeviceName);
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            await client.SendAsync(token, to, Path.GetFileName(path), file, ct);
            return true;
        }, ct, holdGate: false);
    }

    public async Task<IReadOnlyList<IncomingFile>> GetIncomingFilesAsync(CancellationToken ct = default)
    {
        await EnsureVpnDeviceNameAsync(ct);
        return await WithTokenAsync(async (url, token) =>
        {
            using var client = new VpnFileTransferClient(url, VpnDeviceName);
            return await client.ListIncomingAsync(token, ct);
        }, ct, holdGate: false);
    }

    public Task<string> AcceptIncomingFileAsync(IncomingFile file, string folder, CancellationToken ct = default) =>
        WithTokenAsync(async (url, token) =>
        {
            using var client = new VpnFileTransferClient(url, VpnDeviceName);
            return await client.AcceptAsync(token, file, folder, ct);
        }, ct, holdGate: false);

    private VpnFileTransferClient? _filesClient;
    private string? _filesKey;
    private readonly List<VpnFileTransferClient> _oldFilesClients = [];

    /// <summary>
    /// Le chiamate dei trasferimenti a pezzi (<see cref="VpnFileServer"/>), col token dell'account (nuovo accesso dopo un 401,
    /// senza fermare la sincronizzazione) e un client solo per indirizzo e nome del PC: i pezzi in parallelo riusano le
    /// stesse connessioni.
    /// </summary>
    public async Task<T> CallVpnFilesAsync<T>(Func<VpnFileTransferClient, string, Task<T>> call, CancellationToken ct = default)
    {
        await EnsureVpnDeviceNameAsync(ct);
        return await WithTokenAsync((url, token) => call(FilesClient(url), token), ct, holdGate: false);
    }

    private VpnFileTransferClient FilesClient(string url)
    {
        var device = VpnDeviceName;
        var key = SyncHttp.NormalizeUrl(url) + "|" + device;
        lock (_oldFilesClients)
        {
            if (_filesClient is null || _filesKey != key)
            {
                if (_filesClient is not null)
                    _oldFilesClients.Add(_filesClient); // forse ancora in uso da un pezzo in viaggio: si chiude con il servizio
                _filesClient = new VpnFileTransferClient(url, device);
                _filesKey = key;
            }
            return _filesClient;
        }
    }

    public Task RejectIncomingFileAsync(IncomingFile file, CancellationToken ct = default) =>
        WithTokenAsync(async (url, token) =>
        {
            using var client = new VpnFileTransferClient(url, VpnDeviceName);
            await client.RejectAsync(token, file, ct);
            return true;
        }, ct, holdGate: false);

    /// <summary>
    /// Per l'indirizzo interno: il token salvato (o un accesso nuovo all'indirizzo dell'account, se non ce n'è uno) e una
    /// chiamata sola. Mai un accesso nuovo su 401: chi risponde su 10.66.0.1 non deve poter chiedere un token appena fatto.
    /// </summary>
    private async Task<T> WithSavedTokenAsync<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        if (!SignedIn)
            throw new InvalidOperationException("Serve prima l'accesso all'account.");
        await EnterAsync(ct);
        string token;
        try { (_, token) = await CredentialsAsync(false, ct); }
        finally { _gate.Release(); }
        return await call(token);
    }

    /// <summary>
    /// Esegue una chiamata col token salvato; se è scaduto rifà il login e riprova una volta. Con
    /// <paramref name="holdGate"/> falso il blocco della sincronizzazione si tiene solo per leggere o rinnovare il token:
    /// un file grande non ferma la sincronizzazione del documento. Se la password salvata non vale più (<c>password_changed</c>
    /// o <c>invalid_credentials</c> a un accesso automatico) lancia subito <see cref="SyncServerException"/> con quel codice
    /// senza chiamare il server. Senza il blocco, le chiamate in parallelo che ricevono 401 con lo stesso token (i pezzi di un
    /// file) aspettano un solo nuovo accesso (<see cref="RenewedAsync"/>) e poi riprovano tutte col token nuovo.
    /// </summary>
    private async Task<T> WithTokenAsync<T>(Func<string, string, Task<T>> call, CancellationToken ct, bool holdGate = true)
    {
        if (!SignedIn)
            throw new InvalidOperationException("Serve prima l'accesso all'account.");

        if (holdGate)
        {
            await EnterAsync(ct);
            try
            {
                var (url, token) = await CredentialsAsync(false, ct);
                try
                {
                    return await call(url, token);
                }
                catch (SyncServerException ex) when (ex.Code == "unauthorized")
                {
                    (url, token) = await CredentialsAsync(true, ct);
                    return await call(url, token);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        await EnterAsync(ct);
        string u, t;
        try { (u, t) = await CredentialsAsync(false, ct); }
        finally { _gate.Release(); }
        try
        {
            return await call(u, t);
        }
        catch (SyncServerException ex) when (ex.Code == "unauthorized")
        {
            (u, t) = await RenewedAsync(t).WaitAsync(ct);
            return await call(u, t);
        }
    }

    /// <summary>
    /// Indirizzo e token dell'account; con <paramref name="renew"/> rifà l'accesso. Da chiamare solo dentro il blocco: la
    /// password si rilegge ogni volta, perché un cambio password finito mentre si aspettava l'ha già sostituita (con quella
    /// vecchia il server direbbe «cambiata» e il PC resterebbe bloccato).
    /// </summary>
    private async Task<(string Url, string Token)> CredentialsAsync(bool renew, CancellationToken ct)
    {
        if (!SignedIn || !PasswordProtector.TryUnprotect(State.ProtectedPassword, out var password) || password is null)
            throw new InvalidOperationException("Serve prima l'accesso all'account.");
        if (SavedPasswordRefused() is { } refused)
            throw refused;
        var url = State.ServerUrl;
        var token = !renew && PasswordProtector.TryUnprotect(State.ProtectedToken, out var saved) && saved is not null
            ? saved
            : await LoginAsync(url, State.Username, password, ct);
        return (url, token);
    }

    private readonly object _renewalLock = new();
    private Task<(string Url, string Token)>? _renewal;
    private string? _renewalFor;

    /// <summary>
    /// Il nuovo accesso dopo un 401 col token <paramref name="refused"/>, uno solo per tutte le chiamate che l'hanno
    /// ricevuto: chi arriva mentre è in corso, o dopo che è riuscito, aspetta quello invece di farne un altro. Un accesso
    /// fallito non si riusa: la chiamata dopo ne prova uno nuovo. Chi smette di aspettare non lo ferma (lo aspettano anche
    /// gli altri): si ferma solo con la chiusura del servizio.
    /// </summary>
    private Task<(string Url, string Token)> RenewedAsync(string refused)
    {
        lock (_renewalLock)
        {
            if (_renewal is { } shared && _renewalFor == refused && (!shared.IsCompleted || shared.IsCompletedSuccessfully))
                return shared;
            _renewalFor = refused;
            return _renewal = Task.Run(async () =>
            {
                await EnterAsync(CancellationToken.None);
                try
                {
                    // Se il token salvato è già un altro, l'ha rinnovato intanto la sincronizzazione: basta quello.
                    if (PasswordProtector.TryUnprotect(State.ProtectedToken, out var saved) && saved is not null && saved != refused)
                        return (State.ServerUrl, saved);
                    return await CredentialsAsync(true, _lifetime.Token);
                }
                finally
                {
                    _gate.Release();
                }
            });
        }
    }

    private static string Device => Environment.MachineName;

    /// <summary>Crea l'account sul server con la chiave di amministrazione (la password non lascia il PC).</summary>
    public async Task CreateAccountAsync(string url, string adminKey, string username, string password, CancellationToken ct = default)
    {
        ValidateCredentials(username, password);
        var (auth, _) = await Task.Run(() => SyncCrypto.Derive(username, password, _iterations), ct);
        await Http(url).CreateAccountAsync(adminKey, username.Trim(), auth, ct);
    }

    /// <summary>Accesso: verifica utente e password sul server e ricorda il collegamento (password e token con DPAPI).</summary>
    /// <returns>Se il server chiede di scegliere una password nuova (accesso con la provvisoria): anche in
    /// <see cref="SyncState.MustChangePassword"/>.</returns>
    /// <exception cref="SyncServerException">Credenziali rifiutate o troppi tentativi.</exception>
    /// <exception cref="SyncUnreachableException">Server non raggiungibile.</exception>
    public async Task<SignInResult> SignInAsync(string url, string username, string password, CancellationToken ct = default)
    {
        ValidateCredentials(username, password);
        url = SyncHttp.NormalizeUrl(url);
        username = username.Trim();
        var (auth, key) = await Task.Run(() => SyncCrypto.Derive(username, password, _iterations), ct);
        var login = await Http(url).LoginAsync(username, auth, Device, ct);

        await EnterAsync(ct);
        try
        {
            bool sameAccount = State.ServerUrl == url && SyncCrypto.NormalizeUser(State.Username) == SyncCrypto.NormalizeUser(username);
            if (!sameAccount)
            {
                State.Etag = null;
                State.Base = null;
                State.LastSyncUtc = null;
                State.Generation = null; // la generazione è dell'account di prima
            }
            // La generazione NON si prende dall'accesso: con lo stesso account, dopo un cambio o una reimpostazione della
            // password, deve restare quella dell'ultima sincronizzazione, così RunAsync vede che è cambiata e unisce senza base.
            State.ServerUrl = url;
            State.Username = username;
            State.ProtectedPassword = PasswordProtector.Protect(password);
            State.ProtectedToken = PasswordProtector.Protect(login.Token);
            State.PasswordChanged = false;
            State.CredentialsRejected = false;
            State.MustChangePassword = login.MustChangePassword;
            State.Save(_statePath);
            _auth = auth;
            _key = key;
            _keyFor = SyncCrypto.NormalizeUser(username) + "\0" + password;
        }
        finally
        {
            _gate.Release();
        }
        return new SignInResult(login.MustChangePassword);
    }

    /// <summary>
    /// Cambia la password dell'account (chi la ricorda, o al primo accesso con la provvisoria). Sincronizza, poi manda al
    /// server in un'unica richiesta la password nuova e l'elenco unito già cifrato con lei (chiave del documento e password
    /// delle connessioni), con l'ETag appena letto: se nel frattempo un altro PC ha salvato (<c>conflict</c>, sul server non è
    /// cambiato niente) si risincronizza e si riprova, al massimo <see cref="ChangePasswordRetries"/> volte. Il token di questo
    /// PC resta valido; gli altri PC dovranno rifare l'accesso con la password nuova. Dalla provvisoria non si sincronizza prima
    /// (scriverebbe il documento cifrato con lei): si legge soltanto (<see cref="ReadBeforeTemporaryChangeAsync"/>).
    /// </summary>
    /// <exception cref="ArgumentException">Password attuale diversa da quella salvata (<see cref="WrongCurrentPasswordMessage"/>)
    /// o password nuova vuota: nessuna chiamata al server.</exception>
    /// <exception cref="InvalidOperationException">Senza account, o sincronizzazione non riuscita (per esempio documento del
    /// server illeggibile): la password non è cambiata.</exception>
    /// <exception cref="SyncServerException">Dal server: <c>same_password</c>, <c>conflict</c> (dopo tutti i tentativi),
    /// <c>password_changed</c> o <c>invalid_credentials</c> (password salvata non più valida), troppi tentativi...</exception>
    /// <exception cref="SyncUnreachableException">Server non raggiungibile.</exception>
    public async Task ChangePasswordAsync(ISyncDocumentAccess access, string currentPassword, string newPassword,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(currentPassword);
        if (string.IsNullOrEmpty(newPassword))
            throw new ArgumentException("Indica la password nuova.");
        await EnterAsync(ct);
        try
        {
            var st = State;
            if (!st.SignedIn)
                throw new InvalidOperationException("Serve prima l'accesso all'account.");
            if (SavedPasswordRefused() is { } refused)
                throw refused; // la password salvata non vale più: prima si rifà l'accesso
            if (!PasswordProtector.TryUnprotect(st.ProtectedPassword, out var saved) || saved is null)
                throw new InvalidOperationException("La password dell'account non è più leggibile su questo PC: esci e accedi di nuovo.");
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(currentPassword), Encoding.UTF8.GetBytes(saved)))
                throw new ArgumentException(WrongCurrentPasswordMessage);

            var user = st.Username;
            var http = Http(st.ServerUrl);
            var (currentAuth, _) = await Task.Run(() => Keys(user, saved), ct);
            var (newAuth, newKey) = await Task.Run(() => SyncCrypto.Derive(user, newPassword, _iterations), ct);
            bool adopted = false;
            try
            {
                // Prima della richiesta: dopo il sì del server non deve poter fallire niente prima di ricordare la password.
                var protectedNew = PasswordProtector.Protect(newPassword);
                PasswordChanged changed;
                Dictionary<string, string> uploaded;
                for (int attempt = 0; ; attempt++)
                {
                    string? etag;
                    if (st.MustChangePassword)
                    {
                        // Dalla password provvisoria: niente RunAsync, che scriverebbe il documento cifrato con lei (la conosce chi
                        // l'ha reimpostata). Si legge soltanto e, se serve, si unisce; l'elenco parte solo dentro la richiesta di
                        // cambio, già cifrato con la password nuova.
                        etag = await ReadBeforeTemporaryChangeAsync(access, saved, ct);
                    }
                    else
                    {
                        // Prima si unisce col server (niente cancellazioni, regole di RunAsync). Un documento illeggibile o di una
                        // versione più recente ferma tutto: rifarlo con l'elenco di qui perderebbe ciò che c'è dentro.
                        var outcome = await RunAsync(access, ct);
                        if (outcome.Status == SyncStatus.TemporaryPassword)
                            continue; // l'accesso appena rifatto dice che la password salvata è una provvisoria: strada di sopra
                        if (!outcome.Ok)
                            throw new InvalidOperationException(outcome.Message);
                        etag = st.Etag;
                    }
                    // L'elenco vivo: quello unito più ciò che l'utente ha cambiato nel frattempo (andrebbe comunque al server).
                    var list = access.Snapshot();
                    uploaded = new SyncFingerprints(st.HashKey()).Of(list);
                    var blob = await Task.Run(() =>
                        SyncCrypto.Seal(newKey, user, Encoding.UTF8.GetBytes(RdpmFile.Export(list, newPassword, _iterations))), ct);
                    if (BeforePutForTests is { } hook)
                    {
                        BeforePutForTests = null;
                        await hook();
                    }
                    try
                    {
                        changed = await ChangeOnServerAsync(http, saved, currentAuth, newAuth, blob, etag, ct);
                        break;
                    }
                    catch (SyncServerException ex) when (ex.Code == "conflict")
                    {
                        // Un altro PC ha salvato dopo la sincronizzazione: sul server non è cambiato niente. Si rilegge,
                        // si unisce e si riprova.
                        if (attempt >= ChangePasswordRetries)
                            throw new SyncServerException(ex.Status, "conflict", ChangeConflictMessage);
                    }
                }

                // Il server ha la password nuova e il documento appena mandato. Tutto in un colpo: password, ETag, base
                // (l'elenco mandato), generazione. Se il programma si chiudesse prima del salvataggio, al riavvio ci sarebbe la
                // password di prima: il documento (generazione attuale, password nuova) non si legge e non si tocca
                // («non leggibile»), oppure l'accesso dice «cambiata». Niente si perde; si rifà l'accesso con la nuova.
                st.ProtectedPassword = protectedNew;
                st.Etag = changed.Etag;
                st.Base = uploaded;
                st.Generation = changed.Generation;
                st.MustChangePassword = false;
                st.PasswordChanged = false;
                st.CredentialsRejected = false;
                st.LastSyncUtc = DateTime.UtcNow;
                _auth = newAuth;
                _key = newKey;
                _keyFor = SyncCrypto.NormalizeUser(user) + "\0" + newPassword;
                adopted = true;
                try
                {
                    st.Save(_statePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // In memoria è giusto e la prossima sincronizzazione risalva (o dice che non riesce a scrivere). Dire
                    // «cambio non riuscito» farebbe credere che la password sia ancora quella di prima.
                    AppLog.Default?.Warning("Password cambiata sul server, ma non riesco a salvare lo stato della sincronizzazione su questo PC: "
                        + ex.Message);
                }
                AfterChangeForTests?.Invoke();
            }
            finally
            {
                if (!adopted)
                    CryptographicOperations.ZeroMemory(newKey);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// La richiesta di cambio password col token salvato; se è scaduto rifà l'accesso con la password salvata e riprova una
    /// volta. Se il server dice che la password salvata non vale più lo ricorda (niente accessi automatici).
    /// </summary>
    private async Task<PasswordChanged> ChangeOnServerAsync(SyncHttp http, string password, string currentAuth, string newAuth,
        byte[] blob, string? etag, CancellationToken ct)
    {
        async Task<PasswordChanged> Send(string token)
        {
            try
            {
                return await http.ChangePasswordAsync(token, currentAuth, newAuth, blob, etag, ct);
            }
            catch (SyncServerException ex) when (ex.Code is "password_changed" or "invalid_credentials")
            {
                throw RememberRefused(ex.Code);
            }
        }

        var token = PasswordProtector.TryUnprotect(State.ProtectedToken, out var saved) && saved is not null
            ? saved
            : await LoginAsync(State.ServerUrl, State.Username, password, ct);
        try
        {
            return await Send(token);
        }
        catch (SyncServerException ex) when (ex.Code == "unauthorized")
        {
            return await Send(await LoginAsync(State.ServerUrl, State.Username, password, ct));
        }
    }

    /// <summary>
    /// Prima del cambio dalla password provvisoria. Non si scrive niente: si legge il documento del server.
    /// <list type="bullet">
    /// <item>Mancante, o di una generazione precedente (cifrato con la password di prima della reimpostazione, che con la
    /// provvisoria non si legge): parte l'elenco di questo PC; gli altri PC, entrando con la password nuova, vedono la
    /// generazione nuova e uniscono il loro senza base (niente cancellazioni).</item>
    /// <item>Della generazione attuale e leggibile (scritto con la provvisoria): si unisce nell'elenco vivo senza base.</item>
    /// <item>Altrimenti (danneggiato, formato più recente): non si cambia niente.</item>
    /// </list>
    /// Restituisce l'ETag con cui mandare il documento nuovo (null se non c'è).
    /// </summary>
    /// <exception cref="InvalidOperationException">Documento del server che non si può né leggere né sostituire.</exception>
    private async Task<string?> ReadBeforeTemporaryChangeAsync(ISyncDocumentAccess access, string password, CancellationToken ct)
    {
        var st = State;
        var user = st.Username;
        var http = Http(st.ServerUrl);
        var (_, key) = await Task.Run(() => Keys(user, password), ct);
        var token = PasswordProtector.TryUnprotect(st.ProtectedToken, out var saved) && saved is not null
            ? saved
            : await LoginAsync(st.ServerUrl, user, password, ct);
        RemoteDocument remote;
        try
        {
            remote = await http.GetDocumentAsync(token, null, ct);
        }
        catch (SyncServerException ex) when (ex.Code == "unauthorized")
        {
            remote = await http.GetDocumentAsync(await LoginAsync(st.ServerUrl, user, password, ct), null, ct);
        }
        if (remote.Kind == RemoteDocumentKind.Missing)
            return null;
        var (result, read) = await Task.Run(() => ReadRemote(key, user, password, remote.Blob!), ct);
        switch (result)
        {
            case RemoteRead.Ok:
                var fp = new SyncFingerprints(st.HashKey());
                access.Apply(live => SyncMerge.MergeInto(live, read!, NoBase, fp));
                return remote.Etag;
            case RemoteRead.NotDecrypted when remote.DocumentGeneration is { } documentGeneration
                                              && remote.Generation is { } accountGeneration && documentGeneration < accountGeneration:
                return remote.Etag;
            case RemoteRead.NewerFormat:
                throw new InvalidOperationException(NewerFormatMessage);
            default:
                throw new InvalidOperationException(UnreadableMessage);
        }
    }

    private static void ValidateCredentials(string username, string password)
    {
        if (string.IsNullOrWhiteSpace(username))
            throw new ArgumentException("Indica il nome utente dell'account.");
        if (string.IsNullOrEmpty(password))
            throw new ArgumentException("Indica la password dell'account.");
    }

    /// <summary>
    /// Controllo della password nuova prima di cambiarla (le regole minime sono quelle della registrazione: non vuota; in più
    /// va scritta due volte uguale). Restituisce il motivo in italiano, o <c>null</c> se va bene.
    /// </summary>
    public static string? NewPasswordProblem(string? newPassword, string? repeat)
    {
        if (string.IsNullOrEmpty(newPassword))
            return "Indica la password nuova.";
        if (!string.Equals(newPassword, repeat, StringComparison.Ordinal))
            return "Le due password nuove non sono uguali: riscrivile.";
        return null;
    }

    /// <summary>Esce dall'account: revoca il token (se il server risponde) e dimentica password, token e stato.</summary>
    public async Task SignOutAsync()
    {
        string? token = null;
        if (PasswordProtector.TryUnprotect(State.ProtectedToken, out var t))
            token = t;
        var url = State.ServerUrl;
        await EnterAsync(CancellationToken.None);
        try
        {
            State.ProtectedPassword = null;
            State.ProtectedToken = null;
            State.Etag = null;
            State.Base = null;
            State.LastSyncUtc = null;
            State.PasswordChanged = false;
            State.CredentialsRejected = false;
            State.MustChangePassword = false;
            State.Save(_statePath);
            if (_key is not null)
                CryptographicOperations.ZeroMemory(_key);
            _key = null;
            _auth = null;
            _keyFor = null;
        }
        finally
        {
            _gate.Release();
        }
        if (token is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await Http(url).LogoutAsync(token, cts.Token);
            }
            catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or ArgumentException or OperationCanceledException)
            {
                // il token scadrà da solo
            }
        }
    }

    /// <summary>Vero se l'elenco di questo PC è diverso da quello dell'ultima sincronizzazione (o non è mai stato sincronizzato).</summary>
    public bool HasLocalChanges(ConnectionsDocument snapshot)
    {
        if (!SignedIn)
            return false;
        if (State.Base is null)
            return true;
        var fp = new SyncFingerprints(State.HashKey());
        if (State.Base is null)
            return true;
        var now = fp.Of(snapshot);
        return now.Count != State.Base.Count || now.Any(kv => !State.Base.TryGetValue(kv.Key, out var b) || b != kv.Value);
    }

    // ---------- sincronizzazione ----------

    public async Task<SyncOutcome> SyncAsync(ISyncDocumentAccess access, CancellationToken ct = default)
    {
        if (!SignedIn)
            return new SyncOutcome(SyncStatus.NotSignedIn, "Nessun account di sincronizzazione.");
        await EnterAsync(ct);
        try
        {
            // Già saputo che la password salvata non vale più: niente rete finché l'utente non rifà l'accesso.
            if (SavedPasswordRefused() is { } refused)
                return new SyncOutcome(SyncStatus.AuthFailed, refused.Message);
            return await RunAsync(access, ct);
        }
        catch (SyncUnreachableException ex)
        {
            return new SyncOutcome(SyncStatus.Offline, ex.Message + " Lavoro in locale e riprovo più tardi.");
        }
        catch (SyncServerException ex) when (ex.Code == "password_changed")
        {
            return new SyncOutcome(SyncStatus.AuthFailed, PasswordChangedMessage);
        }
        catch (SyncServerException ex) when (ex.Code is "invalid_credentials" or "unauthorized")
        {
            return new SyncOutcome(SyncStatus.AuthFailed, CredentialsRejectedMessage);
        }
        catch (SyncServerException ex) when (ex.Status == HttpStatusCode.TooManyRequests)
        {
            return new SyncOutcome(SyncStatus.Error, ex.Message);
        }
        catch (SyncServerException ex)
        {
            return new SyncOutcome(SyncStatus.Error, ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or HttpRequestException or CryptographicException)
        {
            return new SyncOutcome(SyncStatus.Error, ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Nuovo accesso automatico con la password salvata (token scaduto o revocato). Se il server dice che quella password non
    /// vale più (<c>password_changed</c>: è quella di prima; <c>invalid_credentials</c>: per esempio cambiata due volte da un
    /// altro PC) lo ricorda in <see cref="SyncState"/> e da lì in poi non riprova più: ogni tentativo sbagliato conta nei
    /// limiti del server per l'utente, e un PC che riprovasse ogni 5 minuti bloccherebbe l'account a tutti.
    /// La generazione restituita dall'accesso non si salva (vedi <see cref="SignInAsync"/>).
    /// </summary>
    private Task<string> LoginAsync(string url, string user, string password, CancellationToken ct)
        => LoginAsync(Http(url), user, password, ct);

    private async Task<string> LoginAsync(SyncHttp http, string user, string password, CancellationToken ct)
    {
        if (SavedPasswordRefused() is { } refused)
            throw refused;
        var (auth, _) = await Task.Run(() => Keys(user, password), ct);
        LoginResult login;
        try
        {
            login = await http.LoginAsync(user, auth, Device, ct);
        }
        catch (SyncServerException ex) when (ex.Code is "password_changed" or "invalid_credentials")
        {
            throw RememberRefused(ex.Code);
        }
        State.ProtectedToken = PasswordProtector.Protect(login.Token);
        State.MustChangePassword = login.MustChangePassword;
        State.Save(_statePath);
        return login.Token;
    }

    /// <summary>L'errore da dare senza chiamare il server se la password salvata non vale più; null = si può provare.</summary>
    private SyncServerException? SavedPasswordRefused() =>
        State.PasswordChanged ? new(HttpStatusCode.Unauthorized, "password_changed", PasswordChangedMessage)
        : State.CredentialsRejected ? new(HttpStatusCode.Unauthorized, "invalid_credentials", CredentialsRejectedMessage)
        : null;

    /// <summary>Ricorda (anche in sync.json, se si riesce) che il server ha rifiutato la password salvata con
    /// <paramref name="code"/>; restituisce l'errore da dare.</summary>
    private SyncServerException RememberRefused(string code)
    {
        if (code == "password_changed")
            State.PasswordChanged = true;
        else
            State.CredentialsRejected = true;
        try
        {
            State.Save(_statePath);
        }
        catch (Exception saveEx) when (saveEx is IOException or UnauthorizedAccessException)
        {
            // resta in memoria: fino alla chiusura del programma non si riprova comunque
        }
        return SavedPasswordRefused()!;
    }

    private async Task<SyncOutcome> RunAsync(ISyncDocumentAccess access, CancellationToken ct)
    {
        var st = State;
        // Con la password provvisoria il documento non si scrive mai: chi ha reimpostato la password la conosce e, col documento
        // cifrato con lei, leggerebbe le password delle connessioni. Non c'è nemmeno niente da unire: il documento del server è
        // cifrato con la password di prima. Si sincronizza dopo «Scegli la tua password» (ChangePasswordAsync), anche su Linux.
        if (st.MustChangePassword)
            return TemporaryPasswordOutcome;
        if (!PasswordProtector.TryUnprotect(st.ProtectedPassword, out var password) || password is null)
            return new SyncOutcome(SyncStatus.AuthFailed, "La password dell'account non è più leggibile su questo PC: esci e accedi di nuovo.");
        var user = st.Username;
        var http = Http(st.ServerUrl);
        var (_, key) = await Task.Run(() => Keys(user, password), ct);
        var fp = new SyncFingerprints(st.HashKey());

        string? token = PasswordProtector.TryUnprotect(st.ProtectedToken, out var saved) ? saved : null;
        token ??= await LoginAsync(st.ServerUrl, user, password, ct);

        async Task<T> Authed<T>(Func<string, Task<T>> call)
        {
            try
            {
                return await call(token!);
            }
            catch (SyncServerException ex) when (ex.Code == "unauthorized")
            {
                token = await LoginAsync(st.ServerUrl, user, password, ct);
                return await call(token);
            }
        }

        var local0 = access.Snapshot();
        var baseHashes = st.Base ?? new Dictionary<string, string>();
        // Vero = si rilegge il documento intero (senza If-None-Match): modifiche locali, conflitto o generazione nuova.
        bool localChanged = st.Base is null || !SameHashes(fp.Of(local0), baseHashes);
        // Vero = la base non corrisponde più al documento del server per tutto il resto del giro (anche dopo un conflitto):
        // il documento è sparito, o è stato ricreato.
        bool baseGone = false;
        var savedVersion = EtagVersion(st.Etag);

        for (int attempt = 0; attempt < MaxAttempts; attempt++)
        {
            // Senza modifiche locali basta sapere se il server è cambiato (304 = niente da fare).
            var cond = localChanged ? null : st.Etag;
            var remote = await Authed(t => http.GetDocumentAsync(t, cond, ct));

            // Generazione dell'account diversa da quella dell'ultima sincronizzazione: la password è cambiata (da un altro PC
            // o reimpostata) e il documento è stato rifatto, o va rifatto. La base di prima non vale più: confrontarla col
            // documento rifatto farebbe sembrare cancellato tutto ciò che quel PC non aveva. Stato di RdpManager 1.22 o
            // precedente (generazione sconosciuta) = generazione 1. Server vecchio (nessuna generazione) = come prima.
            bool newGeneration = remote.Generation is { } serverGeneration && serverGeneration != (st.Generation ?? 1);

            if (remote.Kind == RemoteDocumentKind.NotModified)
            {
                if (newGeneration)
                {
                    localChanged = true; // stesso documento ma generazione nuova: lo rileggo e lo unisco senza base
                    continue;
                }
                st.Generation = remote.Generation ?? st.Generation;
                st.LastSyncUtc = DateTime.UtcNow;
                st.Save(_statePath);
                return new SyncOutcome(SyncStatus.UpToDate, "Tutto aggiornato.");
            }

            bool missing = remote.Kind == RemoteDocumentKind.Missing;
            // Documento ricreato: ETag con una versione più bassa di quella dell'ultima sincronizzazione (sparito e rifatto da
            // un altro PC, che può non avere tutto ciò che è nella base; o server ripristinato da un backup).
            bool recreated = !missing && savedVersion is { } sv && EtagVersion(remote.Etag) is { } rv && rv < sv;
            baseGone |= missing || recreated;
            bool replaceUnreadable = false;
            ConnectionsDocument remoteDoc;
            if (missing)
                remoteDoc = new ConnectionsDocument();
            else
            {
                var (result, read) = await Task.Run(() => ReadRemote(key, user, password, remote.Blob!), ct);
                switch (result)
                {
                    case RemoteRead.NewerFormat:
                        return new SyncOutcome(SyncStatus.Unreadable, NewerFormatMessage);
                    case RemoteRead.Damaged:
                        return new SyncOutcome(SyncStatus.Unreadable, UnreadableMessage);
                    case RemoteRead.NotDecrypted:
                        // Si sostituisce solo un documento che il server dice scritto con una generazione precedente: cifrato,
                        // per costruzione, con una password di prima (reimpostazione), quindi nessuno lo legge più. Un documento
                        // della generazione attuale che non si decifra è danneggiato: non si tocca (e con un server vecchio,
                        // che non lo dice, mai). Si unisce come mancante, ma si sostituisce con l'ETag appena letto.
                        if (remote.DocumentGeneration is not { } documentGeneration || remote.Generation is not { } accountGeneration
                            || documentGeneration >= accountGeneration)
                            return new SyncOutcome(SyncStatus.Unreadable, UnreadableMessage);
                        replaceUnreadable = true;
                        break;
                }
                remoteDoc = read ?? new ConnectionsDocument();
            }

            // Documento mancante, ricreato o da sostituire, o generazione nuova: si unisce come al primo collegamento
            // (niente cancellazioni). Con un documento vuoto e la base di prima si cancellerebbe tutto.
            var mergeBase = baseGone || newGeneration || replaceUnreadable ? NoBase : baseHashes;
            var merged = SyncMerge.Snapshot(local0);
            SyncMerge.MergeInto(merged, remoteDoc, mergeBase, fp);
            var mergedHashes = fp.Of(merged);

            string? etag = remote.Etag;
            bool pushed = false;
            // Un documento illeggibile si riscrive sempre, anche se l'elenco di qui è vuoto: altrimenti al giro dopo
            // (stessa generazione) resterebbe «non leggibile» per sempre.
            if (replaceUnreadable || !SameHashes(mergedHashes, fp.Of(remoteDoc)))
            {
                // L'accesso rifatto in questo giro può aver appena detto che la password salvata è una provvisoria.
                if (st.MustChangePassword)
                    return TemporaryPasswordOutcome;
                var blob = await Task.Run(() =>
                    SyncCrypto.Seal(key, user, Encoding.UTF8.GetBytes(RdpmFile.Export(merged, password, _iterations))), ct);
                if (BeforePutForTests is { } hook)
                {
                    BeforePutForTests = null;
                    await hook();
                }
                // Mancante: si crea (If-None-Match: *). Letto, anche se illeggibile: si sostituisce quello (If-Match).
                var put = await Authed(t => http.PutDocumentAsync(t, blob, missing ? null : remote.Etag, ct));
                if (put.Conflict)
                {
                    localChanged = true; // rileggo senza condizione, unisco e riprovo
                    continue;
                }
                etag = put.Etag;
                pushed = true;
            }

            // Porto sull'elenco vivo ciò che è arrivato (se nel frattempo l'utente ha modificato qualcosa, vince lui).
            var local0Hashes = fp.Of(local0);
            bool changed = access.Apply(live => SyncMerge.MergeInto(live, merged, local0Hashes, fp));

            st.Etag = etag;
            st.Base = mergedHashes;
            st.Generation = remote.Generation ?? st.Generation; // quella letta col documento appena unito
            st.LastSyncUtc = DateTime.UtcNow;
            st.Save(_statePath);
            return new SyncOutcome(SyncStatus.Synced, Describe(changed, pushed), changed, pushed);
        }
        return new SyncOutcome(SyncStatus.Error, "Il server cambia di continuo: riprovo più tardi.");
    }

    private const string UnreadableMessage =
        "Documento sul server non leggibile: password diversa o dati danneggiati. Non ho cambiato niente.";

    private const string NewerFormatMessage =
        "Documento sul server scritto da una versione più recente di RdpManager: aggiorna il programma. Non ho cambiato niente.";

    /// <summary>Esito della lettura del documento del server.</summary>
    private enum RemoteRead
    {
        Ok,
        /// <summary>Non si decifra con la chiave di questa password.</summary>
        NotDecrypted,
        /// <summary>Si decifra, ma è un .rdpm di una versione più recente.</summary>
        NewerFormat,
        /// <summary>Si decifra, ma non si importa (dati o password delle connessioni danneggiati).</summary>
        Damaged,
    }

    private static (RemoteRead Result, ConnectionsDocument? Doc) ReadRemote(byte[] key, string user, string password, byte[] blob)
    {
        var plain = SyncCrypto.Open(key, user, blob);
        if (plain is null)
            return (RemoteRead.NotDecrypted, null);
        var json = Encoding.UTF8.GetString(plain);
        try
        {
            return (RemoteRead.Ok, RdpmFile.Import(json, password));
        }
        catch (Exception ex) when (ex is InvalidDataException or RdpmPasswordException)
        {
            return (RdpmFile.IsNewerFormat(json) ? RemoteRead.NewerFormat : RemoteRead.Damaged, null);
        }
    }

    /// <summary>Numero di versione di un ETag del server (<c>"v12"</c>); null se il formato è un altro.</summary>
    internal static long? EtagVersion(string? etag)
    {
        var s = etag?.Trim();
        if (s is null)
            return null;
        if (s.StartsWith("W/", StringComparison.Ordinal))
            s = s[2..];
        return s.Length > 3 && s[0] == '"' && s[^1] == '"' && s[1] == 'v'
               && long.TryParse(s[2..^1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var v)
            ? v : null;
    }

    private static bool SameHashes(Dictionary<string, string> a, IReadOnlyDictionary<string, string> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    private static string Describe(bool received, bool sent) =>
        (received, sent) switch
        {
            (true, true) => "Sincronizzato: ricevute e inviate modifiche.",
            (true, false) => "Sincronizzato: ricevute modifiche dagli altri PC.",
            (false, true) => "Sincronizzato: modifiche inviate al server.",
            _ => "Tutto aggiornato.",
        };

    private async Task EnterAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        await _gate.WaitAsync(linked.Token);
    }

    public void Dispose()
    {
        if (_lifetime.IsCancellationRequested)
            return;
        _lifetime.Cancel();
        _http?.Dispose();
        lock (_oldFilesClients)
        {
            _filesClient?.Dispose();
            foreach (var old in _oldFilesClients)
                old.Dispose();
        }
        if (_key is not null)
            CryptographicOperations.ZeroMemory(_key);
    }
}
