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
/// volta sola. Un cambio di rete stabile fa ripartire dal primo modo (solo NetworkManager). Con wg-quick ogni cambio chiede
/// la password: si passa via HTTPS al massimo una volta per accensione chiesta e non si torna da soli all'UDP.
/// </para>
/// Non insiste: dopo <see cref="MaxFailures"/> tentativi falliti di fila smette (ogni tentativo con wg-quick chiede la
/// password) finché la VPN non risulta di nuovo accesa o si chiama <see cref="Reset"/>.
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
    private bool _udpRetryDone, _httpsSwitchUsed, _relayUnusable, _gaveUp;
    private DateTime? _relayMissingUntil;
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
        if (!await vpn.IsConnectedAsync(ct).ConfigureAwait(false))
        {
            var dropped = _wasConnected;
            _wasConnected = false;
            var result = await vpn.EnsureConnectedAsync(config, ct).ConfigureAwait(false);
            if (!result.Success)
            {
                _failures++;
                return "VPN non collegata: " + result.Message;
            }
            _failures = 0;
            _wasConnected = true;
            Follow(now);
            NextCheck = FastCheck;
            return (dropped ? "VPN ricollegata" : "VPN collegata") + (vpn.CurrentPath == LinuxVpnPath.Relay ? " via HTTPS." : ".");
        }

        _failures = 0;
        _wasConnected = true;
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
        _httpsSwitchUsed = vpn.CurrentPath == LinuxVpnPath.Relay;
        _relayUnusable = false;
        _gaveUp = false;
        _startNetwork = _network();
        _networkChangedSince = null;
    }

    private async Task<string> SuperviseAsync(WireGuardConfig config, bool nm, DateTime now, CancellationToken ct)
    {
        if (await NetworkChangeAsync(config, nm, now, ct).ConfigureAwait(false) is { } restarted)
            return restarted;

        var mode = vpn.CurrentPath;
        // Il ponte ha avuto «senza relay» (404, 400, 426): inutile aspettare i 30 s. Una volta sola per ponte: poi si cambia
        // modo, oppure si è in pausa o (wg-quick) non c'è altro da provare.
        if (mode == LinuxVpnPath.Relay && _pauseUntil is null && !_gaveUp && vpn.RelayMissingStatus is { } status)
        {
            if (!(_relayMissingUntil > now))
                _log(VpnRelay.MissingOnServerLog(status));
            _relayMissingUntil = now + VpnRelay.MissingRetryAfter;
            NextCheck = FastCheck;
            return await NextModeAsync(config, nm, now, ct).ConfigureAwait(false);
        }

        var responds = await vpn.RespondsAsync(config, _attemptStart ?? now - FreshHandshake, ct).ConfigureAwait(false);
        if (responds != false)
        {
            var notice = "";
            if (_attemptStart is not null)
            {
                _attemptStart = null;
                _tried.Clear();
                _pauseUntil = null;
                _gaveUp = false;
                if (responds == true)
                {
                    _log("Tunnel acceso (" + Describe(mode, config) + ").");
                    if (mode == LinuxVpnPath.Relay && !config.AlwaysRelay)
                    {
                        _relayKnownAt ??= now;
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
        NextCheck = FastCheck;
        if (_attemptStart is null)
        {
            _attemptStart = now; // il modo in uso ha ancora i suoi 20 o 30 s per tornare a rispondere
            return "";
        }
        if (_pauseUntil is { } pause)
        {
            if (now < pause)
                return "";
            _pauseUntil = null;
            _tried.Clear();
            return await SwitchAsync(config, Modes(config, nm, now)[0], nm, now, ct).ConfigureAwait(false);
        }
        if (now - _attemptStart.Value < AttemptTimeout(mode))
            return "";
        return await NextModeAsync(config, nm, now, ct).ConfigureAwait(false);
    }

    /// <summary>Il modo in uso non ha risposto in tempo: il prossimo del giro, o la pausa dopo un giro intero a vuoto.</summary>
    private async Task<string> NextModeAsync(WireGuardConfig config, bool nm, DateTime now, CancellationToken ct)
    {
        var current = vpn.CurrentPath;
        _tried.Add(current);
        // Con wg-quick non si torna da soli all'UDP (costerebbe un'altra richiesta della password), salvo con «sempre via
        // HTTPS» quando il relay non c'è.
        var next = Modes(config, nm, now).Where(m => !_tried.Contains(m) && (nm || m != LinuxVpnPath.Udp || config.AlwaysRelay))
            .Select(m => (LinuxVpnPath?)m).FirstOrDefault();
        if (next is { } mode)
        {
            _log($"VPN: nessuna risposta {Name(current)} dopo {(int)AttemptTimeout(current).TotalSeconds} s: provo {Name(mode)}.");
            return await SwitchAsync(config, mode, nm, now, ct).ConfigureAwait(false);
        }
        if (!nm)
        {
            _gaveUp = true;
            NextCheck = SlowCheck;
            _log($"VPN: nessuna risposta {Name(current)}: con wg-quick non provo altro fino alla prossima accensione o al cambio di rete "
                 + "(ogni cambio chiede la password).");
            return "";
        }
        _pauseUntil = now + EmptyCyclePause;
        _log("VPN: nessuna risposta" + (_tried.Contains(LinuxVpnPath.Relay) ? " né in UDP né via HTTPS" : "") + ": riprovo tra 2 minuti.");
        return "";
    }

    /// <summary>I modi possibili adesso, nell'ordine dei tentativi.</summary>
    private List<LinuxVpnPath> Modes(WireGuardConfig config, bool nm, DateTime now)
    {
        var relay = !_relayUnusable && !(_relayMissingUntil > now)
                    && (nm || !_httpsSwitchUsed || vpn.CurrentPath == LinuxVpnPath.Relay);
        if (config.AlwaysRelay)
            return [relay ? LinuxVpnPath.Relay : LinuxVpnPath.Udp];
        return relay ? [LinuxVpnPath.Udp, LinuxVpnPath.Relay] : [LinuxVpnPath.Udp];
    }

    private async Task<string> SwitchAsync(WireGuardConfig config, LinuxVpnPath mode, bool nm, DateTime now, CancellationToken ct)
    {
        NextCheck = FastCheck;
        if (mode == LinuxVpnPath.Relay && !nm)
        {
            _httpsSwitchUsed = true; // anche se la password non viene data: non si richiede fino alla prossima accensione
            _log("VPN: con wg-quick il passaggio al collegamento via HTTPS chiede la password di amministratore (pkexec).");
        }
        var r = await vpn.SwitchAsync(config, mode, ct).ConfigureAwait(false);
        if (r.RelayUnusable)
        {
            // Il tunnel non è stato toccato: al prossimo giro si va avanti senza il relay.
            _relayUnusable = true;
            _log(r.Message);
            return "";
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
    /// riparte dal primo modo; con wg-quick il tunnel resta com'è, ma il passaggio via HTTPS torna possibile.
    /// </summary>
    private async Task<string?> NetworkChangeAsync(WireGuardConfig config, bool nm, DateTime now, CancellationToken ct)
    {
        var current = _network();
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
        _httpsSwitchUsed = false;
        _relayUnusable = false;
        _relayMissingUntil = null; // una risposta «senza relay» può essere stata di un proxy della rete di prima
        _gaveUp = false;
        if (!nm)
        {
            _log("VPN: la rete è cambiata. Con wg-quick il tunnel resta com'è (riaccenderlo chiederebbe la password).");
            return null;
        }
        _lastNetworkRestart = now;
        _log("VPN: la rete è cambiata: riparto dal primo modo.");
        return await SwitchAsync(config, Modes(config, nm, now)[0], nm, now, ct).ConfigureAwait(false);
    }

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
