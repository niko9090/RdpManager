using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using RdpManager.Core;

namespace RdpManager.Platform.Linux;

public enum LinuxVpnBackend { NetworkManager, WgQuick }

/// <summary>Come passa il tunnel: WireGuard in UDP verso l'endpoint vero (LAN o pubblico) o via HTTPS col ponte locale.</summary>
public enum LinuxVpnPath { Udp, Relay }

/// <summary>Un comando esterno da eseguire (programma + argomenti, senza shell).</summary>
public sealed record LinuxCommand(string FileName, IReadOnlyList<string> Arguments)
{
    public override string ToString() => FileName + " " + string.Join(' ', Arguments);
}

/// <summary>Costruzione dei comandi (pura, provabile ovunque). Il nome del tunnel è anche il nome del file .conf e dell'interfaccia (max 15 caratteri).</summary>
public static class LinuxWireGuardCommands
{
    public static string DefaultConfPath(string? dataFolder = null, string tunnel = VpnDefaults.TunnelName) =>
        Path.Combine(dataFolder ?? AppPaths.DataFolder, "vpn", tunnel + ".conf");

    /// <summary>
    /// Il .conf per Linux: stesso contenuto del Core, righe con LF. «LanEndpoint» e «Relay» sono chiavi solo di RdpManager:
    /// wg-quick (wg setconf) e NetworkManager non le conoscono e rifiutano il file («Line unrecognized»), quindi qui non si
    /// scrivono mai.
    /// </summary>
    public static string ConfText(WireGuardConfig config) =>
        (config with { LanEndpoint = "", Relay = "" }).ToConf().Replace("\r\n", "\n");

    // NetworkManager: l'importazione dà alla connessione il nome del file.
    public static LinuxCommand NmImport(string confPath) => new("nmcli", ["connection", "import", "type", "wireguard", "file", confPath]);
    public static LinuxCommand NmDelete(string tunnel = VpnDefaults.TunnelName) => new("nmcli", ["connection", "delete", tunnel]);
    public static LinuxCommand NmUp(string tunnel = VpnDefaults.TunnelName) => new("nmcli", ["connection", "up", tunnel]);
    public static LinuxCommand NmDown(string tunnel = VpnDefaults.TunnelName) => new("nmcli", ["connection", "down", tunnel]);
    public static LinuxCommand NmActive() => new("nmcli", ["-t", "-f", "NAME,TYPE,DEVICE", "connection", "show", "--active"]);
    public static LinuxCommand NmVersion() => new("nmcli", ["--version"]);

    // wg-quick: serve root, quindi pkexec (richiesta grafica della password).
    public static LinuxCommand WgQuickUp(string confPath) => new("pkexec", ["wg-quick", "up", confPath]);
    public static LinuxCommand WgQuickDown(string confPath) => new("pkexec", ["wg-quick", "down", confPath]);

    /// <summary>
    /// wg-quick: cambia solo l'endpoint del peer del tunnel acceso (UDP ↔ ponte del collegamento via HTTPS), senza spegnerlo:
    /// una sola richiesta della password invece delle due di down e up.
    /// </summary>
    public static LinuxCommand WgSetEndpoint(string peerPublicKey, string endpoint, string tunnel = VpnDefaults.TunnelName) =>
        new("pkexec", ["wg", "set", tunnel, "peer", peerPublicKey, "endpoint", endpoint]);
    public static LinuxCommand LinkStatus(string tunnel = VpnDefaults.TunnelName) => new("ip", ["-o", "link", "show", "dev", tunnel]);

    /// <summary>Ultimo handshake per peer (senza privilegi spesso non leggibile: allora l'esito è «sconosciuto»).</summary>
    public static LinuxCommand LatestHandshakes(string tunnel = VpnDefaults.TunnelName) => new("wg", ["show", tunnel, "latest-handshakes"]);

    /// <summary>
    /// Dall'output di «wg show &lt;if&gt; latest-handshakes» (righe «chiave&lt;TAB&gt;secondi-unix», 0 = mai) ricava il più recente;
    /// 0 se nessun peer ha mai fatto handshake, null se l'output non è leggibile. La chiave non viene mai restituita.
    /// </summary>
    public static long? ParseLatestHandshake(string output)
    {
        long best = 0;
        var any = false;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !long.TryParse(parts[^1], out var ts) || ts < 0)
                return null;
            any = true;
            best = Math.Max(best, ts);
        }
        return any ? best : null;
    }

    /// <summary>True se l'elenco di «nmcli -t -f NAME,TYPE,DEVICE connection show --active» contiene il tunnel WireGuard.</summary>
    public static bool IsActiveInNmcli(string output, string tunnel = VpnDefaults.TunnelName)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = SplitTerse(line);
            if (fields.Count >= 2 && fields[0] == tunnel && fields[1] == "wireguard")
                return true;
        }
        return false;
    }

    // Modo "terse" di nmcli: campi separati da ':' con "\:" e "\\" come escape.
    internal static List<string> SplitTerse(string line)
    {
        var fields = new List<string>();
        var cur = new System.Text.StringBuilder();
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\\' && i + 1 < line.Length)
                cur.Append(line[++i]);
            else if (c == ':')
            {
                fields.Add(cur.ToString());
                cur.Clear();
            }
            else
                cur.Append(c);
        }
        fields.Add(cur.ToString());
        return fields;
    }
}

/// <param name="RelayUnusable">Il collegamento via HTTPS non si può usare con questo profilo (il tunnel non è stato toccato).</param>
/// <param name="RelayNotOpen">Il ponte non ha aperto il WebSocket in tempo: scartato, il tunnel non è stato toccato.</param>
/// <param name="RelayMissing">Il server ha risposto «senza relay» (404, 400, 426): ponte scartato, tunnel non toccato.</param>
/// <param name="NameUnresolved">
/// L'indirizzo del server non si trova (né dalla rete, né con DNS-over-HTTPS, né salvato): il tunnel non è stato toccato.
/// </param>
public sealed record LinuxVpnResult(bool Success, string Message, bool RelayUnusable = false, bool RelayNotOpen = false,
    HttpStatusCode? RelayMissing = null, bool NameUnresolved = false)
{
    /// <summary>Il modo chiesto non si è potuto usare e il tunnel è rimasto com'era.</summary>
    public bool TunnelUntouched => RelayUnusable || RelayNotOpen || RelayMissing is not null || NameUnresolved;
}

/// <summary>
/// Avvia, ferma e interroga la VPN WireGuard su Linux a partire dalla <see cref="WireGuardConfig"/> del Core. Col
/// collegamento via HTTPS (<see cref="LinuxVpnPath.Relay"/>) il ponte UDP↔WebSocket (<see cref="VpnRelayBridge"/>) gira in
/// questo processo e il tunnel ha <c>Endpoint = 127.0.0.1:&lt;porta del ponte&gt;</c>. Il tunnel passa al ponte solo dopo
/// che il ponte ha aperto il WebSocket (al massimo <see cref="BridgeOpenTimeout"/>): un server senza relay o un relay
/// bloccato non lo lasciano mai puntato a un ponte che non porta da nessuna parte. Se l'app si chiude il ponte muore con
/// lei, e al prossimo avvio il supervisore (<see cref="LinuxVpnAutoConnector"/>) trova il tunnel acceso che non risponde e
/// lo sistema.
/// <para>
/// Il nome del server lo risolve questa classe (<see cref="VpnEndpointResolver"/>: rete, DNS-over-HTTPS, IP salvato) e a
/// WireGuard va l'endpoint con l'IP: NetworkManager e wg-quick non lo risolvono più da sé, magari col DNS di un tunnel che
/// non porta niente. Se non si trova nessun indirizzo il tunnel resta com'è (<see cref="LinuxVpnResult.NameUnresolved"/>).
/// </para>
/// </summary>
public sealed class LinuxWireGuard
{
    /// <summary>Il ping al server nel tunnel aspetta al massimo così.</summary>
    public static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Un comando con pkexec (la richiesta della password) aspetta al massimo così: poi si ferma, con tutti i suoi processi,
    /// e la richiesta si chiude. Un dialogo lasciato aperto non tiene fermi il supervisore e il pannello.
    /// </summary>
    public static readonly TimeSpan PkexecTimeout = TimeSpan.FromMinutes(2);

    /// <summary>nmcli, ip e wg aspettano al massimo così.</summary>
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Dopo tanti ping di fila che non si possono fare (niente permessi né comando) si prova la porta TCP del server nel
    /// tunnel (<see cref="ProbePort"/>).
    /// </summary>
    public const int UnknownPingsBeforeProbe = 3;

    /// <summary>
    /// La porta del server di sincronizzazione nella VPN (http://10.66.0.1:8787, vedi server/rdpm-sync/LEGGIMI.md). Basta
    /// una risposta qualsiasi: anche il rifiuto (porta chiusa) arriva dal server attraverso il tunnel.
    /// </summary>
    public const int ProbePort = 8787;

    /// <summary>La prova TCP aspetta al massimo così (il primo SYN si ripete dopo un secondo).</summary>
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Il risultato di un'operazione interrotta dallo spegnimento (<see cref="DisconnectAsync"/>).</summary>
    public const string InterruptedMessage = "Interrotto: la VPN si sta spegnendo.";

    private static readonly TimeSpan PreemptPoll = TimeSpan.FromMilliseconds(100);

    /// <summary>Prima di toccare il tunnel il ponte deve aprire il WebSocket entro questo tempo.</summary>
    public static readonly TimeSpan BridgeOpenTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Tutta la ricerca degli indirizzi di un giro (UDP e relay insieme) al massimo così: anche un'accensione o un controllo
    /// del supervisore che prova più modi non tiene occupato il tunnel, né l'arresto del programma, più di tanto.
    /// </summary>
    public static readonly TimeSpan LookupBudget = VpnEndpointResolver.LookupBudget;

    private static readonly TimeSpan BridgePoll = TimeSpan.FromMilliseconds(100);

    private readonly IProcessRunner _runner;
    private readonly string _confPath;
    private LinuxVpnBackend? _backend;

    private readonly Func<IReadOnlyList<IPAddress>> _localAddresses;
    private readonly Func<IVpnRelayBridge> _newBridge;
    private readonly Func<Uri, CancellationToken, Task<VpnRelayRoute>> _findRoute;
    private readonly Func<IPAddress, TimeSpan, CancellationToken, Task<bool?>> _ping;
    private readonly TimeSpan _bridgeWait;
    private readonly Action<string> _log;
    private readonly IVpnEndpointResolver? _resolver;
    private readonly TimeSpan _lookupBudget;
    private readonly TimeSpan _pkexecTimeout, _commandTimeout;
    private readonly Func<IPAddress, int, TimeSpan, CancellationToken, Task<bool?>> _probe;
    private int _pkexecCount;
    private int _unknownPings;                     // ping di fila che non si sono potuti fare
    private readonly object _holderLock = new();
    private CancellationTokenSource? _holder;      // l'operazione che tiene il semaforo: lo spegnimento la interrompe
    private IVpnRelayBridge? _bridge;
    private volatile VpnResolvedAddress? _inUse;   // nome e indirizzo del server che usa il tunnel acceso da qui
    private readonly Dictionary<string, string> _lastAddressLog = new(StringComparer.OrdinalIgnoreCase); // per nome
    private int _startCount;

    /// <param name="newBridge">Il ponte del collegamento via HTTPS (prove: un finto).</param>
    /// <param name="findRoute">Dove va la connessione del ponte (server o proxy di sistema), per non farla entrare nel tunnel.</param>
    /// <param name="ping">Ping senza root (prove: un finto).</param>
    /// <param name="log">Righe per il registro (predefinito <see cref="AppLog.Default"/>).</param>
    /// <param name="bridgeWait">Quanto aspettare che il ponte apra il WebSocket (predefinito <see cref="BridgeOpenTimeout"/>).</param>
    /// <param name="resolver">
    /// Chi trova l'indirizzo del server (<see cref="LinuxPlatformInit.CreateResolver"/>). Null: il nome va a WireGuard così
    /// com'è e lo risolve lui (solo nelle prove che non riguardano il nome).
    /// </param>
    /// <param name="lookupBudget">Il tempo massimo di tutta la ricerca di un giro (predefinito <see cref="LookupBudget"/>; prove: meno).</param>
    /// <param name="pkexecTimeout">Il tempo massimo di un comando con pkexec (predefinito <see cref="PkexecTimeout"/>; prove: meno).</param>
    /// <param name="commandTimeout">Il tempo massimo degli altri comandi (predefinito <see cref="CommandTimeout"/>; prove: meno).</param>
    /// <param name="probe">
    /// La prova TCP al server nel tunnel (indirizzo, porta, tempo): vero se il server risponde, anche rifiutando; falso se
    /// non arriva niente in tempo; null se non si sa. Predefinita: <see cref="ProbeTcpAsync"/>, ma con un ping finto (prove)
    /// sempre null, così le prove non toccano la rete.
    /// </param>
    public LinuxWireGuard(IProcessRunner? runner = null, string? confPath = null, LinuxVpnBackend? backend = null,
        Func<IReadOnlyList<IPAddress>>? localAddresses = null, Func<IVpnRelayBridge>? newBridge = null,
        Func<Uri, CancellationToken, Task<VpnRelayRoute>>? findRoute = null,
        Func<IPAddress, TimeSpan, CancellationToken, Task<bool?>>? ping = null, Action<string>? log = null, TimeSpan? bridgeWait = null,
        IVpnEndpointResolver? resolver = null, TimeSpan? lookupBudget = null, TimeSpan? pkexecTimeout = null,
        TimeSpan? commandTimeout = null, Func<IPAddress, int, TimeSpan, CancellationToken, Task<bool?>>? probe = null)
    {
        _resolver = resolver;
        _lookupBudget = lookupBudget ?? LookupBudget;
        _pkexecTimeout = pkexecTimeout ?? PkexecTimeout;
        _commandTimeout = commandTimeout ?? CommandTimeout;
        _probe = probe ?? (ping is null ? ProbeTcpAsync : (_, _, _, _) => Task.FromResult<bool?>(null));
        _runner = runner ?? new SystemProcessRunner();
        _confPath = confPath ?? LinuxWireGuardCommands.DefaultConfPath();
        _backend = backend;
        _localAddresses = localAddresses ?? VpnEndpointChoice.LocalAddresses;
        _log = log ?? (line => AppLog.Default?.Info(line));
        _newBridge = newBridge ?? (() => new VpnRelayBridge(line => _log("VPN via HTTPS: " + line)));
        _findRoute = findRoute ?? FindRouteAsync;
        _ping = ping ?? ((address, timeout, ct) => PingAsync(address, timeout, ct));
        _bridgeWait = bridgeWait ?? BridgeOpenTimeout;
    }

    /// <summary>Come passa il tunnel acceso da questa istanza (UDP finché non si accende o non si passa via HTTPS).</summary>
    public LinuxVpnPath CurrentPath { get; private set; } = LinuxVpnPath.Udp;

    /// <summary>
    /// Falso finché questa istanza non ha acceso, cambiato o spento il tunnel: un tunnel trovato acceso all'avvio può essere
    /// ancora sul ponte dell'app di prima, e allora <see cref="CurrentPath"/> è solo un'ipotesi.
    /// </summary>
    public bool PathKnown { get; private set; }

    /// <summary>
    /// Il tunnel acceso da questa istanza passa via HTTPS (punta al ponte su 127.0.0.1): l'endpoint UDP del profilo, LAN o
    /// pubblico, adesso non lo usa.
    /// </summary>
    public bool RelayInUse => PathKnown && CurrentPath == LinuxVpnPath.Relay;

    /// <summary>
    /// Accensioni chieste in questa esecuzione (pannello, sessioni, importazione, VPN automatica): il supervisore riconosce
    /// così un'accensione nuova anche se non l'ha fatta lui. I suoi cambi di modo (<see cref="SwitchAsync"/>) non contano.
    /// </summary>
    public int StartCount => Volatile.Read(ref _startCount);

    /// <summary>
    /// I comandi con pkexec lanciati finora (ognuno chiede la password): il supervisore conta così le richieste che fa lui
    /// (<see cref="LinuxVpnAutoConnector.PasswordPack"/>).
    /// </summary>
    public int PkexecCount => Volatile.Read(ref _pkexecCount);

    /// <summary>Dopo ogni accensione chiesta: l'app ne approfitta per controllare il tunnel ogni 5 s finché risponde.</summary>
    public event Action? Started;

    /// <summary>Col collegamento via HTTPS in uso: la risposta «senza relay» del server (404, 400, 426), se è arrivata.</summary>
    public HttpStatusCode? RelayMissingStatus => CurrentPath == LinuxVpnPath.Relay ? _bridge?.RelayMissingStatus : null;

    public string ConfPath => _confPath;

    /// <summary>NetworkManager se nmcli risponde, altrimenti wg-quick.</summary>
    public async Task<LinuxVpnBackend> GetBackendAsync(CancellationToken ct = default)
    {
        if (_backend is { } known)
            return known;
        var r = await RunAsync(LinuxWireGuardCommands.NmVersion(), ct).ConfigureAwait(false);
        _backend = r.Success ? LinuxVpnBackend.NetworkManager : LinuxVpnBackend.WgQuick;
        return _backend.Value;
    }

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// Un giro di ricerche degli indirizzi: le operazioni che lo ricevono (il supervisore in un controllo) cercano ogni nome una
    /// volta sola, tutti insieme, e in tutto al massimo <see cref="LookupBudget"/>. Le ricerche si fermano con <paramref name="ct"/>.
    /// </summary>
    public LinuxServerLookups NewLookups(CancellationToken ct = default) => new(this, _lookupBudget, ct);

    private LinuxServerLookups Lookups(LinuxServerLookups? given, CancellationToken ct)
        => given is not null && ReferenceEquals(given.Owner, this) ? given : NewLookups(ct);

    /// <summary>Accende la VPN (un solo comando alla volta su questa istanza).</summary>
    public async Task<LinuxVpnResult> ConnectAsync(WireGuardConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        return await GatedAsync(token => ConnectCoreAsync(config, false, NewLookups(token), token), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Accende la VPN solo se è spenta: il controllo è dentro il semaforo, così più richieste insieme
    /// (sessioni, VPN automatica, pannello) non la accendono due volte.
    /// </summary>
    public async Task<LinuxVpnResult> EnsureConnectedAsync(WireGuardConfig config, CancellationToken ct = default,
        LinuxServerLookups? lookups = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        return await GatedAsync(async token =>
        {
            if (await IsConnectedAsync(token).ConfigureAwait(false))
                return new LinuxVpnResult(true, "VPN già connessa.");
            return await ConnectCoreAsync(config, false, Lookups(lookups, token), token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Cambio di «Collegamento» nel pannello con la VPN accesa: la riaccende nel primo modo del profilo (UDP o via HTTPS).
    /// Con NetworkManager la reimporta, con wg-quick cambia solo l'endpoint (una richiesta della password). Conta come
    /// accensione chiesta. Con la VPN spenta non fa niente: vale dalla prossima accensione.
    /// </summary>
    public async Task<LinuxVpnResult> RestartAsync(WireGuardConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        return await GatedAsync(async token =>
        {
            if (!await IsConnectedAsync(token).ConfigureAwait(false))
                return new LinuxVpnResult(true, "VPN spenta: il collegamento scelto vale dalla prossima accensione.");
            return await ConnectCoreAsync(config, true, NewLookups(token), token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Il supervisore cambia il modo del tunnel acceso: NetworkManager lo reimporta (niente password), wg-quick cambia solo
    /// l'endpoint del peer (pkexec: una richiesta della password). Non conta come accensione chiesta.
    /// </summary>
    public async Task<LinuxVpnResult> SwitchAsync(WireGuardConfig config, LinuxVpnPath path, CancellationToken ct = default,
        LinuxServerLookups? lookups = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        return await GatedAsync(async token =>
        {
            if (StoppedByUser)
                return new LinuxVpnResult(false, "VPN spenta dall'utente.");
            var up = await IsConnectedAsync(token).ConfigureAwait(false);
            return await UpAsync(config, path, up, Lookups(lookups, token), token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// wg-quick, tunnel acceso da qui in UDP verso il nome del server, che non risponde: si cerca di nuovo l'indirizzo del
    /// server e, solo se è cambiato, si cambia l'endpoint del peer (pkexec wg set: una richiesta della password). Null se
    /// non c'era niente da fare: stesso indirizzo, nessun indirizzo trovato, endpoint senza nome, NetworkManager (che
    /// risolve il nome a ogni reimportazione) o un tunnel non acceso da qui.
    /// </summary>
    public async Task<LinuxVpnResult?> RefreshEndpointAsync(WireGuardConfig config, CancellationToken ct = default,
        LinuxServerLookups? lookups = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        return await GatedAsync<LinuxVpnResult?>(async token =>
        {
            if (StoppedByUser || _resolver is null || !PathKnown || CurrentPath != LinuxVpnPath.Udp || _inUse is not { } used
                || await GetBackendAsync(token).ConfigureAwait(false) == LinuxVpnBackend.NetworkManager)
                return null;
            var udp = VpnEndpointChoice.Apply(config, VpnEndpointChoice.OnServerLan(config.LanEndpoint, _localAddresses())).Endpoint;
            if (VpnEndpointResolver.NameIn(udp) is not { } name
                || !string.Equals(name.TrimEnd('.'), used.Host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase))
                return null;
            var given = Lookups(lookups, token);
            StartLookups(given, config);
            var found = await WithinBudget(LookupName(given, name, tryNetwork: true), given, null, token).ConfigureAwait(false);
            if (found is null || found.Address.Equals(used.Address) || !await IsConnectedAsync(token).ConfigureAwait(false))
                return null;
            _log($"VPN: il server {name} ha cambiato indirizzo ({used.Address} → {found.Address}): cambio l'endpoint del tunnel "
                 + "(con wg-quick pkexec chiede la password).");
            var endpoint = VpnEndpointResolver.WithAddress(udp, found.Address);
            var set = await RunAsync(LinuxWireGuardCommands.WgSetEndpoint(config.PeerPublicKey, endpoint), token).ConfigureAwait(false);
            if (!set.Success)
                return Fail("Cambio dell'endpoint non riuscito", set);
            _inUse = found;
            LogAddress(found);
            return new LinuxVpnResult(true, "VPN connessa.");
        }, new LinuxVpnResult(false, InterruptedMessage), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// wg-quick: riaccende il tunnel acceso col profilo nuovo (la riconferma ha dato a questo PC un altro indirizzo, che
    /// l'interfaccia prende solo spegnendo e riaccendendo): wg-quick down e up, due richieste della password. Non è uno
    /// spegnimento voluto; l'accensione conta come chiesta. Se lo spegnimento non riesce il tunnel resta com'era.
    /// </summary>
    public async Task<LinuxVpnResult> RecycleAsync(WireGuardConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        return await GatedAsync(async token =>
        {
            if (StoppedByUser || !await IsConnectedAsync(token).ConfigureAwait(false))
                return new LinuxVpnResult(true, "VPN spenta: il profilo nuovo vale dalla prossima accensione.");
            if (await GetBackendAsync(token).ConfigureAwait(false) == LinuxVpnBackend.NetworkManager)
                return new LinuxVpnResult(false, "Con NetworkManager il profilo nuovo si applica senza spegnere la VPN.");
            var wgPath = WgQuickConfPath();
            var down = await RunAsync(LinuxWireGuardCommands.WgQuickDown(wgPath), token).ConfigureAwait(false);
            if (!down.Success && await IsConnectedAsync(token).ConfigureAwait(false))
                return Fail("Spegnimento per il profilo nuovo non riuscito", down);
            TryDelete(wgPath);
            DropBridge();
            return await ConnectCoreAsync(config, false, NewLookups(token), token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Il profilo è cambiato col tunnel acceso (riconferma: il server ha dato a questo PC un altro indirizzo). Con
    /// NetworkManager lo si reimporta con la configurazione nuova nello stesso modo di adesso, UDP o via HTTPS: un
    /// collegamento via HTTPS in uso resta (se il ponte nuovo non si apre, UDP col profilo nuovo, poi ci pensa il
    /// supervisore). Conta come accensione chiesta, così il supervisore lo controlla ogni 5 s finché risponde. Con wg-quick
    /// non fa niente: l'indirizzo dell'interfaccia cambia solo spegnendo e riaccendendo (due richieste della password), e
    /// lo fa il supervisore col suo pacchetto di richieste (<see cref="RecycleAsync"/>). Con la VPN spenta non fa niente: il
    /// profilo nuovo vale dalla prossima accensione.
    /// </summary>
    public async Task<LinuxVpnResult> ReapplyAsync(WireGuardConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        return await GatedAsync(async token =>
        {
            if (StoppedByUser || !await IsConnectedAsync(token).ConfigureAwait(false))
                return new LinuxVpnResult(true, "VPN spenta: il profilo nuovo vale dalla prossima accensione.");
            if (await GetBackendAsync(token).ConfigureAwait(false) != LinuxVpnBackend.NetworkManager)
                return new LinuxVpnResult(false, "Con wg-quick il profilo nuovo vale dalla prossima accensione.");
            var path = PathKnown ? CurrentPath : config.AlwaysRelay ? LinuxVpnPath.Relay : LinuxVpnPath.Udp;
            var lookups = NewLookups(token);
            var r = await UpAsync(config, path, true, lookups, token).ConfigureAwait(false);
            if (r.TunnelUntouched && path == LinuxVpnPath.Relay)
            {
                // Il tunnel di prima ha l'indirizzo vecchio, che il server non accetta più: meglio l'UDP col profilo nuovo.
                _log(r.Message + " Uso WireGuard in UDP.");
                r = await UpAsync(config, LinuxVpnPath.Udp, true, lookups, token).ConfigureAwait(false);
            }
            if (r.Success)
            {
                Interlocked.Increment(ref _startCount);
                Started?.Invoke();
            }
            return r;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Vero dopo uno spegnimento voluto in questa esecuzione: la ricollegazione automatica non deve riaccenderla.</summary>
    public bool StoppedByUser { get; private set; }

    /// <summary>
    /// Accensione chiesta: nel primo modo del profilo (via HTTPS con «sempre via HTTPS», se no UDP). Se per l'UDP non si
    /// trova l'indirizzo del server si prova il collegamento via HTTPS: con un proxy il nome lo risolve il proxy.
    /// </summary>
    private async Task<LinuxVpnResult> ConnectCoreAsync(WireGuardConfig config, bool tunnelUp, LinuxServerLookups lookups,
        CancellationToken ct)
    {
        StoppedByUser = false;
        var first = config.AlwaysRelay ? LinuxVpnPath.Relay : LinuxVpnPath.Udp;
        var r = await UpAsync(config, first, tunnelUp, lookups, ct).ConfigureAwait(false);
        if (r.TunnelUntouched && first == LinuxVpnPath.Relay)
        {
            // «Sempre via HTTPS» ma adesso non si può (profilo, ponte che non si apre, server senza relay): meglio l'UDP che
            // niente. Un tunnel già acceso in UDP resta com'è (con wg-quick sarebbe una richiesta della password per niente).
            _log(r.Message + " Uso WireGuard in UDP.");
            r = tunnelUp && PathKnown && CurrentPath == LinuxVpnPath.Udp
                ? new LinuxVpnResult(true, "VPN connessa.")
                : await UpAsync(config, LinuxVpnPath.Udp, tunnelUp, lookups, ct).ConfigureAwait(false);
        }
        else if (r.NameUnresolved && VpnRelay.AddressFor(config) is not null)
        {
            // Il risultato resta quello dell'UDP se neanche via HTTPS si può e il tunnel non è stato toccato.
            var viaHttps = await UpAsync(config, LinuxVpnPath.Relay, tunnelUp, lookups, ct).ConfigureAwait(false);
            if (viaHttps.Success || !viaHttps.TunnelUntouched)
                r = viaHttps;
        }
        if (r.Success)
        {
            Interlocked.Increment(ref _startCount);
            Started?.Invoke();
        }
        return r;
    }

    /// <summary>
    /// Porta su il tunnel nel modo dato (anche se è già acceso: allora lo cambia). Gli indirizzi li cerca nel giro
    /// <paramref name="lookups"/>: al primo uso partono insieme quello per l'UDP e quello per il relay.
    /// </summary>
    private async Task<LinuxVpnResult> UpAsync(WireGuardConfig config, LinuxVpnPath path, bool tunnelUp, LinuxServerLookups lookups,
        CancellationToken ct)
    {
        var errors = config.Validate();
        if (errors.Count > 0)
            return new LinuxVpnResult(false, string.Join(" ", errors));
        StartLookups(lookups, config);
        var relayAddress = path == LinuxVpnPath.Relay ? VpnRelay.AddressFor(config) : null; // regola 3: dall'endpoint pubblico
        // Nella LAN del server il nome pubblico non risponde (niente hairpin NAT sul router): si usa l'indirizzo LAN.
        config = VpnEndpointChoice.Apply(config, VpnEndpointChoice.OnServerLan(config.LanEndpoint, _localAddresses()));
        var nm = await GetBackendAsync(ct).ConfigureAwait(false) == LinuxVpnBackend.NetworkManager;

        IVpnRelayBridge? bridge = null;
        VpnResolvedAddress? target = null; // nome e indirizzo del server per il tunnel nuovo (da salvare quando risponde)
        if (path == LinuxVpnPath.Relay)
        {
            if (relayAddress is null)
                return new LinuxVpnResult(false, "Collegamento via HTTPS non possibile: l'indirizzo del server non si ricava dal profilo.", true);
            var relay = await WithinBudget(LookupRelay(lookups, relayAddress), lookups, new RelayTarget(VpnRelayRoute.Unknown, null), ct)
                .ConfigureAwait(false);
            var route = relay.Route;
            if (_resolver is not null && route.Proxy is null && relayAddress.HostNameType == UriHostNameType.Dns)
            {
                // Connessione diretta al server: l'IP l'ha dato il DNS del sistema, o DNS-over-HTTPS o l'IP salvato, e il ponte
                // va a quell'IP (col nome del server nel TLS), mai a 0.0.0.0. Con un proxy il nome lo risolve il proxy.
                if (relay.Target is null)
                    return Unresolved(relayAddress.IdnHost);
                target = relay.Target;
                LogAddress(target);
            }
            else if (route.Proxy is null && route.ServerIp is null && relayAddress.HostNameType == UriHostNameType.IPv4)
                return new LinuxVpnResult(false, $"Collegamento via HTTPS non possibile: l'indirizzo del relay {relayAddress.Host} non porta da nessuna parte.", true);
            if (route.OutsideTunnel is { } outside ? VpnRelay.AllowedIpsCover(config.AllowedIPs, outside) : VpnRelay.HasAllTraffic(config.AllowedIPs))
                return new LinuxVpnResult(false, "Collegamento via HTTPS saltato: le reti del profilo (AllowedIPs) comprendono il server "
                    + (route.OutsideTunnel?.ToString() ?? relayAddress.Host) + ", quindi la sua connessione entrerebbe nel tunnel stesso.", true);
            IPEndPoint local;
            try
            {
                bridge = _newBridge();
                local = bridge.Start(relayAddress, route.ServerIp);
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException)
            {
                bridge?.Dispose();
                return new LinuxVpnResult(false, "Ponte del collegamento via HTTPS non avviato: " + ex.Message, RelayNotOpen: true);
            }
            LinuxVpnResult? notReady;
            try
            {
                notReady = await WaitForBridgeAsync(bridge, ct).ConfigureAwait(false);
            }
            catch
            {
                bridge.Dispose();
                throw;
            }
            if (notReady is not null)
            {
                bridge.Dispose(); // il tunnel non si tocca: niente reimportazione e niente password
                return notReady;
            }
            config = config with { Endpoint = local.ToString(), LanEndpoint = "" };
            _log("VPN: collegamento via HTTPS verso " + relayAddress + " (ponte " + local + ")"
                 + (nm ? "." : "; con wg-quick pkexec chiede la password di amministratore."));
        }
        else if (_resolver is not null && VpnEndpointResolver.NameIn(config.Endpoint) is { } name)
        {
            // Il nome si risolve qui, prima di toccare il tunnel: con NetworkManager la reimportazione toglie quello di
            // adesso, e senza un indirizzo è meglio lasciarlo com'è.
            target = await WithinBudget(LookupName(lookups, name, tryNetwork: true), lookups, null, ct).ConfigureAwait(false);
            if (target is null)
                return Unresolved(name);
            LogAddress(target);
            config = config with { Endpoint = VpnEndpointResolver.WithAddress(config.Endpoint, target.Address) };
        }

        LinuxVpnResult r;
        try
        {
            if (nm)
                r = await NmUpAsync(config, ct).ConfigureAwait(false);
            else if (tunnelUp)
            {
                var set = await RunAsync(LinuxWireGuardCommands.WgSetEndpoint(config.PeerPublicKey, config.Endpoint), ct).ConfigureAwait(false);
                r = set.Success ? new LinuxVpnResult(true, "VPN connessa.") : Fail("Cambio dell'endpoint non riuscito", set);
            }
            else
                r = await WgQuickUpAsync(config, ct).ConfigureAwait(false);
        }
        catch
        {
            bridge?.Dispose(); // interrotto (spegnimento, arresto): il ponte nuovo non serve
            throw;
        }

        if (!r.Success)
        {
            bridge?.Dispose();
            if (nm)
                DropBridge(); // NetworkManager ha già tolto il tunnel di prima: il suo ponte non serve più
            return r;
        }
        var old = _bridge;
        _bridge = bridge;
        _inUse = target;
        CurrentPath = path;
        PathKnown = true;
        old?.Dispose();
        return path == LinuxVpnPath.Relay ? r with { Message = "VPN connessa via HTTPS." } : r;
    }

    /// <summary>Nessun indirizzo per il nome del server: il tunnel non si tocca. Una riga nel registro, non a ogni tentativo.</summary>
    private LinuxVpnResult Unresolved(string host)
    {
        var message = $"Non trovo l'indirizzo del server {host}: il DNS non risponde, DNS-over-HTTPS nemmeno e non c'è un IP salvato.";
        LogFor(host, "VPN: " + message);
        return new LinuxVpnResult(false, message, NameUnresolved: true);
    }

    /// <summary>La riga con la fonte dell'indirizzo, solo quando cambia (indirizzo o fonte) per quel nome.</summary>
    private void LogAddress(VpnResolvedAddress found) => LogFor(found.Host, found.LogLine);

    /// <summary>
    /// Al primo uso di un giro partono insieme la ricerca del nome per l'UDP (rete, DNS-over-HTTPS, IP salvato) e quella del
    /// relay (percorso, e senza proxy l'indirizzo del server): il modo che si prova dopo trova la sua già pronta.
    /// </summary>
    private void StartLookups(LinuxServerLookups lookups, WireGuardConfig config)
    {
        if (!lookups.MarkStarted() || _resolver is null)
            return;
        var udp = VpnEndpointChoice.Apply(config, VpnEndpointChoice.OnServerLan(config.LanEndpoint, _localAddresses())).Endpoint;
        if (VpnEndpointResolver.NameIn(udp) is { } name)
            _ = LookupName(lookups, name, tryNetwork: true);
        if (VpnRelay.AddressFor(config) is { } relay)
            _ = LookupRelay(lookups, relay);
    }

    /// <summary>L'indirizzo per un nome, cercato una volta sola nel giro. Non lancia mai (annullato: null).</summary>
    private Task<VpnResolvedAddress?> LookupName(LinuxServerLookups lookups, string host, bool tryNetwork)
        => lookups.Name(host, async () =>
        {
            try
            {
                return await _resolver!.ResolveAsync(host, tryNetwork, lookups.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return null;
            }
        });

    /// <summary>
    /// Il percorso del ponte e l'indirizzo del server del relay, cercati una volta sola nel giro. Un 0.0.0.0 o 127.x dal DNS
    /// del sistema vale come non risolto: senza proxy si chiede l'indirizzo come per l'UDP (lo stesso nome si cerca una volta
    /// sola). Non lancia mai.
    /// </summary>
    private Task<RelayTarget> LookupRelay(LinuxServerLookups lookups, Uri address)
        => lookups.Relay(address, async () =>
        {
            VpnRelayRoute route;
            try
            {
                route = await _findRoute(address, lookups.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                route = VpnRelayRoute.Unknown;
            }
            if (route.Proxy is null && route.ServerIp is { } given && !VpnEndpointResolver.IsUsable(given))
                route = route with { ServerIp = null };
            if (route.Proxy is null && address.HostNameType == UriHostNameType.IPv4 && IPAddress.TryParse(address.Host, out var literal))
                route = route with { ServerIp = VpnEndpointResolver.IsUsable(literal) ? literal : null }; // un IP nel profilo: quello
            if (_resolver is null || route.Proxy is not null || address.HostNameType != UriHostNameType.Dns)
                return new RelayTarget(route, null);
            var name = address.IdnHost;
            if (route.ServerIp is { } fromNetwork)
                return new RelayTarget(route, new VpnResolvedAddress(name, fromNetwork, VpnAddressSource.Network));
            var found = await LookupName(lookups, name, tryNetwork: false).ConfigureAwait(false);
            return new RelayTarget(found is null ? route : route with { ServerIp = found.Address }, found);
        });

    /// <summary>Il risultato di una ricerca, aspettato al massimo per il tempo che resta al giro (poi <paramref name="late"/>).</summary>
    private static async Task<T> WithinBudget<T>(Task<T> lookup, LinuxServerLookups lookups, T late, CancellationToken ct)
    {
        T result;
        try
        {
            result = await lookup.WaitAsync(lookups.Remaining, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            result = late;
        }
        ct.ThrowIfCancellationRequested(); // all'arresto non si va avanti con una ricerca interrotta
        return result;
    }

    private void LogFor(string host, string line)
    {
        host = host.TrimEnd('.');
        if (_lastAddressLog.TryGetValue(host, out var last) && last == line)
            return;
        _lastAddressLog[host] = line;
        _log(line);
    }

    /// <summary>
    /// Il ponte deve avere il WebSocket aperto, senza risposta «senza relay», entro <see cref="BridgeOpenTimeout"/>. Null se
    /// è pronto; altrimenti il motivo (il tunnel non va toccato).
    /// </summary>
    private async Task<LinuxVpnResult?> WaitForBridgeAsync(IVpnRelayBridge bridge, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            if (bridge.RelayMissingStatus is { } missing)
                return new LinuxVpnResult(false, VpnRelay.MissingOnServerLog(missing), RelayMissing: missing);
            if (bridge.Connected)
                return null;
            if (watch.Elapsed >= _bridgeWait)
                return new LinuxVpnResult(false, $"Collegamento via HTTPS non aperto entro {(int)BridgeOpenTimeout.TotalSeconds} s "
                    + "(relay bloccato o server non raggiungibile): il tunnel resta com'è.", RelayNotOpen: true);
            await Task.Delay(BridgePoll, ct).ConfigureAwait(false);
        }
    }

    private async Task<LinuxVpnResult> NmUpAsync(WireGuardConfig config, CancellationToken ct)
    {
        WriteConf(config, _confPath);
        try
        {
            // Si reimporta ogni volta: la configurazione può essere cambiata. Se non esiste, la delete fallisce e va bene.
            await RunAsync(LinuxWireGuardCommands.NmDelete(), ct).ConfigureAwait(false);
            var import = await RunAsync(LinuxWireGuardCommands.NmImport(_confPath), ct).ConfigureAwait(false);
            if (!import.Success)
                return Fail("Importazione in NetworkManager non riuscita", import);
        }
        finally
        {
            TryDelete(_confPath); // NetworkManager ha la sua copia: la chiave privata non resta su disco
        }
        var up = await RunAsync(LinuxWireGuardCommands.NmUp(), ct).ConfigureAwait(false);
        return up.Success ? new LinuxVpnResult(true, "VPN connessa.") : Fail("Connessione non riuscita", up);
    }

    private async Task<LinuxVpnResult> WgQuickUpAsync(WireGuardConfig config, CancellationToken ct)
    {
        var wgPath = WgQuickConfPath();
        WriteConf(config, wgPath);
        var wg = await RunAsync(LinuxWireGuardCommands.WgQuickUp(wgPath), ct).ConfigureAwait(false);
        if (!wg.Success)
            TryDelete(wgPath);
        return wg.Success ? new LinuxVpnResult(true, "VPN connessa.") : Fail("wg-quick up non riuscito", wg);
    }

    private void DropBridge()
    {
        _bridge?.Dispose();
        _bridge = null;
        _inUse = null;
        CurrentPath = LinuxVpnPath.Udp;
        PathKnown = true;
    }

    /// <summary>
    /// Spegne la VPN. Non aspetta un'operazione in corso (per esempio una richiesta della password del supervisore rimasta
    /// aperta): la interrompe. Se il comando non riesce ma il tunnel risulta spento, la VPN è spenta lo stesso.
    /// </summary>
    public async Task<LinuxVpnResult> DisconnectAsync(CancellationToken ct = default)
    {
        Preempt();
        while (!await _gate.WaitAsync(PreemptPoll, ct).ConfigureAwait(false))
            Preempt(); // un'altra operazione è partita nel frattempo
        try
        {
            var nm = await GetBackendAsync(ct).ConfigureAwait(false) == LinuxVpnBackend.NetworkManager;
            var wgPath = WgQuickConfPath();
            var cmd = nm ? LinuxWireGuardCommands.NmDown() : LinuxWireGuardCommands.WgQuickDown(wgPath);
            var r = await RunAsync(cmd, ct).ConfigureAwait(false);
            if (!nm)
                TryDelete(wgPath);
            var off = r.Success || !await IsConnectedAsync(ct).ConfigureAwait(false);
            if (off)
            {
                StoppedByUser = true;
                DropBridge();
            }
            return off ? new LinuxVpnResult(true, "VPN disconnessa.") : Fail("Disconnessione non riuscita", r);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> IsConnectedAsync(CancellationToken ct = default)
    {
        if (await GetBackendAsync(ct).ConfigureAwait(false) == LinuxVpnBackend.NetworkManager)
        {
            var r = await RunAsync(LinuxWireGuardCommands.NmActive(), ct).ConfigureAwait(false);
            return r.Success && LinuxWireGuardCommands.IsActiveInNmcli(r.StdOut);
        }
        return (await RunAsync(LinuxWireGuardCommands.LinkStatus(), ct).ConfigureAwait(false)).Success;
    }

    /// <summary>Secondi Unix dell'ultimo handshake (0 = mai); null se non si riesce a leggerlo (niente permessi, «wg» assente).</summary>
    public async Task<long?> LatestHandshakeAsync(CancellationToken ct = default)
    {
        var r = await RunAsync(LinuxWireGuardCommands.LatestHandshakes(), ct).ConfigureAwait(false);
        return r.Success ? LinuxWireGuardCommands.ParseLatestHandshake(r.StdOut) : null;
    }

    /// <summary>
    /// Vero se il tunnel risponde: un handshake da <paramref name="sinceUtc"/> in poi se «wg show» si legge, altrimenti il
    /// ping a <see cref="VpnDefaults.ServerAddress"/> (al massimo <see cref="PingTimeout"/>, senza root; il server risponde).
    /// Se il ping non si può fare per <see cref="UnknownPingsBeforeProbe"/> volte di fila, la prova TCP alla porta
    /// <see cref="ProbePort"/> dello stesso indirizzo (<see cref="ProbeTcpAsync"/>: rdpm-sync ascolta lì dentro il tunnel).
    /// Null se non si può sapere: le reti del profilo non portano quell'indirizzo nel tunnel (un server diverso), o né il
    /// ping né la prova TCP si possono fare.
    /// <para>
    /// Se risponde, l'indirizzo del server usato dal tunnel acceso da qui è quello buono: si salva per il nome, per quando il
    /// DNS non risponderà (<see cref="IVpnEndpointResolver.Confirm"/>).
    /// </para>
    /// </summary>
    public async Task<bool?> RespondsAsync(WireGuardConfig config, DateTime sinceUtc, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        var responds = await RespondsCoreAsync(config, sinceUtc, ct).ConfigureAwait(false);
        if (responds == true && _inUse is { } used)
            _resolver?.Confirm(used.Host, used.Address);
        return responds;
    }

    private async Task<bool?> RespondsCoreAsync(WireGuardConfig config, DateTime sinceUtc, CancellationToken ct)
    {
        var handshake = await LatestHandshakeAsync(ct).ConfigureAwait(false);
        if (handshake is > 0 && DateTimeOffset.FromUnixTimeSeconds(handshake.Value).UtcDateTime >= sinceUtc)
            return true;
        var server = IPAddress.Parse(VpnDefaults.ServerAddress);
        if (!VpnRelay.AllowedIpsCover(config.AllowedIPs, server))
            return null;
        var ping = await _ping(server, PingTimeout, ct).ConfigureAwait(false);
        if (ping is not null)
        {
            Interlocked.Exchange(ref _unknownPings, 0);
            return ping;
        }
        // Il ping non si può fare: dalla terza volta di fila si prova la porta TCP del server nel tunnel.
        if (Interlocked.Increment(ref _unknownPings) < UnknownPingsBeforeProbe)
            return null;
        return await _probe(server, ProbePort, ProbeTimeout, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// La prova TCP: vero se il server risponde, accettando la connessione o rifiutandola (il rifiuto arriva dal server
    /// attraverso il tunnel: senza tunnel non torna niente); falso se il tempo scade senza risposta; null se è la rete del
    /// PC a dire subito che non si arriva (rete o host irraggiungibile), come per il ping.
    /// </summary>
    internal static async Task<bool?> ProbeTcpAsync(IPAddress address, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var socket = new System.Net.Sockets.Socket(address.AddressFamily, System.Net.Sockets.SocketType.Stream,
            System.Net.Sockets.ProtocolType.Tcp);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), limit.Token).ConfigureAwait(false);
            return true;
        }
        catch (System.Net.Sockets.SocketException ex) when (ex.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionRefused)
        {
            return true;
        }
        catch (System.Net.Sockets.SocketException ex) when (ex.SocketErrorCode == System.Net.Sockets.SocketError.TimedOut)
        {
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (System.Net.Sockets.SocketException)
        {
            return null;
        }
    }

    /// <summary>
    /// Ping senza root: vero se risponde, falso solo se il tempo scade senza risposta. Null («non si sa») se il ping non si
    /// può fare (niente permessi, niente comando ping) o se è la rete del PC a dire subito che non si arriva (rete o host
    /// irraggiungibile e simili): non è il tunnel che non risponde, e il supervisore non deve cambiare niente.
    /// </summary>
    internal static async Task<bool?> PingAsync(IPAddress address, TimeSpan timeout, CancellationToken ct,
        Func<IPAddress, TimeSpan, CancellationToken, Task<IPStatus>>? send = null)
    {
        try
        {
            var status = await (send ?? SendPingAsync)(address, timeout, ct).ConfigureAwait(false);
            return status switch
            {
                IPStatus.Success => true,
                IPStatus.TimedOut => false,
                _ => null,
            };
        }
        catch (Exception ex) when (ex is PingException or InvalidOperationException or System.Net.Sockets.SocketException
                                       or PlatformNotSupportedException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static async Task<IPStatus> SendPingAsync(IPAddress address, TimeSpan timeout, CancellationToken ct)
    {
        using var ping = new Ping();
        return (await ping.SendPingAsync(address, timeout, null, null, ct).ConfigureAwait(false)).Status;
    }

    /// <summary>Il percorso del ponte col proxy predefinito di .NET (su Linux https_proxy/http_proxy), al massimo 5 s di ricerca.</summary>
    private static async Task<VpnRelayRoute> FindRouteAsync(Uri address, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(VpnEndpointResolver.NetworkTimeout);
        return await VpnRelayRoute.FindAsync(address, HttpClient.DefaultProxy, null, limit.Token).ConfigureAwait(false);
    }

    /// <summary>Dove sta il .conf per wg-quick: in $XDG_RUNTIME_DIR (in memoria, solo dell'utente) se c'è, altrimenti il percorso predefinito.</summary>
    private string WgQuickConfPath()
    {
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrEmpty(runtime) || !Path.IsPathRooted(runtime))
            return _confPath;
        return Path.Combine(runtime, "rdpmanager", Path.GetFileName(_confPath));
    }

    /// <summary>Scrive il .conf con permessi 0600 (contiene la chiave privata), anche se il file esisteva già con permessi più larghi.</summary>
    public void WriteConf(WireGuardConfig config) => WriteConf(config, _confPath);

    private static void WriteConf(WireGuardConfig config, string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var fs = new FileStream(path, options);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        using var w = new StreamWriter(fs, new System.Text.UTF8Encoding(false));
        w.Write(LinuxWireGuardCommands.ConfText(config));
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Un comando, al massimo per <see cref="PkexecTimeout"/> con pkexec e <see cref="CommandTimeout"/> per gli altri: poi il
    /// runner lo ferma con tutti i suoi processi (la richiesta della password si chiude) e il risultato è un errore.
    /// </summary>
    private async Task<ProcessResult> RunAsync(LinuxCommand c, CancellationToken ct)
    {
        var pkexec = c.FileName == "pkexec";
        if (pkexec)
            Interlocked.Increment(ref _pkexecCount);
        var limit = pkexec ? _pkexecTimeout : _commandTimeout;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);
        try
        {
            return await _runner.RunAsync(c.FileName, c.Arguments, null, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            var wait = limit.TotalMinutes >= 1 ? $"{limit.TotalMinutes:0.#} minuti" : $"{limit.TotalSeconds:0.#} s";
            var line = pkexec
                ? $"la richiesta della password è rimasta senza risposta per {wait}: l'ho chiusa."
                : $"«{c.FileName}» non ha risposto entro {wait}: l'ho fermato.";
            _log("VPN: " + line);
            return new ProcessResult(124, "", line);
        }
    }

    /// <summary>
    /// Un'operazione alla volta (il semaforo). Lo spegnimento (<see cref="DisconnectAsync"/>) la interrompe: allora il
    /// risultato è <paramref name="interrupted"/>, e un pkexec in corso si chiude con la sua richiesta della password.
    /// </summary>
    private async Task<T> GatedAsync<T>(Func<CancellationToken, Task<T>> op, T interrupted, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        using var mine = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_holderLock)
            _holder = mine;
        try
        {
            return await op(mine.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && mine.IsCancellationRequested)
        {
            _log("VPN: operazione interrotta dallo spegnimento.");
            return interrupted;
        }
        finally
        {
            lock (_holderLock)
                _holder = null;
            _gate.Release();
        }
    }

    private Task<LinuxVpnResult> GatedAsync(Func<CancellationToken, Task<LinuxVpnResult>> op, CancellationToken ct) =>
        GatedAsync(op, new LinuxVpnResult(false, InterruptedMessage), ct);

    /// <summary>Interrompe l'operazione che tiene il semaforo, se c'è.</summary>
    private void Preempt()
    {
        lock (_holderLock)
        {
            try
            {
                _holder?.Cancel();
            }
            catch (AggregateException)
            {
            }
        }
    }

    private static LinuxVpnResult Fail(string what, ProcessResult r)
    {
        var detail = (r.StdErr.Length > 0 ? r.StdErr : r.StdOut).Trim();
        return new LinuxVpnResult(false, detail.Length > 0 ? $"{what}: {detail}" : $"{what} (codice {r.ExitCode}).");
    }
}

/// <summary>Il percorso del ponte e, con una connessione diretta a un nome, l'indirizzo del server trovato (null se nessuno).</summary>
internal sealed record RelayTarget(VpnRelayRoute Route, VpnResolvedAddress? Target);

/// <summary>
/// Le ricerche degli indirizzi del server per un giro (un'accensione, o un controllo del supervisore che prova più modi):
/// partono insieme, ogni nome si cerca una volta sola e tutto il giro ha un solo tempo massimo
/// (<see cref="LinuxWireGuard.LookupBudget"/>). Si crea con <see cref="LinuxWireGuard.NewLookups"/>.
/// </summary>
public sealed class LinuxServerLookups
{
    private readonly Stopwatch _watch = new(); // parte con le ricerche: il controllo del tunnel prima non conta
    private readonly TimeSpan _budget;
    private readonly object _gate = new();
    private readonly Dictionary<string, Task<VpnResolvedAddress?>> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<RelayTarget>> _relays = new(StringComparer.Ordinal);
    private bool _started;

    internal LinuxServerLookups(LinuxWireGuard owner, TimeSpan budget, CancellationToken ct)
    {
        Owner = owner;
        _budget = budget;
        Token = ct;
    }

    internal LinuxWireGuard Owner { get; }

    /// <summary>Ferma le ricerche (l'arresto del programma).</summary>
    internal CancellationToken Token { get; }

    /// <summary>Il tempo che resta al giro (mai negativo).</summary>
    public TimeSpan Remaining => _watch.Elapsed < _budget ? _budget - _watch.Elapsed : TimeSpan.Zero;

    /// <summary>Vero la prima volta sola: le ricerche del giro partono insieme una volta, e da qui conta il tempo.</summary>
    internal bool MarkStarted()
    {
        lock (_gate)
        {
            if (_started)
                return false;
            _started = true;
            _watch.Start();
            return true;
        }
    }

    internal Task<VpnResolvedAddress?> Name(string host, Func<Task<VpnResolvedAddress?>> start)
    {
        var key = host.TrimEnd('.');
        lock (_gate)
        {
            if (!_names.TryGetValue(key, out var lookup))
                _names[key] = lookup = Task.Run(start);
            return lookup;
        }
    }

    internal Task<RelayTarget> Relay(Uri address, Func<Task<RelayTarget>> start)
    {
        var key = address.AbsoluteUri;
        lock (_gate)
        {
            if (!_relays.TryGetValue(key, out var lookup))
                _relays[key] = lookup = Task.Run(start);
            return lookup;
        }
    }
}
