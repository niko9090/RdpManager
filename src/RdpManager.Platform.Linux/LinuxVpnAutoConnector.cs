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
/// vuoto e il tunnel resta com'è. Con wg-quick ogni cambio chiede la password: prima di lasciare l'UDP si cerca di nuovo
/// l'indirizzo del server (se è cambiato basta cambiare l'endpoint), poi il passaggio via HTTPS e, se il ponte non
/// risponde per 30 s, il ritorno all'UDP.
/// </para>
/// <para>
/// Non si arrende: un'accensione fallita si riprova dopo <see cref="RetryDelays"/> (1, 2, 5 e 15 minuti, poi ogni 15
/// minuti per sempre); il conto si azzera quando il tunnel risulta acceso, al cambio di rete e con <see cref="RetryNow"/>
/// («Ricollega»). Con wg-quick ogni comando chiede la password: il supervisore ne chiede al massimo
/// <see cref="PasswordPack"/> per «pacchetto», che si rinnova a ogni cambio di rete, dopo <see cref="PasswordPackRenewal"/>
/// dall'ultima richiesta, con un'accensione fatta da altri e con «Ricollega». Una password annullata o scaduta conta. A
/// pacchetto finito si avvisa una volta (<see cref="StoppedNotice"/>, <see cref="WaitingForUser"/>).
/// </para>
/// <para>
/// Se il tunnel non si può verificare (<see cref="LinuxWireGuard.RespondsAsync"/> dà null: né ping né prova TCP) per
/// <see cref="UnverifiedWait"/>, con NetworkManager si prova il modo dopo, al massimo ogni <see cref="UnverifiedRoundGap"/>;
/// con wg-quick no (chiederebbe la password senza sapere se serve).
/// </para>
/// <para>
/// Senza rete (nessun gateway IPv4) il tentativo non avanza. Si supervisiona solo un profilo della VPN di RdpManager
/// (indirizzo in <see cref="VpnDefaults.Network"/>, AllowedIPs senza /0): con gli altri, come nella 1.23.0, si riaccende
/// soltanto il tunnel caduto.
/// </para>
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
    public static readonly TimeSpan FastCheck = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan SlowCheck = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan EmptyCyclePause = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan UdpRetryAfter = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan NetworkChangeDelay = TimeSpan.FromSeconds(6);
    public static readonly TimeSpan NetworkRestartGap = TimeSpan.FromSeconds(60);

    /// <summary>Fuori da un tentativo basta un handshake più giovane di così (WireGuard lo rinnova ogni 2 minuti).</summary>
    public static readonly TimeSpan FreshHandshake = TimeSpan.FromSeconds(180);

    /// <summary>Attese dopo un'accensione fallita: 1, 2, 5 e 15 minuti, poi 15 minuti per sempre.</summary>
    public static readonly IReadOnlyList<TimeSpan> RetryDelays =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15)];

    /// <summary>wg-quick: le richieste della password che il supervisore può fare in un pacchetto.</summary>
    public const int PasswordPack = 2;

    /// <summary>wg-quick: il pacchetto si rinnova dopo così dall'ultima richiesta (o dallo stop), oltre che al cambio di rete.</summary>
    public static readonly TimeSpan PasswordPackRenewal = TimeSpan.FromHours(1);

    /// <summary>Un tunnel che non si può verificare per così tanto è «da verificare» (vedi <see cref="UnverifiedRoundGap"/>).</summary>
    public static readonly TimeSpan UnverifiedWait = TimeSpan.FromMinutes(5);

    /// <summary>Con un tunnel da verificare (NetworkManager) si cambia modo al massimo così spesso.</summary>
    public static readonly TimeSpan UnverifiedRoundGap = TimeSpan.FromMinutes(15);

    /// <summary>wg-quick a pacchetto finito: l'avviso, una volta, con il pulsante «Ricollega».</summary>
    public const string StoppedNotice = "VPN ferma: premi Ricollega.";

    /// <summary>L'attesa dopo <paramref name="failures"/> accensioni fallite di fila (da 1).</summary>
    public static TimeSpan RetryDelay(int failures) => RetryDelays[Math.Clamp(failures - 1, 0, RetryDelays.Count - 1)];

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
    private DateTime? _retryAt;                       // tunnel spento: la prossima accensione non prima di così
    private LinuxLocalNetwork? _downNetwork;          // la rete dell'ultima accensione fallita
    private int _passwordsUsed;                       // wg-quick: richieste della password di questo pacchetto
    private DateTime? _packMark;                      // l'ultima richiesta della password, o lo stop: da qui l'ora del rinnovo
    private bool _stoppedTold;                        // l'avviso «VPN ferma» c'è già (fino a un pacchetto nuovo)
    private volatile bool _waitingForUser;
    private int _retryRequested;                      // «Ricollega», dal thread dell'interfaccia
    private string? _reapplyAddress;                  // wg-quick: l'indirizzo nuovo dalla riconferma, da mettere nel tunnel
    private bool _reapplyTold;
    private DateTime? _endpointCheckedFor;            // il tentativo dell'UDP per cui si è già cercato di nuovo l'indirizzo
    private DateTime? _unverifiedSince;               // da allora il tunnel non si può verificare
    private DateTime? _blindRoundAt;                  // l'ultimo cambio di modo con il tunnel da verificare
    private bool _blindTold;

    /// <summary>Accensioni fallite di fila.</summary>
    public int Failures => _failures;

    /// <summary>Quando rifare il controllo: <see cref="FastCheck"/> finché il tunnel non risponde, se no <see cref="SlowCheck"/>.</summary>
    public TimeSpan NextCheck { get; private set; } = SlowCheck;

    /// <summary>wg-quick: il pacchetto delle password è finito e la VPN non va. L'app mostra il pulsante «Ricollega».</summary>
    public bool WaitingForUser
    {
        get => _waitingForUser;
        private set => _waitingForUser = value;
    }

    /// <summary>
    /// «Ricollega»: al prossimo giro si riprova subito, senza attese e con un pacchetto nuovo di richieste della password.
    /// Si può chiamare da qualunque thread.
    /// </summary>
    public void RetryNow() => Interlocked.Exchange(ref _retryRequested, 1);

    /// <summary>
    /// La riconferma ha dato a questo PC un altro indirizzo e il tunnel acceso è di wg-quick: al prossimo giro lo si
    /// riaccende col profilo nuovo (<see cref="LinuxWireGuard.RecycleAsync"/>: due richieste della password, dentro il
    /// pacchetto). Se il pacchetto non basta resta da fare, con un avviso una volta.
    /// </summary>
    public void RequestReapply(string address)
    {
        _reapplyAddress = address;
        _reapplyTold = false;
    }

    /// <summary>L'avviso per un indirizzo nuovo che con wg-quick per ora non si mette nel tunnel.</summary>
    public static string ReapplyNotice(string address) =>
        "Il server di marshmelloVPN ha dato a questo PC un nuovo indirizzo (" + address + "): spegni e riaccendi marshmelloVPN per usarlo.";

    /// <summary>Un giro di controllo. Restituisce una riga da mostrare ("" = niente da dire).</summary>
    public async Task<string> TickAsync(CancellationToken ct = default)
    {
        NextCheck = SlowCheck;
        var now = _now();
        if (Interlocked.Exchange(ref _retryRequested, 0) == 1)
        {
            _log("VPN: «Ricollega»: riprovo subito.");
            _failures = 0;
            _retryAt = null;
            _warnedMissingTools = false;
            RenewPack(null);
        }
        var profile = loadProfile();
        if (!VpnProvisioning.ShouldAutoConnect(profile) || vpn.StoppedByUser)
        {
            WaitingForUser = false;
            return "";
        }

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
        if (!nm && _packMark is { } mark && now - mark >= PasswordPackRenewal)
            RenewPack("è passata un'ora");
        // Un solo giro di ricerche per controllo: se si provano più modi, l'UDP e il relay cercano i loro indirizzi insieme e
        // tutto il controllo non aspetta il DNS più di LinuxWireGuard.LookupBudget.
        _lookups = vpn.NewLookups(ct);
        if (!await vpn.IsConnectedAsync(ct).ConfigureAwait(false))
            return await ReconnectAsync(config, nm, now, ct).ConfigureAwait(false);

        // Acceso: il conto delle accensioni fallite si azzera.
        _failures = 0;
        _retryAt = null;
        _downNetwork = null;
        _wasConnected = true;
        if (vpn.StartCount != _followed)
        {
            // Accesa da altri (pannello, sessione, importazione) o trovata accesa all'avvio (magari sul ponte morto con l'app
            // di prima): si segue da capo, con un pacchetto nuovo di richieste della password, e il profilo è già quello nuovo.
            Follow(now);
            RenewPack(null);
            _reapplyAddress = null;
        }
        if (_reapplyAddress is not null)
        {
            if (nm)
                _reapplyAddress = null; // con NetworkManager l'ha già fatto la riconferma
            else
                return await ReapplyAsync(config, now, ct).ConfigureAwait(false);
        }
        if (!Supervised(config))
            return ""; // un profilo non della VPN di RdpManager: come nella 1.23.0, solo riaccensione se cade
        var notice = await SuperviseAsync(config, nm, now, ct).ConfigureAwait(false);
        if (_networkChangedSince is not null && NextCheck > NetworkChangeDelay)
            NextCheck = NetworkChangeDelay;
        return notice;
    }

    /// <summary>
    /// Il tunnel è spento: lo si accende. Dopo un tentativo fallito si aspetta <see cref="RetryDelay"/>; un cambio di rete fa
    /// riprovare subito. Con wg-quick ogni tentativo è una richiesta della password, nel pacchetto.
    /// </summary>
    private async Task<string> ReconnectAsync(WireGuardConfig config, bool nm, DateTime now, CancellationToken ct)
    {
        var dropped = _wasConnected;
        _wasConnected = false;
        var network = _network();
        if (_retryAt is not null && _downNetwork is { } lastDown && LinuxLocalNetwork.IsChange(lastDown, network))
        {
            _log("VPN: la rete è cambiata: riprovo subito ad accenderla.");
            _failures = 0;
            _retryAt = null;
            RenewPack(null);
        }
        if (_retryAt is { } at && now < at)
        {
            NextCheck = Clamp(at - now);
            return "";
        }
        if (!nm && !HasPasswords(1))
            return Stopped(now);
        var asked = vpn.PkexecCount;
        var result = await vpn.EnsureConnectedAsync(config, ct, _lookups).ConfigureAwait(false);
        Spend(vpn.PkexecCount - asked, now);
        if (result.NameUnresolved)
        {
            // Il DNS non risponde: non è un tentativo fallito (nessuna attesa più lunga), si riprova fra 30 s e quando la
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
            var delay = RetryDelay(_failures);
            _retryAt = now + delay;
            _downNetwork = network;
            NextCheck = Clamp(delay);
            var line = "VPN non collegata: " + result.Message;
            if (!nm && !HasPasswords(1))
            {
                _log(line);
                var stop = Stopped(now);
                return stop.Length > 0 ? line + " " + stop : line;
            }
            line += " Riprovo fra " + Minutes(delay) + ".";
            _log(line);
            return line;
        }
        _failures = 0;
        _retryAt = null;
        _downNetwork = null;
        _unresolvedTold = false;
        _wasConnected = true;
        Follow(now);
        NextCheck = FastCheck;
        return (dropped ? "VPN ricollegata" : "VPN collegata") + (vpn.CurrentPath == LinuxVpnPath.Relay ? " via HTTPS." : ".");
    }

    /// <summary>
    /// wg-quick, indirizzo nuovo dalla riconferma: il tunnel si riaccende col profilo nuovo, due richieste della password
    /// dentro il pacchetto. Se il pacchetto non basta resta da fare (un avviso, una volta) e intanto non si cambia modo: col
    /// vecchio indirizzo il server non risponde comunque.
    /// </summary>
    private async Task<string> ReapplyAsync(WireGuardConfig config, DateTime now, CancellationToken ct)
    {
        var address = _reapplyAddress!;
        if (!HasPasswords(2))
        {
            if (_reapplyTold)
                return "";
            _reapplyTold = true;
            _log("VPN: il server ha dato a questo PC l'indirizzo " + address + ": con wg-quick riaccendere il tunnel chiede la "
                 + "password due volte e il pacchetto non basta: lo faccio al prossimo (fra un'ora, al cambio di rete o con «Ricollega»).");
            return ReapplyNotice(address);
        }
        _reapplyAddress = null;
        _log("VPN: il server ha dato a questo PC l'indirizzo " + address + ": riaccendo il tunnel col profilo nuovo "
             + "(con wg-quick pkexec chiede la password due volte).");
        var before = vpn.PkexecCount;
        var r = await vpn.RecycleAsync(config, ct).ConfigureAwait(false);
        Spend(vpn.PkexecCount - before, now);
        _followed = vpn.StartCount; // la riaccensione è del supervisore: non rinnova il pacchetto
        NextCheck = FastCheck;
        if (r.Success)
        {
            Follow(now);
            return "VPN aggiornata: il server ha dato a questo PC l'indirizzo " + address + ".";
        }
        if (await vpn.IsConnectedAsync(ct).ConfigureAwait(false))
            _reapplyAddress = address; // lo spegnimento non è riuscito: il tunnel è quello di prima, resta da fare
        _log("VPN: il nuovo indirizzo di questo PC non è stato applicato al tunnel: " + r.Message);
        return "VPN non aggiornata col nuovo indirizzo: " + r.Message;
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
        _endpointCheckedFor = null;
        _unverifiedSince = null;
        _blindRoundAt = null;
        _blindTold = false;
        WaitingForUser = false;
        _stoppedTold = false;
    }

    /// <summary>
    /// Un pacchetto nuovo di richieste della password (wg-quick): i passaggi via HTTPS e il ritorno all'UDP tornano nel
    /// giro, che riparte da capo. Una riga nel registro solo se il pacchetto di prima era servito.
    /// </summary>
    private void RenewPack(string? why)
    {
        var used = _passwordsUsed > 0 || _gaveUp || WaitingForUser;
        _passwordsUsed = 0;
        _packMark = null;
        _stoppedTold = false;
        WaitingForUser = false;
        _relaySwitchUsed = false;
        _udpRestoreUsed = false;
        _gaveUp = false;
        _tried.Clear();
        _pauseUntil = null;
        if (used && why is not null)
            _log($"VPN: {why}: con wg-quick posso di nuovo chiedere la password (al massimo {PasswordPack} volte).");
    }

    private bool HasPasswords(int needed) => _passwordsUsed + needed <= PasswordPack;

    /// <summary>Conta le richieste della password fatte (i comandi pkexec del supervisore).</summary>
    private void Spend(int requests, DateTime now)
    {
        if (requests <= 0)
            return;
        _passwordsUsed += requests;
        _packMark = now;
    }

    /// <summary>
    /// wg-quick: servirebbe un'altra richiesta della password ma il pacchetto è finito, o non c'è altro da provare. Si
    /// aspetta il rinnovo (un'ora, il cambio di rete) o «Ricollega»; l'avviso una volta per pacchetto.
    /// </summary>
    private string Stopped(DateTime now)
    {
        WaitingForUser = true;
        _packMark ??= now;
        if (_stoppedTold)
            return "";
        _stoppedTold = true;
        _log("VPN: con wg-quick per ora non chiedo altre password: riprovo fra un'ora, al cambio di rete o con «Ricollega».");
        return StoppedNotice;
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
        if (responds is null)
        {
            _unverifiedSince ??= now;
            if (await UnverifiedRoundAsync(config, nm, now, ct).ConfigureAwait(false) is { } blind)
                return blind;
        }
        else
        {
            _unverifiedSince = null;
            _blindTold = false;
        }
        if (responds == true)
        {
            WaitingForUser = false;
            _stoppedTold = false;
        }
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
        if (!nm && mode == LinuxVpnPath.Udp && _endpointCheckedFor != _attemptStart
            && await RefreshEndpointAsync(config, now, ct).ConfigureAwait(false) is { } refreshed)
            return refreshed;
        return await NextModeAsync(config, nm, now, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// wg-quick, l'UDP non risponde: prima di cambiare modo si cerca di nuovo l'indirizzo del server. Se è cambiato si cambia
    /// solo l'endpoint (una richiesta della password, nel pacchetto) e l'UDP ha di nuovo i suoi 20 s. Null: stesso
    /// indirizzo, o niente da fare.
    /// </summary>
    private async Task<string?> RefreshEndpointAsync(WireGuardConfig config, DateTime now, CancellationToken ct)
    {
        _endpointCheckedFor = _attemptStart;
        if (!HasPasswords(1))
            return null;
        var before = vpn.PkexecCount;
        var r = await vpn.RefreshEndpointAsync(config, ct, _lookups).ConfigureAwait(false);
        Spend(vpn.PkexecCount - before, now);
        if (r is null)
            return null;
        _attemptStart = now;
        _endpointCheckedFor = now;
        NextCheck = FastCheck;
        return r.Success ? "" : "VPN non collegata: " + r.Message;
    }

    /// <summary>
    /// Il tunnel non si può verificare (né ping né prova TCP) da <see cref="UnverifiedWait"/>: con NetworkManager si prova il
    /// modo dopo, al massimo ogni <see cref="UnverifiedRoundGap"/>. Con wg-quick no: cambiare modo alla cieca chiederebbe la
    /// password senza sapere se serve (una riga nel registro). Null: niente da fare adesso.
    /// </summary>
    private async Task<string?> UnverifiedRoundAsync(WireGuardConfig config, bool nm, DateTime now, CancellationToken ct)
    {
        if (_unverifiedSince is not { } since || now - since < UnverifiedWait || _pauseUntil is not null || _gaveUp
            || !_network().HasIpv4Gateway || (_blindRoundAt is { } last && now - last < UnverifiedRoundGap))
            return null;
        if (!nm)
        {
            if (!_blindTold)
                _log("VPN: da 5 minuti non riesco a verificare che il tunnel risponda (né ping né prova TCP): con wg-quick non "
                     + "cambio modo alla cieca, per non chiedere la password.");
            _blindTold = true;
            return null;
        }
        _blindRoundAt = now;
        _log("VPN: da 5 minuti non riesco a verificare che il tunnel risponda (né ping né prova TCP): provo il modo dopo.");
        _attemptStart ??= now;
        return await NextModeAsync(config, nm, now, ct, relayFailed: true).ConfigureAwait(false);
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
            if (!nm && !HasPasswords(1))
                return GiveUp(current, now);
            if (!_unresolvedTold) // senza l'indirizzo del server il giro si ripete ogni 30 s: nel registro basta la prima volta
                _log($"VPN: {why}provo {Name(mode)}.");
            return await SwitchAsync(config, mode, nm, now, ct).ConfigureAwait(false);
        }
        // Senza l'indirizzo del server non si spende la password per l'UDP e non si smette: si riprova fra 30 s.
        var unresolved = _nameUnresolved;
        if (!nm && current == LinuxVpnPath.Relay && !_udpRestoreUsed && !unresolved)
        {
            if (!HasPasswords(1))
                return GiveUp(current, now);
            _log($"VPN: {why}rimetto WireGuard in UDP (con wg-quick pkexec chiede la password).");
            return await SwitchAsync(config, LinuxVpnPath.Udp, nm, now, ct).ConfigureAwait(false);
        }
        if (!nm && !unresolved && (current == LinuxVpnPath.Relay || _relaySwitchUsed || _relayUnusable))
            return GiveUp(current, now);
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

    /// <summary>wg-quick: niente altro da provare con questo pacchetto di richieste della password.</summary>
    private string GiveUp(LinuxVpnPath current, DateTime now)
    {
        _gaveUp = true;
        NextCheck = SlowCheck;
        _log($"VPN: nessuna risposta {Name(current)}: con wg-quick per ora non ho altro da provare.");
        return Stopped(now);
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
        if (!nm && !HasPasswords(1))
        {
            _gaveUp = true;
            NextCheck = SlowCheck;
            return Stopped(now);
        }
        var before = vpn.PkexecCount;
        var r = await vpn.SwitchAsync(config, mode, ct, _lookups).ConfigureAwait(false);
        Spend(vpn.PkexecCount - before, now);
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
        return "VPN non collegata: " + r.Message;
    }

    /// <summary>
    /// Cambio di rete: nessun IPv4 e nessun gateway in comune con la rete dell'accensione, stabile per
    /// <see cref="NetworkChangeDelay"/>, almeno <see cref="NetworkRestartGap"/> tra due riaccensioni. Con NetworkManager si
    /// riparte dal primo modo; con wg-quick il tunnel resta com'è e si riparte da capo coi tentativi, con un pacchetto nuovo
    /// di richieste della password.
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
            RenewPack(null);
            _log($"VPN: la rete è cambiata. Con wg-quick il tunnel resta com'è; se non risponde riprovo da capo (al massimo {PasswordPack} richieste della password).");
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

    /// <summary>Il prossimo controllo fra <paramref name="wait"/>, ma non oltre <see cref="SlowCheck"/> né prima di <see cref="FastCheck"/>.</summary>
    private static TimeSpan Clamp(TimeSpan wait) => wait < FastCheck ? FastCheck : wait > SlowCheck ? SlowCheck : wait;

    private static string Minutes(TimeSpan wait) =>
        wait.TotalMinutes is var m && m == 1 ? "1 minuto" : m >= 1 ? $"{m:0} minuti" : $"{wait.TotalSeconds:0} s";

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
