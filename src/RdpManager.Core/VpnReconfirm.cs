using System.Text.Json;

namespace RdpManager.Core;

/// <summary>
/// Chiede di nuovo al server il profilo di questo PC (<c>POST /v1/vpn/devices</c>) con nome, chiave pubblica e indirizzo che
/// ha adesso, senza «/32». Di solito <see cref="SyncService.RequestVpnAsync(string, string, string?, CancellationToken)"/>, che
/// dopo un 401 rifà l'accesso e riprova una volta sola.
/// </summary>
public delegate Task<VpnGrant> VpnReconfirmRequest(string pcName, string publicKey, string address, CancellationToken ct);

/// <summary>Che cosa ha cambiato una riconferma nel profilo salvato.</summary>
public enum VpnReconfirmChange
{
    /// <summary>Niente: non era ora, niente account, profilo incompleto, stessi dati, o un errore (si riprova al giro dopo).</summary>
    None,

    /// <summary>Solo il nome del PC (cambiato dalla plancia): salvato, il tunnel resta com'è.</summary>
    Name,

    /// <summary>L'indirizzo del PC nella VPN: il profilo ricevuto è salvato e il tunnel acceso va riacceso.</summary>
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
/// solo, di solito con lo stesso indirizzo, e un cambio fatto dalla plancia arriva entro 15 minuti.
/// <list type="bullet">
/// <item>Indirizzo diverso: si salva il profilo ricevuto e chi chiama riaccende il tunnel (<see cref="VpnReconfirmResult.TunnelChanged"/>).</item>
/// <item>Solo il nome: si salva e basta. Niente di nuovo: non si fa niente.</item>
/// <item>409, 503, rete giù, risposta non valida: non cambia niente, si riprova al giro dopo; la stessa riga di registro non
/// si ripete a ogni giro. Il 401 lo gestisce la richiesta (nuovo accesso, un solo nuovo tentativo).</item>
/// </list>
/// Restano come sono: la chiave privata, il collegamento via HTTPS (<see cref="VpnProfile.Relay"/>) e, se il server non lo
/// manda, l'indirizzo del server nella sua rete (lo segue <see cref="VpnServerLan"/> con l'elenco dei PC). Un profilo di un
/// altro server (chiave del server diversa da quella dell'account) non si tocca mai.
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
    public VpnReconfirm(Func<bool> active, VpnReconfirmRequest request, Func<string?>? profilePath = null,
        Func<DateTime>? utcNow = null, Action<string>? log = null)
    {
        _active = active ?? throw new ArgumentNullException(nameof(active));
        _request = request ?? throw new ArgumentNullException(nameof(request));
        _profilePath = profilePath ?? (() => null);
        _now = utcNow ?? (() => DateTime.UtcNow);
        _log = log ?? (line => AppLog.Default?.Info(line));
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
            grant = await _request(NameOf(profile), publicKey, address, ct).ConfigureAwait(false);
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
            var before = profile.Address.Split('/')[0];
            profile.Address = grant.Address;
            profile.Endpoint = grant.Endpoint;
            if (grant.LanEndpoint.Length > 0)
                profile.LanEndpoint = grant.LanEndpoint;
            profile.Dns = grant.Dns;
            profile.AllowedIPs = grant.AllowedIPs;
            profile.PersistentKeepalive = grant.PersistentKeepalive;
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

    private static string NameOf(VpnProfile p)
        => p.PcName.Length > 0 ? p.PcName : VpnProvisioning.SafeName(Environment.MachineName);

    private static bool SameAddress(string a, string b)
        => WireGuardConfig.TryParseCidr(a, out var ipA, out var prefixA) && WireGuardConfig.TryParseCidr(b, out var ipB, out var prefixB)
           && ipA == ipB && prefixA == prefixB;
}
