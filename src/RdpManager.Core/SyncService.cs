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

    /// <summary>Il server ha chiesto di cambiare la password (provvisoria) all'ultimo accesso.</summary>
    public bool MustChangePassword { get; set; }

    /// <summary>
    /// Il server ha risposto <c>password_changed</c>: la password salvata è quella di prima (cambiata da un altro PC o
    /// reimpostata). Niente più accessi automatici finché l'utente non rifà l'accesso (lo azzera <c>SignInAsync</c>).
    /// </summary>
    public bool PasswordChanged { get; set; }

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

public enum SyncStatus { NotSignedIn, UpToDate, Synced, Offline, AuthFailed, Unreadable, Error }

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
public sealed class SyncService : IDisposable
{
    private const int MaxAttempts = 5;

    /// <summary>Testo quando la password salvata è quella di prima (cambiata da un altro PC o reimpostata).</summary>
    internal const string PasswordChangedMessage = "La password dell'account è cambiata: esci e accedi con quella nuova";

    private static SyncServerException PasswordChangedError() =>
        new(HttpStatusCode.Unauthorized, "password_changed", PasswordChangedMessage);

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

    /// <summary>Per le prove: eseguito dopo aver letto il server e prima di scrivere (simula un altro PC che salva nel frattempo).</summary>
    internal Func<Task>? BeforePutForTests { get; set; }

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
    public async Task<VpnGrant> RequestVpnAsync(string pcName, string publicKey, CancellationToken ct = default)
    {
        if (!SignedIn || !PasswordProtector.TryUnprotect(State.ProtectedPassword, out var password) || password is null)
            throw new InvalidOperationException("Per la VPN serve prima l'accesso all'account.");
        if (State.PasswordChanged)
            throw PasswordChangedError(); // il token è revocato e la password salvata non vale più: niente rete
        await EnterAsync(ct);
        try
        {
            var http = Http(State.ServerUrl);
            var token = PasswordProtector.TryUnprotect(State.ProtectedToken, out var saved) && saved is not null
                ? saved
                : await LoginAsync(State.ServerUrl, State.Username, password, ct);
            try
            {
                return await http.RequestVpnDeviceAsync(token, pcName, publicKey, ct);
            }
            catch (SyncServerException ex) when (ex.Code == "unauthorized")
            {
                token = await LoginAsync(State.ServerUrl, State.Username, password, ct);
                return await http.RequestVpnDeviceAsync(token, pcName, publicKey, ct);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Legge i PC della VPN con l'account attuale (rifà il login se il token è scaduto). Senza account lancia
    /// <see cref="InvalidOperationException"/>.</summary>
    public async Task<IReadOnlyList<VpnDashboardDevice>> GetVpnDevicesAsync(CancellationToken ct = default)
    {
        var devices = await WithTokenAsync(async (url, token) =>
        {
            using var client = new VpnDashboardClient(url);
            return await client.GetDevicesAsync(token, ct);
        }, ct);
        LearnVpnDeviceName(devices);
        return devices;
    }

    private string? _vpnDeviceName;

    /// <summary>Indirizzi IPv4 di questo PC (tutte le schede accese, anche quella della VPN): per riconoscersi nell'elenco.</summary>
    internal Func<IReadOnlyCollection<string>> LocalAddresses { get; set; } = VpnThisDevice.LocalAddresses;

    /// <summary>Dall'elenco dei PC: il nome di questo PC nella VPN è quello del PC con uno dei suoi indirizzi.</summary>
    private void LearnVpnDeviceName(IReadOnlyList<VpnDashboardDevice> devices)
    {
        if (VpnThisDevice.Find(devices, LocalAddresses()) is { } name)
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

    /// <summary>Prima di uno scambio di file: se il nome non è ancora noto si legge l'elenco una volta (errori ignorati).</summary>
    private async Task EnsureVpnDeviceNameAsync(CancellationToken ct)
    {
        if (_vpnDeviceName is not null)
            return;
        try
        {
            await GetVpnDevicesAsync(ct);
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

    public Task RejectIncomingFileAsync(IncomingFile file, CancellationToken ct = default) =>
        WithTokenAsync(async (url, token) =>
        {
            using var client = new VpnFileTransferClient(url, VpnDeviceName);
            await client.RejectAsync(token, file, ct);
            return true;
        }, ct, holdGate: false);

    /// <summary>
    /// Esegue una chiamata col token salvato; se è scaduto rifà il login e riprova una volta. Con
    /// <paramref name="holdGate"/> falso il blocco della sincronizzazione si tiene solo per leggere o rinnovare il token:
    /// un file grande non ferma la sincronizzazione del documento. Dopo un <c>password_changed</c> lancia subito
    /// <see cref="SyncServerException"/> (codice <c>password_changed</c>) senza chiamare il server.
    /// </summary>
    private async Task<T> WithTokenAsync<T>(Func<string, string, Task<T>> call, CancellationToken ct, bool holdGate = true)
    {
        if (!SignedIn || !PasswordProtector.TryUnprotect(State.ProtectedPassword, out var password) || password is null)
            throw new InvalidOperationException("Serve prima l'accesso all'account.");
        if (State.PasswordChanged)
            throw PasswordChangedError();

        async Task<(string Url, string Token)> Credentials(bool renew)
        {
            var url = State.ServerUrl;
            var token = !renew && PasswordProtector.TryUnprotect(State.ProtectedToken, out var saved) && saved is not null
                ? saved
                : await LoginAsync(url, State.Username, password, ct);
            return (url, token);
        }

        if (holdGate)
        {
            await EnterAsync(ct);
            try
            {
                var (url, token) = await Credentials(false);
                try
                {
                    return await call(url, token);
                }
                catch (SyncServerException ex) when (ex.Code == "unauthorized")
                {
                    (url, token) = await Credentials(true);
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
        try { (u, t) = await Credentials(false); }
        finally { _gate.Release(); }
        try
        {
            return await call(u, t);
        }
        catch (SyncServerException ex) when (ex.Code == "unauthorized")
        {
            await EnterAsync(ct);
            try { (u, t) = await Credentials(true); }
            finally { _gate.Release(); }
            return await call(u, t);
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
    /// <exception cref="SyncServerException">Credenziali rifiutate o troppi tentativi.</exception>
    /// <exception cref="SyncUnreachableException">Server non raggiungibile.</exception>
    public async Task SignInAsync(string url, string username, string password, CancellationToken ct = default)
    {
        ValidateCredentials(username, password);
        url = SyncHttp.NormalizeUrl(url);
        username = username.Trim();
        var (auth, key) = await Task.Run(() => SyncCrypto.Derive(username, password, _iterations), ct);
        var token = (await Http(url).LoginAsync(username, auth, Device, ct)).Token;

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
            State.ProtectedToken = PasswordProtector.Protect(token);
            State.PasswordChanged = false;
            State.Save(_statePath);
            _auth = auth;
            _key = key;
            _keyFor = SyncCrypto.NormalizeUser(username) + "\0" + password;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static void ValidateCredentials(string username, string password)
    {
        if (string.IsNullOrWhiteSpace(username))
            throw new ArgumentException("Indica il nome utente dell'account.");
        if (string.IsNullOrEmpty(password))
            throw new ArgumentException("Indica la password dell'account.");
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
            if (State.PasswordChanged)
                return new SyncOutcome(SyncStatus.AuthFailed, PasswordChangedMessage);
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
            return new SyncOutcome(SyncStatus.AuthFailed, "Utente o password dell'account non più validi: esci e accedi di nuovo.");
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
    /// Nuovo accesso automatico con la password salvata (token scaduto o revocato). Se il server risponde
    /// <c>password_changed</c> lo ricorda in <see cref="SyncState.PasswordChanged"/> e da lì in poi non riprova più.
    /// La generazione restituita dall'accesso non si salva (vedi <see cref="SignInAsync"/>).
    /// </summary>
    private async Task<string> LoginAsync(string url, string user, string password, CancellationToken ct)
    {
        if (State.PasswordChanged)
            throw PasswordChangedError();
        var (auth, _) = await Task.Run(() => Keys(user, password), ct);
        string token;
        try
        {
            token = (await Http(url).LoginAsync(user, auth, Device, ct)).Token;
        }
        catch (SyncServerException ex) when (ex.Code == "password_changed")
        {
            State.PasswordChanged = true;
            try
            {
                State.Save(_statePath);
            }
            catch (Exception saveEx) when (saveEx is IOException or UnauthorizedAccessException)
            {
                // resta in memoria: fino alla chiusura del programma non si riprova comunque
            }
            throw PasswordChangedError();
        }
        State.ProtectedToken = PasswordProtector.Protect(token);
        State.Save(_statePath);
        return token;
    }

    private async Task<SyncOutcome> RunAsync(ISyncDocumentAccess access, CancellationToken ct)
    {
        var st = State;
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
                        return new SyncOutcome(SyncStatus.Unreadable,
                            "Documento sul server scritto da una versione più recente di RdpManager: aggiorna il programma. Non ho cambiato niente.");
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
        if (_key is not null)
            CryptographicOperations.ZeroMemory(_key);
    }
}
