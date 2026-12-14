using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace RdpManager.Core;

/// <summary>
/// Chiede di nuovo al server il profilo di questo PC (<c>POST /v1/vpn/devices</c>) con nome, chiave pubblica e indirizzo che
/// ha adesso, senza «/32». Di solito
/// <see cref="SyncService.RequestVpnAsync(string, string, string?, string?, CancellationToken)"/>, che dopo un 401 rifà
/// l'accesso e riprova una volta sola.
/// </summary>
/// <param name="serverUrl">
/// L'indirizzo del server a cui mandarla; null = quello dell'account. È un altro solo quando quello dell'account passa dalla
/// VPN (<see cref="VpnReconfirmServer"/>).
/// </param>
public delegate Task<VpnGrant> VpnReconfirmRequest(string pcName, string publicKey, string address, string? serverUrl, CancellationToken ct);

/// <summary>Che cosa ha cambiato una riconferma nel profilo salvato.</summary>
public enum VpnReconfirmChange
{
    /// <summary>Niente: non era ora, niente account, profilo incompleto, stessi dati, o un errore (si riprova al giro dopo).</summary>
    None,

    /// <summary>Solo il nome del PC (cambiato dalla plancia): salvato, il tunnel resta com'è.</summary>
    Name,

    /// <summary>L'indirizzo del PC nella VPN: è salvato nel profilo e il tunnel acceso va riacceso.</summary>
    Address,
}

/// <param name="Profile">Il profilo salvato dopo il cambio; null se non è cambiato niente.</param>
public sealed record VpnReconfirmResult(VpnReconfirmChange Change, VpnProfile? Profile = null)
{
    public static readonly VpnReconfirmResult Nothing = new(VpnReconfirmChange.None);

    /// <summary>Il tunnel acceso ha ancora l'indirizzo di prima: va riacceso con <see cref="Profile"/>.</summary>
    public bool TunnelChanged => Change == VpnReconfirmChange.Address && Profile is not null;

    /// <summary>L'indirizzo del PC nella VPN dopo la riconferma, senza «/32» (vuoto se non c'è un profilo).</summary>
    public string PcAddress => Profile?.Address.Split('/')[0] ?? "";
}

/// <summary>
/// La riconferma (rdpm-sync 1.4.0, «Regole delle app: la riconferma»): il server toglie i PC che non si vedono da tempo e
/// dalla plancia se ne cambiano indirizzo e nome; il PC lo scopre richiedendo il suo profilo, un minuto dopo l'avvio della
/// VPN (o del programma) e poi ogni 15 minuti, finché è nell'account e il profilo è completo. Così un PC tolto rientra da
/// solo, di solito con lo stesso indirizzo, e un cambio fatto dalla plancia arriva entro 15 minuti. Non dipende dal
/// tunnel: un PC tolto non ha più handshake, e la riconferma è proprio quello che lo fa rientrare.
/// <list type="bullet">
/// <item>Indirizzo diverso: si salvano l'indirizzo e il nome ricevuti e chi chiama riaccende il tunnel
/// (<see cref="VpnReconfirmResult.TunnelChanged"/>). Il resto del profilo (endpoint, reti, DNS, keepalive, collegamento via
/// HTTPS, chiavi) resta com'è: anche quello che l'utente ha cambiato a mano.</item>
/// <item>Solo il nome: si salva e basta. Niente di nuovo: non si fa niente.</item>
/// <item>409, 503, rete giù, risposta non valida: non cambia niente, si riprova al giro dopo; la stessa riga di registro non
/// si ripete a ogni giro. Il 401 lo gestisce la richiesta (nuovo accesso, un solo nuovo tentativo).</item>
/// </list>
/// La richiesta va fuori dal tunnel quando si può (<see cref="VpnReconfirmServer"/>). Un profilo di un altro server (chiave
/// del server diversa da quella dell'account) non si tocca mai.
/// </summary>
public sealed class VpnReconfirm
{
    /// <summary>La prima riconferma: un minuto dopo l'avvio della VPN o del programma.</summary>
    public static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(1);

    /// <summary>Poi una ogni 15 minuti.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    private readonly Func<bool> _active;
    private readonly VpnReconfirmRequest _request;
    private readonly Func<string?> _profilePath;
    private readonly Func<DateTime> _now;
    private readonly Action<string> _log;
    private readonly Func<string?>? _accountUrl;
    private readonly Func<string?> _savedPublicUrl;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>>? _resolve;
    private readonly object _lock = new();
    private DateTime _due;
    private string? _lastFailure;
    private int _running;

    /// <param name="active">
    /// Letto quando è ora: vero se il PC è nell'account (accesso fatto). I profili importati da file senza account non si
    /// riconfermano. Su Windows è falso anche dove la VPN la gestisce marshmelloVPN (la riconferma la fa lui).
    /// </param>
    /// <param name="request">La richiesta al server (<see cref="VpnReconfirmRequest"/>).</param>
    /// <param name="profilePath">Dove sta il profilo, letto al momento (null o valore null = percorso predefinito).</param>
    /// <param name="utcNow">L'orologio (prove: uno finto).</param>
    /// <param name="log">Righe per il registro (predefinito <see cref="AppLog.Default"/>).</param>
    /// <param name="accountUrl">
    /// L'indirizzo del server dell'account, letto al momento. Null = non si controlla dove passa la richiesta (va sempre a
    /// quello dell'account).
    /// </param>
    /// <param name="savedPublicUrl">
    /// L'indirizzo pubblico del server salvato sul PC (il file di configurazione del client), letto al momento; serve solo se
    /// quello dell'account passa dalla VPN.
    /// </param>
    /// <param name="resolve">Risoluzione dei nomi in IPv4 (prove: una finta); predefinita quella del sistema.</param>
    public VpnReconfirm(Func<bool> active, VpnReconfirmRequest request, Func<string?>? profilePath = null,
        Func<DateTime>? utcNow = null, Action<string>? log = null, Func<string?>? accountUrl = null,
        Func<string?>? savedPublicUrl = null, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        _active = active ?? throw new ArgumentNullException(nameof(active));
        _request = request ?? throw new ArgumentNullException(nameof(request));
        _profilePath = profilePath ?? (() => null);
        _now = utcNow ?? (() => DateTime.UtcNow);
        _log = log ?? (line => AppLog.Default?.Info(line));
        _accountUrl = accountUrl;
        _savedPublicUrl = savedPublicUrl ?? (() => null);
        _resolve = resolve;
        _due = _now() + FirstDelay;
    }

    /// <summary>Quando tocca alla prossima riconferma (UTC).</summary>
    public DateTime NextUtc
    {
        get { lock (_lock) return _due; }
    }

    /// <summary>
    /// La VPN si è appena accesa: la riconferma si fa fra <see cref="FirstDelay"/>, se non era già prevista prima. Si può
    /// chiamare da qualunque thread (su Linux arriva dall'evento <c>Started</c> del tunnel).
    /// </summary>
    public void VpnStarted()
    {
        var soon = _now() + FirstDelay;
        lock (_lock)
        {
            if (soon < _due)
                _due = soon;
        }
    }

    /// <summary>
    /// Un giro: se è ora, richiede il profilo e lo confronta con quello salvato. Il giro dopo è fra <see cref="Interval"/>,
    /// qualunque sia l'esito. Un giro alla volta: se uno è ancora in corso, non fa niente.
    /// </summary>
    public async Task<VpnReconfirmResult> TickAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _running, 1) == 1)
            return VpnReconfirmResult.Nothing;
        try
        {
            var now = _now();
            lock (_lock)
            {
                if (now < _due)
                    return VpnReconfirmResult.Nothing;
                _due = now + Interval;
            }
            return await RunAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }

    private async Task<VpnReconfirmResult> RunAsync(CancellationToken ct)
    {
        if (!_active())
            return VpnReconfirmResult.Nothing;
        var path = _profilePath();
        VpnGrant grant;
        string publicKey;
        try
        {
            var profile = VpnProfile.Load(path);
            if (VpnProvisioning.NeedsProvisioning(profile) || profile.PublicKey is not { } key
                || !WireGuardConfig.TryParseCidr(profile.Address, out var address, out _))
                return VpnReconfirmResult.Nothing;
            publicKey = key;
            string? serverUrl = null;
            if (_accountUrl is not null)
            {
                var route = await VpnReconfirmServer.ChooseAsync(_accountUrl(), profile.AllowedIPs, PublicUrls(profile), _resolve, ct)
                    .ConfigureAwait(false);
                if (route.SkipReason is { } skip)
                {
                    Fail(skip);
                    return VpnReconfirmResult.Nothing;
                }
                serverUrl = route.ServerUrl;
            }
            grant = await _request(NameOf(profile), publicKey, address, serverUrl, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or FormatException or JsonException
                                       or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            Fail(Reason(ex));
            return VpnReconfirmResult.Nothing;
        }

        try
        {
            return Save(grant, publicKey, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Fail("profilo non salvato: " + ex.Message);
            return VpnReconfirmResult.Nothing;
        }
    }

    /// <summary>Confronta la risposta col profilo, riletto appena prima di scrivere (nel frattempo può averlo cambiato il pannello).</summary>
    private VpnReconfirmResult Save(VpnGrant grant, string publicKey, string? path)
    {
        var profile = VpnProfile.Load(path);
        if (VpnProvisioning.NeedsProvisioning(profile) || profile.PublicKey != publicKey)
            return VpnReconfirmResult.Nothing; // chiave cambiata nel frattempo: la risposta era per l'altra
        if (grant.ServerPublicKey != profile.ServerPublicKey)
        {
            Fail("il server dell'account ha un'altra chiave WireGuard, quindi il profilo VPN di questo PC è di un altro server: "
                 + "non lo cambio");
            return VpnReconfirmResult.Nothing;
        }
        _lastFailure = null;

        if (!SameAddress(profile.Address, grant.Address))
        {
            // Solo indirizzo e nome: endpoint, reti, DNS e keepalive restano quelli del profilo, anche se cambiati a mano.
            var before = profile.Address.Split('/')[0];
            profile.Address = grant.Address;
            if (grant.Name.Length > 0)
                profile.PcName = grant.Name;
            profile.Save(path);
            _log("VPN: il server ha dato a questo PC un nuovo indirizzo: " + grant.Address.Split('/')[0] + " (prima " + before + ").");
            return new VpnReconfirmResult(VpnReconfirmChange.Address, profile);
        }

        if (grant.Name.Length > 0 && grant.Name != profile.PcName)
        {
            profile.PcName = grant.Name;
            profile.Save(path);
            _log("VPN: il server ha cambiato il nome di questo PC in «" + grant.Name + "».");
            return new VpnReconfirmResult(VpnReconfirmChange.Name, profile);
        }
        return VpnReconfirmResult.Nothing;
    }

    /// <summary>Una riga nel registro, ma non la stessa a ogni giro: solo quando cambia (o dopo un giro andato bene).</summary>
    private void Fail(string reason)
    {
        var line = "VPN: riconferma del profilo non riuscita (" + reason + "): niente di cambiato, riprovo fra 15 minuti.";
        if (line == _lastFailure)
            return;
        _lastFailure = line;
        _log(line);
    }

    private static string Reason(Exception ex) => ex switch
    {
        SyncServerException s => $"{(int)s.Status} {s.Code}: {s.Message.Trim()}",
        _ => ex.Message.Trim(),
    };

    /// <summary>Gli indirizzi pubblici salvati, letti solo se servono (quello dell'account passa dalla VPN).</summary>
    private IEnumerable<string?> PublicUrls(VpnProfile profile)
    {
        yield return _savedPublicUrl();
        yield return VpnReconfirmServer.FromProfile(profile);
    }

    private static string NameOf(VpnProfile p)
        => p.PcName.Length > 0 ? p.PcName : VpnProvisioning.SafeName(Environment.MachineName);

    private static bool SameAddress(string a, string b)
        => WireGuardConfig.TryParseCidr(a, out var ipA, out var prefixA) && WireGuardConfig.TryParseCidr(b, out var ipB, out var prefixB)
           && ipA == ipB && prefixA == prefixB;
}

/// <summary>Dove mandare la riconferma.</summary>
/// <param name="ServerUrl">Un indirizzo pubblico del server al posto di quello dell'account; null = quello dell'account.</param>
/// <param name="SkipReason">Non null: nessun indirizzo fuori dal tunnel, il giro si salta (il motivo va nel registro).</param>
public sealed record VpnReconfirmRoute(string? ServerUrl, string? SkipReason = null)
{
    /// <summary>L'indirizzo dell'account, come per tutto il resto.</summary>
    public static readonly VpnReconfirmRoute Account = new((string?)null);
}

/// <summary>
/// La richiesta della riconferma deve arrivare al server anche quando il tunnel non porta niente: proprio un PC tolto per
/// inattività ha una chiave che il server non conosce più. Va bene l'indirizzo dell'account se il suo host è fuori dalle
/// reti del profilo (AllowedIPs): è il caso normale, un indirizzo pubblico <c>https://</c> e le reti <c>10.66.0.0/24</c>.
/// Se invece ci sta dentro (l'indirizzo interno <c>http://10.66.0.1:8787</c>, su cui l'accesso ripiega quando quello
/// pubblico non risponde, o uno scritto a mano) la richiesta entrerebbe nel tunnel: si usa un indirizzo pubblico salvato,
/// nell'ordine quello del file di configurazione del client e quello del collegamento via HTTPS del profilo (stesso host e
/// porta del server dell'account, regole 1 e 3 di <see cref="VpnRelay.AddressFor"/>). Se non ce n'è uno fuori dalle reti
/// del profilo il giro si salta. Il server è lo stesso rdpm-sync: il token dell'account vale anche lì.
/// <para>
/// Contano solo le reti della VPN, con prefisso da /<see cref="MinVpnPrefix"/> in su. Una rete più larga (0.0.0.0/0, o
/// 0.0.0.0/1 e 128.0.0.0/1) vuol dire «tutto il traffico dalla VPN»: lì nessun indirizzo resta fuori, la richiesta va a
/// quello dell'account come tutto il resto, e con la VPN spenta arriva (rischio scritto nel contratto della VPN via HTTPS).
/// Se contasse, un profilo così non si riconfermerebbe mai, neanche a VPN spenta.
/// </para>
/// </summary>
public static class VpnReconfirmServer
{
    /// <summary>Quanto si aspetta la risoluzione di un nome: oltre, il nome conta come non risolto.</summary>
    public static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Il prefisso più corto di una rete della VPN; le reti più larghe sono «tutto il traffico».</summary>
    public const int MinVpnPrefix = 8;

    /// <summary>
    /// Sceglie l'indirizzo. Un host che non si risolve conta come fuori dalle reti del profilo: non si può dire che passi
    /// dalla VPN, e se il server non risponde la richiesta fallisce come sempre e si riprova al giro dopo.
    /// </summary>
    /// <param name="accountUrl">L'indirizzo del server dell'account.</param>
    /// <param name="allowedIps">Le reti del profilo (CIDR IPv4 separati da virgole).</param>
    /// <param name="publicUrls">Gli indirizzi pubblici salvati, in ordine di preferenza (null o vuoti si saltano).</param>
    /// <param name="resolve">Risoluzione dei nomi in IPv4; predefinita quella del sistema.</param>
    public static async Task<VpnReconfirmRoute> ChooseAsync(string? accountUrl, string? allowedIps, IEnumerable<string?> publicUrls,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(publicUrls);
        resolve ??= (host, c) => Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, c);
        if (Normalize(accountUrl) is not { } account)
            return VpnReconfirmRoute.Account; // senza un indirizzo valido la richiesta fallisce da sé, come sempre
        var networks = VpnNetworks(allowedIps);
        if (networks.Length == 0)
            return VpnReconfirmRoute.Account;
        var accountHost = new Uri(account).Host;
        if (!await InsideAsync(accountHost, networks, resolve, ct).ConfigureAwait(false))
            return VpnReconfirmRoute.Account;
        foreach (var candidate in publicUrls)
        {
            if (Normalize(candidate) is not { } url || url == account)
                continue;
            if (!await InsideAsync(new Uri(url).Host, networks, resolve, ct).ConfigureAwait(false))
                return new VpnReconfirmRoute(url);
        }
        return new VpnReconfirmRoute(null, "l'indirizzo del server dell'account (" + accountHost + ") passa dalla VPN e non c'è "
                                           + "un indirizzo pubblico del server salvato fuori dalla VPN");
    }

    /// <summary>
    /// L'indirizzo pubblico del server ricavato dal profilo, come per il collegamento via HTTPS (la chiave <c>Relay</c>, se no
    /// il nome dell'endpoint pubblico sulla porta 8443): <c>https://host:porta</c>. Null se il profilo non lo dice.
    /// </summary>
    public static string? FromProfile(VpnProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return VpnRelay.AddressFor(new WireGuardConfig { Relay = profile.Relay, Endpoint = profile.Endpoint }) is { } relay
            ? "https://" + relay.Authority
            : null;
    }

    /// <summary>Le reti della VPN fra quelle del profilo: senza quelle più larghe di /<see cref="MinVpnPrefix"/>.</summary>
    private static string VpnNetworks(string? allowedIps)
        => string.Join(",", (allowedIps ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(a => WireGuardConfig.TryParseCidr(a, out _, out var prefix) && prefix >= MinVpnPrefix));

    private static string? Normalize(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;
        try
        {
            return SyncHttp.NormalizeUrl(url);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static async Task<bool> InsideAsync(string host, string networks, Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        CancellationToken ct)
    {
        IPAddress? ip;
        if (IPAddress.TryParse(host, out var literal))
            ip = literal;
        else
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(ResolveTimeout);
            try
            {
                ip = (await resolve(host, limit.Token).ConfigureAwait(false))
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            }
            catch (Exception ex) when (ex is SocketException or ArgumentException
                                           || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                ip = null;
            }
        }
        return ip is not null && VpnRelay.AllowedIpsCover(networks, ip);
    }
}
