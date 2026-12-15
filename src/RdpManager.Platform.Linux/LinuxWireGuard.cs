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

    /// <summary>Prima di toccare il tunnel il ponte deve aprire il WebSocket entro questo tempo.</summary>
    public static readonly TimeSpan BridgeOpenTimeout = TimeSpan.FromSeconds(5);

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
    public LinuxWireGuard(IProcessRunner? runner = null, string? confPath = null, LinuxVpnBackend? backend = null,
        Func<IReadOnlyList<IPAddress>>? localAddresses = null, Func<IVpnRelayBridge>? newBridge = null,
        Func<Uri, CancellationToken, Task<VpnRelayRoute>>? findRoute = null,
        Func<IPAddress, TimeSpan, CancellationToken, Task<bool?>>? ping = null, Action<string>? log = null, TimeSpan? bridgeWait = null,
        IVpnEndpointResolver? resolver = null)
    {
        _resolver = resolver;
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
        var nm = LinuxWireGuardCommands.NmVersion();
        var r = await _runner.RunAsync(nm.FileName, nm.Arguments, null, ct).ConfigureAwait(false);
        _backend = r.Success ? LinuxVpnBackend.NetworkManager : LinuxVpnBackend.WgQuick;
        return _backend.Value;
    }

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Accende la VPN (un solo comando alla volta su questa istanza).</summary>
    public async Task<LinuxVpnResult> ConnectAsync(WireGuardConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ConnectCoreAsync(config, false, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Accende la VPN solo se è spenta: il controllo è dentro il semaforo, così più richieste insieme
    /// (sessioni, VPN automatica, pannello) non la accendono due volte.
    /// </summary>
    public async Task<LinuxVpnResult> EnsureConnectedAsync(WireGuardConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (await IsConnectedAsync(ct).ConfigureAwait(false))
                return new LinuxVpnResult(true, "VPN già connessa.");
            return await ConnectCoreAsync(config, false, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Cambio di «Collegamento» nel pannello con la VPN accesa: la riaccende nel primo modo del profilo (UDP o via HTTPS).
    /// Con NetworkManager la reimporta, con wg-quick cambia solo l'endpoint (una richiesta della password). Conta come
    /// accensione chiesta. Con la VPN spenta non fa niente: vale dalla prossima accensione.
    /// </summary>
    public async Task<LinuxVpnResult> RestartAsync(WireGuardConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await IsConnectedAsync(ct).ConfigureAwait(false))
                return new LinuxVpnResult(true, "VPN spenta: il collegamento scelto vale dalla prossima accensione.");
            return await ConnectCoreAsync(config, true, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Il supervisore cambia il modo del tunnel acceso: NetworkManager lo reimporta (niente password), wg-quick cambia solo
    /// l'endpoint del peer (pkexec: una richiesta della password). Non conta come accensione chiesta.
    /// </summary>
    public async Task<LinuxVpnResult> SwitchAsync(WireGuardConfig config, LinuxVpnPath path, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (StoppedByUser)
                return new LinuxVpnResult(false, "VPN spenta dall'utente.");
            var up = await IsConnectedAsync(ct).ConfigureAwait(false);
            return await UpAsync(config, path, up, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Il profilo è cambiato col tunnel acceso (riconferma: il server ha dato a questo PC un altro indirizzo). Con
    /// NetworkManager lo si reimporta con la configurazione nuova nello stesso modo di adesso, UDP o via HTTPS: un
    /// collegamento via HTTPS in uso resta (se il ponte nuovo non si apre, UDP col profilo nuovo, poi ci pensa il
    /// supervisore). Conta come accensione chiesta, così il supervisore lo controlla ogni 5 s finché risponde. Con wg-quick
    /// non fa niente: l'indirizzo dell'interfaccia cambia solo spegnendo e riaccendendo (due richieste della password), e
    /// lo decide l'utente. Con la VPN spenta non fa niente: il profilo nuovo vale dalla prossima accensione.
    /// </summary>
    public async Task<LinuxVpnResult> ReapplyAsync(WireGuardConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (StoppedByUser || !await IsConnectedAsync(ct).ConfigureAwait(false))
                return new LinuxVpnResult(true, "VPN spenta: il profilo nuovo vale dalla prossima accensione.");
            if (await GetBackendAsync(ct).ConfigureAwait(false) != LinuxVpnBackend.NetworkManager)
                return new LinuxVpnResult(false, "Con wg-quick il profilo nuovo vale dalla prossima accensione.");
            var path = PathKnown ? CurrentPath : config.AlwaysRelay ? LinuxVpnPath.Relay : LinuxVpnPath.Udp;
            var r = await UpAsync(config, path, true, ct).ConfigureAwait(false);
            if (r.TunnelUntouched && path == LinuxVpnPath.Relay)
            {
                // Il tunnel di prima ha l'indirizzo vecchio, che il server non accetta più: meglio l'UDP col profilo nuovo.
                _log(r.Message + " Uso WireGuard in UDP.");
                r = await UpAsync(config, LinuxVpnPath.Udp, true, ct).ConfigureAwait(false);
            }
            if (r.Success)
            {
                Interlocked.Increment(ref _startCount);
                Started?.Invoke();
            }
            return r;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Vero dopo uno spegnimento voluto in questa esecuzione: la ricollegazione automatica non deve riaccenderla.</summary>
    public bool StoppedByUser { get; private set; }

    /// <summary>
    /// Accensione chiesta: nel primo modo del profilo (via HTTPS con «sempre via HTTPS», se no UDP). Se per l'UDP non si
    /// trova l'indirizzo del server si prova il collegamento via HTTPS: con un proxy il nome lo risolve il proxy.
    /// </summary>
    private async Task<LinuxVpnResult> ConnectCoreAsync(WireGuardConfig config, bool tunnelUp, CancellationToken ct)
    {
        StoppedByUser = false;
        var first = config.AlwaysRelay ? LinuxVpnPath.Relay : LinuxVpnPath.Udp;
        var r = await UpAsync(config, first, tunnelUp, ct).ConfigureAwait(false);
        if (r.TunnelUntouched && first == LinuxVpnPath.Relay)
        {
            // «Sempre via HTTPS» ma adesso non si può (profilo, ponte che non si apre, server senza relay): meglio l'UDP che
            // niente. Un tunnel già acceso in UDP resta com'è (con wg-quick sarebbe una richiesta della password per niente).
            _log(r.Message + " Uso WireGuard in UDP.");
            r = tunnelUp && PathKnown && CurrentPath == LinuxVpnPath.Udp
                ? new LinuxVpnResult(true, "VPN connessa.")
                : await UpAsync(config, LinuxVpnPath.Udp, tunnelUp, ct).ConfigureAwait(false);
        }
        else if (r.NameUnresolved && VpnRelay.AddressFor(config) is not null)
        {
            // Il risultato resta quello dell'UDP se neanche via HTTPS si può e il tunnel non è stato toccato.
            var viaHttps = await UpAsync(config, LinuxVpnPath.Relay, tunnelUp, ct).ConfigureAwait(false);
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

    /// <summary>Porta su il tunnel nel modo dato (anche se è già acceso: allora lo cambia).</summary>
    private async Task<LinuxVpnResult> UpAsync(WireGuardConfig config, LinuxVpnPath path, bool tunnelUp, CancellationToken ct)
    {
        var errors = config.Validate();
        if (errors.Count > 0)
            return new LinuxVpnResult(false, string.Join(" ", errors));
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
            var route = await _findRoute(relayAddress, ct).ConfigureAwait(false);
            if (_resolver is not null && route.Proxy is null && relayAddress.HostNameType == UriHostNameType.Dns)
            {
                // Connessione diretta al server: se il DNS del sistema non ha dato l'indirizzo, DNS-over-HTTPS o l'IP salvato,
                // e il ponte va a quell'IP (col nome del server nel TLS). Con un proxy il nome lo risolve il proxy.
                var name = relayAddress.IdnHost;
                target = route.ServerIp is { } fromNetwork && VpnEndpointResolver.IsUsable(fromNetwork)
                    ? new VpnResolvedAddress(name, fromNetwork, VpnAddressSource.Network)
                    : await _resolver.ResolveAsync(name, tryNetwork: false, ct).ConfigureAwait(false);
                if (target is null)
                    return Unresolved(name);
                LogAddress(target);
                route = route with { ServerIp = target.Address };
            }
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
            target = await _resolver.ResolveAsync(name, tryNetwork: true, ct).ConfigureAwait(false);
            if (target is null)
                return Unresolved(name);
            LogAddress(target);
            config = config with { Endpoint = VpnEndpointResolver.WithAddress(config.Endpoint, target.Address) };
        }

        LinuxVpnResult r;
        if (nm)
            r = await NmUpAsync(config, ct).ConfigureAwait(false);
        else if (tunnelUp)
        {
            var set = await RunAsync(LinuxWireGuardCommands.WgSetEndpoint(config.PeerPublicKey, config.Endpoint), ct).ConfigureAwait(false);
            r = set.Success ? new LinuxVpnResult(true, "VPN connessa.") : Fail("Cambio dell'endpoint non riuscito", set);
        }
        else
            r = await WgQuickUpAsync(config, ct).ConfigureAwait(false);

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

    public async Task<LinuxVpnResult> DisconnectAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var nm = await GetBackendAsync(ct).ConfigureAwait(false) == LinuxVpnBackend.NetworkManager;
            var wgPath = WgQuickConfPath();
            var cmd = nm ? LinuxWireGuardCommands.NmDown() : LinuxWireGuardCommands.WgQuickDown(wgPath);
            var r = await RunAsync(cmd, ct).ConfigureAwait(false);
            if (!nm)
                TryDelete(wgPath);
            if (r.Success)
            {
                StoppedByUser = true;
                DropBridge();
            }
            return r.Success ? new LinuxVpnResult(true, "VPN disconnessa.") : Fail("Disconnessione non riuscita", r);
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
    /// Null se non si può sapere: le reti del profilo non portano quell'indirizzo nel tunnel (un server diverso), o il ping
    /// non si può fare (<see cref="PingAsync"/>).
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
        return await _ping(server, PingTimeout, ct).ConfigureAwait(false);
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
        limit.CancelAfter(TimeSpan.FromSeconds(5));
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

    private Task<ProcessResult> RunAsync(LinuxCommand c, CancellationToken ct) => _runner.RunAsync(c.FileName, c.Arguments, null, ct);

    private static LinuxVpnResult Fail(string what, ProcessResult r)
    {
        var detail = (r.StdErr.Length > 0 ? r.StdErr : r.StdOut).Trim();
        return new LinuxVpnResult(false, detail.Length > 0 ? $"{what}: {detail}" : $"{what} (codice {r.ExitCode}).");
    }
}
