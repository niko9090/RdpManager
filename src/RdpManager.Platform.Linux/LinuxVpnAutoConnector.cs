using System.Net;
using RdpManager.Core;

namespace RdpManager.Platform.Linux;

/// <summary>
/// Connessione automatica e supervisione della VPN: chiamata all'avvio e poi dopo <see cref="NextCheck"/>, accende il tunnel
/// se il profilo è completo e l'opzione è attiva, lo riaccende se cade e controlla che risponda
/// (<see cref="LinuxWireGuard.RespondsAsync"/>). Dopo un'accensione, o con un tunnel acceso che non risponde, controlla ogni
/// <see cref="FastCheck"/> finché risponde, poi ogni <see cref="SlowCheck"/>.
/// <para>
/// Se non risponde prova i modi in quest'ordine: l'endpoint scelto oggi in UDP (LAN o pubblico) per 20 s, il collegamento
/// via HTTPS per 30 s, di nuovo dall'inizio; dopo un giro intero a vuoto aspetta <see cref="EmptyCyclePause"/>. Il modo che
/// risponde resta; se è il collegamento via HTTPS senza averlo scelto, dopo <see cref="UdpRetryAfter"/> riprova l'UDP una
/// volta sola. Un cambio di rete stabile fa ripartire dal primo modo (solo NetworkManager). Il tunnel passa via HTTPS solo
/// se il ponte apre il WebSocket (<see cref="LinuxWireGuard.BridgeOpenTimeout"/>); se no il relay conta come provato a
/// vuoto e il tunnel resta com'è. Con wg-quick ogni cambio chiede la password: al massimo due per accensione chiesta, il
/// passaggio via HTTPS e, se il ponte poi non risponde per 30 s, il ritorno all'UDP.
/// </para>
/// <para>
/// Senza rete (nessun gateway IPv4) il tentativo non avanza. Si supervisiona solo un profilo della VPN di RdpManager
/// (indirizzo in <see cref="VpnDefaults.Network"/>, AllowedIPs senza /0): con gli altri, come nella 1.23.0, si riaccende
/// soltanto il tunnel caduto.
/// </para>
/// Non insiste: dopo <see cref="MaxFailures"/> tentativi falliti di fila smette (ogni tentativo con wg-quick chiede la
/// password) finché la VPN non risulta di nuovo accesa o si chiama <see cref="Reset"/>.
/// <para>
/// Una risposta «senza relay» (404, 400, 426) toglie il relay dal giro per <see cref="VpnRelay.MissingRetryAfter"/>: 2
/// minuti, o un'ora con «sempre via HTTPS» e l'UDP che risponde. Passati i 2 minuti, se il tunnel in UDP non risponde, si
/// riprova subito via HTTPS; un tunnel in UDP che risponde non si interrompe.
/// </para>
/// <para>
/// Se l'indirizzo del server non si trova (né dalla rete, né con DNS-over-HTTPS, né salvato:
/// <see cref="LinuxVpnResult.NameUnresolved"/>) il tunnel resta com'è, il tentativo non conta fra quelli falliti e si
/// riprova dopo <see cref="VpnEndpointResolver.RetryDelay"/> e a ogni cambio di rete, anche via HTTPS.
/// </para>
/// </summary>
public sealed class LinuxVpnAutoConnector(LinuxWireGuard vpn, Func<VpnProfile> loadProfile, Func<bool>? toolsPresent = null,
    Func<DateTime>? utcNow = null, Func<LinuxLocalNetwork>? localNetwork = null, Action<string>? log = null)
{
    public const int MaxFailures = 3;

    public static readonly TimeSpan FastCheck = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan SlowCheck = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan EmptyCyclePause = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan UdpRetryAfter = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan NetworkChangeDelay = TimeSpan.FromSeconds(6);
    public static readonly TimeSpan NetworkRestartGap = TimeSpan.FromSeconds(60);

    /// <summary>Fuori da un tentativo basta un handshake più giovane di così (WireGuard lo rinnova ogni 2 minuti).</summary>
    public static readonly TimeSpan FreshHandshake = TimeSpan.FromSeconds(180);

    private readonly Func<bool> _toolsPresent = toolsPresent ?? (() => LinuxWireGuardInstall.ToolsPresent(LinuxTools.Exists));
    private readonly Func<DateTime> _now = utcNow ?? (() => DateTime.UtcNow);
    private readonly Func<LinuxLocalNetwork> _network = localNetwork ?? LinuxLocalNetwork.Current;
    private readonly Action<string> _log = log ?? (line => AppLog.Default?.Info(line));
    private int _failures;
    private bool _wasConnected;
    private bool _warnedMissingTools;

    // L'accensione seguita (dal pannello, da una sessione, dall'importazione o da qui).
    private int _followed = -1;
    private DateTime? _attemptStart;                 // tentativo in corso nel modo attuale; null = il tunnel risponde
    private readonly HashSet<LinuxVpnPath> _tried = []; // modi provati a vuoto in questo giro
    private DateTime? _pauseUntil;
    private DateTime? _relayKnownAt;
    private bool _udpRetryDone, _relayUnusable, _gaveUp, _offline;
    private bool _relaySwitchUsed, _udpRestoreUsed;   // wg-quick: le due richieste della password di un'accensione
    private string? _announced;                       // il modo dell'ultima riga «Tunnel acceso» di questa accensione
    private DateTime? _relayMissingSince;              // l'ultima risposta «senza relay»
    private bool _relayMissingLogged;                 // la riga del registro c'è già (fino al relay che va o al cambio di rete)
    private bool _udpAnswered;                        // il tunnel in UDP di adesso ha risposto (ha avuto un handshake)
    private bool _nameUnresolved;                     // l'ultimo cambio di modo non ha trovato l'indirizzo del server
    private bool _unresolvedTold;                     // l'avviso «non trovo l'indirizzo» c'è già (fino a un tunnel nuovo)
    private LinuxServerLookups? _lookups;             // le ricerche degli indirizzi di questo controllo: insieme, una volta sola
    private LinuxLocalNetwork _startNetwork = LinuxLocalNetwork.None;
    private DateTime? _networkChangedSince;
    private DateTime? _lastNetworkRestart;

    public int Failures => _failures;

    /// <summary>Quando rifare il controllo: <see cref="FastCheck"/> finché il tunnel non risponde, se no <see cref="SlowCheck"/>.</summary>
    public TimeSpan NextCheck { get; private set; } = SlowCheck;

    public void Reset()
    {
        _failures = 0;
        _warnedMissingTools = false;
    }

    /// <summary>Un giro di controllo. Restituisce una riga da mostrare ("" = niente da dire).</summary>
    public async Task<string> TickAsync(CancellationToken ct = default)
    {
        NextCheck = SlowCheck;
        var profile = loadProfile();
        if (!VpnProvisioning.ShouldAutoConnect(profile) || vpn.StoppedByUser || _failures >= MaxFailures)
            return "";

        var nm = await vpn.GetBackendAsync(ct).ConfigureAwait(false) == LinuxVpnBackend.NetworkManager;
        if (!nm && !_toolsPresent())
        {
            if (_warnedMissingTools)
                return "";
            _warnedMissingTools = true;
            return "WireGuard non è installato: apri marshmelloVPN e premi «Installa WireGuard» per collegarti da solo.";
        }
        _warnedMissingTools = false;

        var config = profile.ToConfig();
        var now = _now();
        // Un solo giro di ricerche per controllo: se si provano più modi, l'UDP e il relay cercano i loro indirizzi insieme e
        // tutto il controllo non aspetta il DNS più di LinuxWireGuard.LookupBudget.
        _lookups = vpn.NewLookups(ct);
        if (!await vpn.IsConnectedAsync(ct).ConfigureAwait(false))
        {
            var dropped = _wasConnected;
            _wasConnected = false;
            var result = await vpn.EnsureConnectedAsync(config, ct, _lookups).ConfigureAwait(false);
            if (result.NameUnresolved)
            {
                // Il DNS non risponde: non è un tentativo fallito (non si smette dopo tre), si riprova fra 30 s e quando la
                // rete cambia (l'app richiama subito). L'avviso una volta sola.
                NextCheck = VpnEndpointResolver.RetryDelay;
                if (_unresolvedTold)
                    return "";
                _unresolvedTold = true;
                return "VPN non collegata: " + result.Message + " " + RetryText;
            }
            if (!result.Success)
            {
                _failures++;
                return "VPN non collegata: " + result.Message;
            }
            _failures = 0;
            _unresolvedTold = false;
            _wasConnected = true;
            Follow(now);
            NextCheck = FastCheck;
            return (dropped ? "VPN ricollegata" : "VPN collegata") + (vpn.CurrentPath == LinuxVpnPath.Relay ? " via HTTPS." : ".");
        }

        _failures = 0;
        _wasConnected = true;
        if (!Supervised(config))
            return ""; // un profilo non della VPN di RdpManager: come nella 1.23.0, solo riaccensione se cade
        if (vpn.StartCount != _followed)
            Follow(now); // accesa da altri, o trovata accesa all'avvio (magari sul ponte morto con l'app di prima)
        var notice = await SuperviseAsync(config, nm, now, ct).ConfigureAwait(false);
        if (_networkChangedSince is not null && NextCheck > NetworkChangeDelay)
            NextCheck = NetworkChangeDelay;
        return notice;
    }

    /// <summary>Un'accensione nuova: si ricomincia a seguirla da capo, con controlli ravvicinati finché il tunnel risponde.</summary>
    private void Follow(DateTime now)
    {
        _followed = vpn.StartCount;
        _attemptStart = now;
        _tried.Clear();
        _pauseUntil = null;
        _relayKnownAt = null;
        _udpRetryDone = false;
        _relaySwitchUsed = vpn.CurrentPath == LinuxVpnPath.Relay; // accesa via HTTPS: la password di quel passaggio è già data
        _udpRestoreUsed = false;
        _announced = null;
        _relayUnusable = false;
        _gaveUp = false;
        _offline = false;
        _udpAnswered = false;
        _nameUnresolved = false;
        _unresolvedTold = false;
        _startNetwork = _network();
        _networkChangedSince = null;
    }

    /// <summary>
    /// Si supervisiona solo un profilo della VPN di RdpManager: un indirizzo in <see cref="VpnDefaults.Network"/> e niente
    /// «tutto il traffico nel tunnel» (AllowedIPs con /0).
    /// </summary>
    internal static bool Supervised(WireGuardConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        static string[] Parts(string? list) => (list ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var inVpn = Parts(config.Address).Any(a => IPAddress.TryParse(a.Split('/')[0], out var ip) && VpnRelay.AllowedIpsCover(VpnDefaults.Network, ip));
        return inVpn && !Parts(config.AllowedIPs).Any(a => a.EndsWith("/0", StringComparison.Ordinal));
    }

    private async Task<string> SuperviseAsync(WireGuardConfig config, bool nm, DateTime now, CancellationToken ct)
    {
        var network = _network();
        if (await NetworkChangeAsync(config, nm, network, now, ct).ConfigureAwait(false) is { } restarted)
            return restarted;

        var mode = vpn.CurrentPath;
        // Il ponte ha avuto «senza relay» (404, 400, 426): inutile aspettare i 30 s. Una volta sola per ponte: poi si cambia
        // modo, oppure si è in pausa o (wg-quick) non c'è altro da provare.
        if (mode == LinuxVpnPath.Relay && _pauseUntil is null && !_gaveUp && vpn.RelayMissingStatus is { } status)
        {
            RelayRefused(status, now);
            NextCheck = FastCheck;
            return await NextModeAsync(config, nm, now, ct).ConfigureAwait(false);
        }

        var responds = await vpn.RespondsAsync(config, _attemptStart ?? now - FreshHandshake, ct).ConfigureAwait(false);
        if (responds == true && mode == LinuxVpnPath.Udp)
            _udpAnswered = true;
        if (responds == true && mode == LinuxVpnPath.Relay)
        {
            _relayMissingSince = null; // il relay va: un rifiuto di prima non conta più
            _relayMissingLogged = false;
        }
        if (responds != false)
        {
            _offline = false;
            var notice = "";
            if (_attemptStart is not null)
            {
                _attemptStart = null;
                _tried.Clear();
                _pauseUntil = null;
                _gaveUp = false;
                if (responds == true)
                {
                    if (mode == LinuxVpnPath.Relay && !config.AlwaysRelay)
                        _relayKnownAt ??= now;
                    // Una riga (e un avviso) quando cambia il modo, non a ogni breve caduta.
                    var described = Describe(mode, config);
                    if (described != _announced)
                    {
                        _announced = described;
                        _log("Tunnel acceso (" + described + ").");
                        if (mode == LinuxVpnPath.Relay && !config.AlwaysRelay)
                            notice = "VPN collegata via HTTPS: la rete blocca WireGuard.";
                    }
                }
            }
            if (nm && mode == LinuxVpnPath.Relay && !config.AlwaysRelay && !_udpRetryDone
                && _relayKnownAt is { } known && now - known >= UdpRetryAfter)
            {
                // Il relay può essere diventato «conosciuto» per caso (il server è tornato proprio durante quel tentativo).
                _udpRetryDone = true;
                _log("VPN: il collegamento via HTTPS è in uso da 15 minuti: riprovo una volta WireGuard in UDP.");
                return await SwitchAsync(config, LinuxVpnPath.Udp, nm, now, ct).ConfigureAwait(false);
            }
            return notice;
        }

        // Non risponde.
        if (_gaveUp)
            return ""; // wg-quick senza altro da provare: si aspetta la prossima accensione o il cambio di rete
        if (!network.HasIpv4Gateway)
        {
            // Senza rete (Wi-Fi spento, PC appena svegliato) non è colpa del modo: il tentativo non avanza, non si scrive e
            // non si cambia niente. Si ricontrolla con calma: quando la rete torna l'app richiama subito.
            _offline = true;
            _attemptStart = now;
            NextCheck = SlowCheck;
            return "";
        }
        NextCheck = FastCheck;
        if (_attemptStart is null || _offline)
        {
            _offline = false;
            _attemptStart = now; // il modo in uso ha ancora i suoi 20 o 30 s (da adesso, se la rete è appena tornata)
            return "";
        }
        if (mode == LinuxVpnPath.Udp && _relayMissingSince is not null && !RelayOff(config, now)
            && Modes(config, nm, now).Contains(LinuxVpnPath.Relay))
        {
            // Il relay era stato rifiutato e l'UDP non risponde: passato il tempo si riprova subito via HTTPS, anche in pausa.
            _log("VPN: riprovo anche il collegamento via HTTPS ("
                 + (config.AlwaysRelay && _udpAnswered ? "è passata un'ora"
                     : config.AlwaysRelay ? "sono passati 2 minuti e WireGuard in UDP non risponde" : "sono passati 2 minuti") + ").");
            _relayMissingSince = null;
            _pauseUntil = null;
            _tried.Clear();
            return await SwitchAsync(config, LinuxVpnPath.Relay, nm, now, ct).ConfigureAwait(false);
        }
        if (_pauseUntil is { } pause)
        {
            if (now < pause)
                return "";
            _pauseUntil = null;
            _tried.Clear();
            var first = Modes(config, nm, now)[0];
            if (!nm && first == vpn.CurrentPath && vpn.PathKnown)
            {
                _attemptStart = now; // wg-quick: rimettere lo stesso modo chiederebbe la password per niente
                return "";
            }
            return await SwitchAsync(config, first, nm, now, ct).ConfigureAwait(false);
        }
        if (now - _attemptStart.Value < AttemptTimeout(mode))
            return "";
        return await NextModeAsync(config, nm, now, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Il modo in uso non ha risposto in tempo: il prossimo del giro, o la pausa dopo un giro intero a vuoto. Con wg-quick
    /// dal collegamento via HTTPS si torna all'UDP una volta sola, poi si smette fino alla prossima accensione.
    /// </summary>
    private async Task<string> NextModeAsync(WireGuardConfig config, bool nm, DateTime now, CancellationToken ct, bool relayFailed = false)
    {
        var current = vpn.CurrentPath;
        _tried.Add(current);
        var why = relayFailed ? "" : $"nessuna risposta {Name(current)} dopo {(int)AttemptTimeout(current).TotalSeconds} s: ";
        // Con wg-quick il ritorno all'UDP non fa parte del giro: è la seconda e ultima password, qui sotto.
        var next = Modes(config, nm, now).Where(m => !_tried.Contains(m) && (nm || m != LinuxVpnPath.Udp))
            .Select(m => (LinuxVpnPath?)m).FirstOrDefault();
        if (next is { } mode)
        {
            if (!_unresolvedTold) // senza l'indirizzo del server il giro si ripete ogni 30 s: nel registro basta la prima volta
                _log($"VPN: {why}provo {Name(mode)}.");
            return await SwitchAsync(config, mode, nm, now, ct).ConfigureAwait(false);
        }
        // Senza l'indirizzo del server non si spende la password per l'UDP e non si smette: si riprova fra 30 s.
        var unresolved = _nameUnresolved;
        if (!nm && current == LinuxVpnPath.Relay && !_udpRestoreUsed && !unresolved)
        {
            _log($"VPN: {why}rimetto WireGuard in UDP (con wg-quick pkexec chiede la password, l'ultima volta per questa accensione).");
            return await SwitchAsync(config, LinuxVpnPath.Udp, nm, now, ct).ConfigureAwait(false);
        }
        if (!nm && !unresolved && (current == LinuxVpnPath.Relay || _relaySwitchUsed || _relayUnusable))
        {
            _gaveUp = true;
            NextCheck = SlowCheck;
            _log($"VPN: nessuna risposta {Name(current)}: con wg-quick non provo altro fino alla prossima accensione o al cambio di rete "
                 + "(al massimo due richieste della password per accensione).");
            return "";
        }
        if (unresolved)
        {
            _pauseUntil = now + VpnEndpointResolver.RetryDelay;
            if (_unresolvedTold)
                return "";
            _unresolvedTold = true;
            _log("VPN: non trovo l'indirizzo del server: il tunnel resta com'è. " + RetryText);
            return "";
        }
        // NetworkManager, o wg-quick ancora in UDP con il relay che non si è aperto (nessuna password spesa): si riprova dopo.
        _pauseUntil = now + EmptyCyclePause;
        _log("VPN: nessuna risposta" + (_tried.Contains(LinuxVpnPath.Relay) ? " né in UDP né via HTTPS" : "") + ": riprovo tra 2 minuti.");
        return "";
    }

    /// <summary>I modi possibili adesso, nell'ordine dei tentativi.</summary>
    private List<LinuxVpnPath> Modes(WireGuardConfig config, bool nm, DateTime now)
    {
        var relay = !_relayUnusable && !RelayOff(config, now)
                    && (nm || !_relaySwitchUsed || vpn.CurrentPath == LinuxVpnPath.Relay);
        if (config.AlwaysRelay)
            return [relay ? LinuxVpnPath.Relay : LinuxVpnPath.Udp];
        return relay ? [LinuxVpnPath.Udp, LinuxVpnPath.Relay] : [LinuxVpnPath.Udp];
    }

    private async Task<string> SwitchAsync(WireGuardConfig config, LinuxVpnPath mode, bool nm, DateTime now, CancellationToken ct)
    {
        NextCheck = FastCheck;
        var r = await vpn.SwitchAsync(config, mode, ct, _lookups).ConfigureAwait(false);
        if (r.RelayUnusable)
        {
            // Il profilo non permette il relay. Il tunnel non è stato toccato: al prossimo giro si va avanti senza.
            _relayUnusable = true;
            _log(r.Message);
            return "";
        }
        if (r.RelayMissing is { } status)
        {
            // Server senza relay: lo dice il ponte prima di toccare il tunnel. Una riga, e per un po' niente relay.
            RelayRefused(status, now);
        }
        if (r.TunnelUntouched)
        {
            // Il ponte non si è aperto (o il server non ha il relay), o non c'è l'indirizzo del server: per questo giro il
            // modo è provato a vuoto.
            if (r.RelayNotOpen)
                _log("VPN: " + r.Message);
            if (r.NameUnresolved)
            {
                _nameUnresolved = true;
                if (_attemptStart is null)
                    return ""; // il tunnel di adesso rispondeva (nuovo tentativo dell'UDP, rete cambiata): resta com'è
            }
            _tried.Add(mode);
            return await NextModeAsync(config, nm, now, ct, relayFailed: true).ConfigureAwait(false);
        }
        _nameUnresolved = false;
        _unresolvedTold = false;
        _udpAnswered = false; // il tunnel è cambiato: si vedrà se risponde
        if (!nm)
        {
            // pkexec ha chiesto la password (anche se non è stata data): conta.
            if (mode == LinuxVpnPath.Relay)
                _relaySwitchUsed = true;
            else
                _udpRestoreUsed = true;
        }
        _attemptStart = now;
        if (r.Success)
            return "";
        _failures++;
        return "VPN non collegata: " + r.Message;
    }

    /// <summary>
    /// Cambio di rete: nessun IPv4 e nessun gateway in comune con la rete dell'accensione, stabile per
    /// <see cref="NetworkChangeDelay"/>, almeno <see cref="NetworkRestartGap"/> tra due riaccensioni. Con NetworkManager si
    /// riparte dal primo modo; con wg-quick il tunnel resta com'è e si riparte da capo coi tentativi, ma le due richieste
    /// della password restano quelle dell'accensione.
    /// </summary>
    private async Task<string?> NetworkChangeAsync(WireGuardConfig config, bool nm, LinuxLocalNetwork current, DateTime now, CancellationToken ct)
    {
        if (!LinuxLocalNetwork.IsChange(_startNetwork, current))
        {
            _networkChangedSince = null;
            return null;
        }
        _networkChangedSince ??= now;
        if (now - _networkChangedSince.Value < NetworkChangeDelay || (_lastNetworkRestart is { } last && now - last < NetworkRestartGap))
            return null;

        _networkChangedSince = null;
        _startNetwork = current;
        _tried.Clear();
        _pauseUntil = null;
        _relayKnownAt = null;
        _udpRetryDone = false;
        _relayUnusable = false;
        _relayMissingSince = null; // una risposta «senza relay» può essere stata di un proxy della rete di prima
        _relayMissingLogged = false;
        _gaveUp = false;
        _nameUnresolved = false;
        if (!nm)
        {
            _log("VPN: la rete è cambiata. Con wg-quick il tunnel resta com'è (riaccenderlo chiederebbe la password).");
            return null;
        }
        _lastNetworkRestart = now;
        _log("VPN: la rete è cambiata: riparto dal primo modo.");
        return await SwitchAsync(config, Modes(config, nm, now)[0], nm, now, ct).ConfigureAwait(false);
    }

    /// <summary>Il relay ha risposto «senza relay»: fuori dal giro per un po' (<see cref="RelayOff"/>), con una riga sola nel registro.</summary>
    private void RelayRefused(HttpStatusCode status, DateTime now)
    {
        if (!_relayMissingLogged)
            _log(VpnRelay.MissingOnServerLog(status));
        _relayMissingLogged = true;
        _relayMissingSince = now;
    }

    /// <summary>
    /// Vero finché il relay rifiutato resta fuori dal giro: 2 minuti, o un'ora con «sempre via HTTPS» se il tunnel in UDP
    /// di adesso risponde (<see cref="VpnRelay.MissingRetryAfter"/>).
    /// </summary>
    private bool RelayOff(WireGuardConfig config, DateTime now) =>
        _relayMissingSince is { } since && now - since < VpnRelay.MissingRetryAfter(config.AlwaysRelay, _udpAnswered);

    private static readonly string RetryText =
        $"Riprovo fra {(int)VpnEndpointResolver.RetryDelay.TotalSeconds} s e quando cambia la rete.";

    private static TimeSpan AttemptTimeout(LinuxVpnPath mode) =>
        mode == LinuxVpnPath.Relay ? VpnRelay.AttemptTimeout : VpnEndpointChoice.SwitchTimeout;

    private static string Name(LinuxVpnPath mode) => mode == LinuxVpnPath.Relay ? "via HTTPS" : "in UDP";

    private static string Describe(LinuxVpnPath mode, WireGuardConfig config) => mode switch
    {
        LinuxVpnPath.Relay when config.AlwaysRelay => "via HTTPS: scelto nelle impostazioni",
        LinuxVpnPath.Relay => "via HTTPS: la rete blocca WireGuard",
        _ => "UDP",
    };
}
