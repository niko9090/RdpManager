using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using RdpManager.Core;
using RdpManager.Linux.Features;
using RdpManager.Platform.Linux;

namespace RdpManager.Linux.Tests;

/// <summary>
/// Il ponte del collegamento via HTTPS, finto: dà una porta su 127.0.0.1 e ricorda cosa gli si è chiesto. Il WebSocket è
/// aperto quando lo dice <see cref="IsOpen"/> (di solito subito).
/// </summary>
internal sealed class FakeRelayBridge(int port) : IVpnRelayBridge
{
    public Uri? Address { get; private set; }
    public IPAddress? ServerIp { get; private set; }
    public bool Disposed { get; private set; }
    public HttpStatusCode? RelayMissingStatus { get; set; }
    public Func<bool> IsOpen { get; set; } = () => true;
    public bool Connected => IsOpen();

    public IPEndPoint Start(Uri address, IPAddress? serverIp)
    {
        Address = address;
        ServerIp = serverIp;
        return new IPEndPoint(IPAddress.Loopback, port);
    }

    public void Dispose() => Disposed = true;
}

/// <summary>
/// Un PC Linux finto per la VPN: nmcli o wg-quick (con pkexec) che ricordano l'endpoint di ogni accensione, il ping al
/// server nel tunnel che risponde solo con gli endpoint che «passano» (<see cref="Works"/>), un orologio e la rete locale.
/// «wg show» senza root non si legge, come di solito.
/// </summary>
internal sealed class FakeLinuxVpnWorld
{
    public const string Udp = "vpn.example.org:51820";
    public static readonly DateTime Start = new(2026, 12, 9, 8, 0, 0, DateTimeKind.Utc);
    private static readonly ProcessResult Ok = new(0, "", "");

    public DateTime Now = Start;
    public bool Active;
    public string? Endpoint;
    public Func<string?, bool> Works = _ => true;
    public HttpStatusCode? NextBridgeMissing;
    public bool BridgesOpen = true;                      // falso: il WebSocket non si apre (relay bloccato o server spento)
    public int BridgeOpensAfterChecks;                   // il WebSocket si apre dopo tanti controlli
    public List<string> Endpoints { get; } = [];
    public List<string> Addresses { get; } = [];         // l'Address del .conf di ogni importazione e di ogni wg-quick up
    public List<FakeRelayBridge> Bridges { get; } = [];
    public List<DateTime> BridgeTimes { get; } = [];     // quando è stato creato ogni ponte
    public List<string> Log { get; } = [];
    public LinuxLocalNetwork Network = new([IPAddress.Parse("192.168.10.50")], [IPAddress.Parse("192.168.10.1")]);
    public RecordingRunner Runner { get; }
    public LinuxWireGuard Vpn { get; }
    public int Pings;
    public VpnRelayRoute Route = new(IPAddress.Parse("198.51.100.7")); // dove va il ponte (il DNS del sistema ha risposto)
    public bool UpFails;                                 // «nmcli connection up» e «pkexec wg-quick up» non riescono (password annullata)
    public List<DateTime> UpTimes { get; } = [];         // quando si è provato ad accendere il tunnel
    public Func<bool?>? Ping;                            // se c'è, il ping al server nel tunnel risponde così

    /// <param name="bridgeWait">Quanto aspettare che il ponte si apra (di solito niente: il finto risponde subito).</param>
    /// <param name="resolver">Chi trova l'indirizzo del server; null = il nome va a WireGuard così com'è.</param>
    /// <param name="lookupBudget">Il tempo massimo delle ricerche di un giro (predefinito quello vero, 7 s).</param>
    public FakeLinuxVpnWorld(LinuxVpnBackend backend = LinuxVpnBackend.NetworkManager, TimeSpan? bridgeWait = null,
        IVpnEndpointResolver? resolver = null, TimeSpan? lookupBudget = null)
    {
        // Nella cartella delle prove, tolta a fine esecuzione: con wg-quick il .conf resta finché il tunnel è acceso.
        var conf = Path.Combine(AppPaths.TestRoot!, "via-https", Guid.NewGuid().ToString("N") + ".conf");
        Runner = new RecordingRunner((file, args) =>
        {
            if (file == "nmcli")
            {
                if (args.Contains("import"))
                {
                    Endpoints.Add(Endpoint = EndpointIn(File.ReadAllText(args[^1])));
                    Addresses.Add(AddressIn(File.ReadAllText(args[^1])));
                }
                else if (args.Contains("delete") || args.Contains("down"))
                    Active = false;
                else if (args.Contains("up"))
                {
                    UpTimes.Add(Now);
                    if (UpFails)
                        return new ProcessResult(4, "", "Errore: attivazione della connessione non riuscita.");
                    Active = true;
                }
                else if (args.Contains("--active"))
                    return new ProcessResult(0, Active ? "RdpManager:wireguard:RdpManager\n" : "", "");
                return Ok;
            }
            if (file == "pkexec")
            {
                if (args[0] == "wg-quick" && args[1] == "up")
                {
                    UpTimes.Add(Now);
                    if (UpFails)
                        return new ProcessResult(126, "", "Richiesta della password annullata.");
                    Endpoints.Add(Endpoint = EndpointIn(File.ReadAllText(args[2])));
                    Addresses.Add(AddressIn(File.ReadAllText(args[2])));
                    Active = true;
                }
                else if (args[0] == "wg-quick" && args[1] == "down")
                    Active = false;
                else if (args[0] == "wg" && args[1] == "set")
                    Endpoints.Add(Endpoint = args[^1]);
                return Ok;
            }
            if (file == "ip")
                return new ProcessResult(Active ? 0 : 1, "", "");
            if (file == "wg")
                return new ProcessResult(1, "", "Unable to access interface: Operation not permitted");
            return Ok;
        });
        Vpn = new LinuxWireGuard(Runner, conf, backend, () => [IPAddress.Parse("10.0.0.5")],
            newBridge: () =>
            {
                var missing = NextBridgeMissing;
                var checks = 0;
                var bridge = new FakeRelayBridge(40000 + Bridges.Count)
                {
                    RelayMissingStatus = missing,
                    IsOpen = () => ++checks > BridgeOpensAfterChecks && BridgesOpen && missing is null,
                };
                Bridges.Add(bridge);
                BridgeTimes.Add(Now);
                return bridge;
            },
            findRoute: (_, _) => Task.FromResult(Route),
            ping: (_, _, _) =>
            {
                Pings++;
                return Task.FromResult(Ping is { } given ? given() : Active && Works(Endpoint));
            },
            log: Log.Add, bridgeWait: bridgeWait ?? TimeSpan.Zero, resolver: resolver, lookupBudget: lookupBudget);
    }

    private static string EndpointIn(string conf) =>
        conf.Split('\n').First(l => l.StartsWith("Endpoint = ", StringComparison.Ordinal))["Endpoint = ".Length..].Trim();

    private static string AddressIn(string conf) =>
        conf.Split('\n').First(l => l.StartsWith("Address = ", StringComparison.Ordinal))["Address = ".Length..].Trim();

    public static VpnProfile Profile(bool alwaysHttps = false, string allowedIps = "10.66.0.0/24", string address = "10.66.0.2/32")
    {
        var p = new VpnProfile
        {
            Address = address, Endpoint = Udp, AllowedIPs = allowedIps, SempreViaHttps = alwaysHttps,
            ServerPublicKey = WireGuardKeys.Generate().Item2,
        };
        p.GenerateKeys();
        return p;
    }

    public LinuxVpnAutoConnector Auto(VpnProfile profile) =>
        new(Vpn, () => profile, () => true, () => Now, () => Network, Log.Add);

    /// <summary>Fa girare il supervisore come il timer dell'app (ogni <see cref="LinuxVpnAutoConnector.NextCheck"/>) fino al secondo dato.</summary>
    public async Task<List<string>> RunUntilAsync(LinuxVpnAutoConnector auto, double secondsFromStart)
    {
        var notices = new List<string>();
        while (Now <= Start.AddSeconds(secondsFromStart))
        {
            if (await auto.TickAsync() is { Length: > 0 } notice)
                notices.Add(notice);
            Now += auto.NextCheck;
        }
        return notices;
    }

    public static bool IsRelay(string? endpoint) => endpoint is not null && endpoint.StartsWith("127.0.0.1:", StringComparison.Ordinal);

    /// <summary>Vero dal secondo dato in poi (per cambiare il mondo a metà di <see cref="RunUntilAsync"/>).</summary>
    public bool After(double secondsFromStart) => Now >= Start.AddSeconds(secondsFromStart);

    public int Pkexec => Runner.Calls.Count(c => c.StartsWith("pkexec", StringComparison.Ordinal));
}

public class ViaHttpsLinuxWireGuardTests
{
    private static WireGuardConfig Config(string allowedIps = "10.66.0.0/24") => FakeLinuxVpnWorld.Profile(allowedIps: allowedIps).ToConfig();

    [Fact]
    public void ConfPerWgQuickENetworkManager_SenzaRelay_EComandoPerCambiareSoloLEndpoint()
    {
        var cfg = Config() with { Relay = "wss://sync.example.com/v1/vpn/relay", AlwaysRelay = true };
        var text = LinuxWireGuardCommands.ConfText(cfg);
        Assert.DoesNotContain("Relay", text);
        Assert.Contains("Endpoint = " + FakeLinuxVpnWorld.Udp, text);
        Assert.Equal("pkexec wg set RdpManager peer CHIAVE endpoint 127.0.0.1:40000",
            LinuxWireGuardCommands.WgSetEndpoint("CHIAVE", "127.0.0.1:40000").ToString());
    }

    [Fact]
    public async Task SempreViaHttps_SiAccendeSubitoColPonte_ESpegnendoIlPonteSiChiude()
    {
        var w = new FakeLinuxVpnWorld();
        var cfg = FakeLinuxVpnWorld.Profile(alwaysHttps: true).ToConfig();
        var r = await w.Vpn.ConnectAsync(cfg);
        Assert.True(r.Success);
        Assert.Contains("via HTTPS", r.Message);
        Assert.Equal(["127.0.0.1:40000"], w.Endpoints);
        Assert.Equal(LinuxVpnPath.Relay, w.Vpn.CurrentPath);
        Assert.Equal(1, w.Vpn.StartCount);
        var bridge = Assert.Single(w.Bridges);
        Assert.Equal(new Uri("wss://vpn.example.org:8443/v1/vpn/relay"), bridge.Address);
        Assert.Equal(IPAddress.Parse("198.51.100.7"), bridge.ServerIp);
        Assert.Contains(w.Log, l => l.Contains("via HTTPS") && l.Contains("127.0.0.1:40000"));

        Assert.True((await w.Vpn.DisconnectAsync()).Success);
        Assert.True(bridge.Disposed);
        Assert.Equal(LinuxVpnPath.Udp, w.Vpn.CurrentPath);
    }

    [Fact]
    public async Task Risponde_HandshakeLeggibilePrimaDelPing_PoiPing_SenzaReteDelServerNonSiSa()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var handshake = "";
        var pings = 0;
        var runner = new RecordingRunner((file, _) => file == "wg"
            ? (handshake.Length > 0 ? new ProcessResult(0, "chiave\t" + handshake + "\n", "") : new ProcessResult(1, "", "permesso negato"))
            : new ProcessResult(0, "", ""));
        var vpn = new LinuxWireGuard(runner, Path.Combine(AppPaths.TestRoot!, "risponde.conf"), LinuxVpnBackend.NetworkManager,
            ping: (ip, timeout, _) =>
            {
                Assert.Equal(IPAddress.Parse(VpnDefaults.ServerAddress), ip);
                Assert.Equal(TimeSpan.FromSeconds(2), timeout);
                pings++;
                return Task.FromResult<bool?>(false);
            });
        var since = DateTime.UtcNow.AddSeconds(-30);

        handshake = now.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(await vpn.RespondsAsync(Config(), since));
        Assert.Equal(0, pings);                          // con «wg show» leggibile e un handshake nuovo il ping non serve

        handshake = (now - 600).ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.False(await vpn.RespondsAsync(Config(), since));
        Assert.Equal(1, pings);                          // handshake vecchio: decide il ping

        handshake = "";
        Assert.False(await vpn.RespondsAsync(Config(), since));
        Assert.Equal(2, pings);                          // senza root «wg show» non si legge: ping

        Assert.Null(await vpn.RespondsAsync(Config("192.168.50.0/24"), since));
        Assert.Equal(2, pings);                          // 10.66.0.1 non passa dal tunnel: non si può sapere, niente ping
    }

    [Fact]
    public async Task Risponde_PingCheNonSiPuoFare_NonSiSa()
    {
        var runner = new RecordingRunner((file, _) => file == "wg" ? new ProcessResult(1, "", "permesso negato") : new ProcessResult(0, "", ""));
        var vpn = new LinuxWireGuard(runner, Path.Combine(AppPaths.TestRoot!, "risponde-null.conf"), LinuxVpnBackend.NetworkManager,
            ping: (_, _, _) => Task.FromResult<bool?>(null));
        Assert.Null(await vpn.RespondsAsync(Config(), DateTime.UtcNow.AddSeconds(-30)));
    }

    [Theory]
    [InlineData(IPStatus.Success, true)]
    [InlineData(IPStatus.TimedOut, false)]
    [InlineData(IPStatus.DestinationNetworkUnreachable, null)]
    [InlineData(IPStatus.DestinationHostUnreachable, null)]
    [InlineData(IPStatus.DestinationUnreachable, null)]
    [InlineData(IPStatus.TtlExpired, null)]
    [InlineData(IPStatus.Unknown, null)]
    public async Task Ping_SoloLaRispostaMancataDiceNonRisponde_GliErroriLocaliNonSiSa(IPStatus status, bool? expected)
    {
        Assert.Equal(expected, await LinuxWireGuard.PingAsync(IPAddress.Loopback, TimeSpan.FromSeconds(2), default,
            (_, _, _) => Task.FromResult(status)));
    }

    [Fact]
    public async Task Ping_CheNonSiPuoFare_NonSiSa()
    {
        foreach (var error in new Exception[]
                 {
                     new PingException("niente socket"), new PlatformNotSupportedException(), new Win32Exception(13),
                     new InvalidOperationException(), new System.Net.Sockets.SocketException(13),
                 })
            Assert.Null(await LinuxWireGuard.PingAsync(IPAddress.Loopback, TimeSpan.FromSeconds(2), default, (_, _, _) => throw error));
    }

    [Theory]
    [InlineData(LinuxVpnBackend.NetworkManager)]
    [InlineData(LinuxVpnBackend.WgQuick)]
    public async Task PonteCheNonSiApre_IlTunnelNonSiTocca_NienteReimportNePassword(LinuxVpnBackend backend)
    {
        var w = new FakeLinuxVpnWorld(backend) { BridgesOpen = false };
        var cfg = FakeLinuxVpnWorld.Profile().ToConfig();
        Assert.True((await w.Vpn.ConnectAsync(cfg)).Success);
        var calls = w.Runner.Calls.Count;

        var r = await w.Vpn.SwitchAsync(cfg, LinuxVpnPath.Relay);
        Assert.False(r.Success);
        Assert.True(r.RelayNotOpen);
        Assert.Null(r.RelayMissing);
        Assert.Contains("5 s", r.Message);
        Assert.Equal([FakeLinuxVpnWorld.Udp], w.Endpoints);
        Assert.DoesNotContain(w.Runner.Calls.Skip(calls), c => c.StartsWith("pkexec") || c.Contains("import") || c.Contains("delete"));
        Assert.True(Assert.Single(w.Bridges).Disposed);
        Assert.Equal(LinuxVpnPath.Udp, w.Vpn.CurrentPath);
        Assert.True(w.Active);
        Assert.DoesNotContain(w.Log, l => l.Contains("ponte 127.0.0.1"));
    }

    [Theory]
    [InlineData(LinuxVpnBackend.NetworkManager)]
    [InlineData(LinuxVpnBackend.WgQuick)]
    public async Task ServerSenzaRelay_SiSaPrimaDiToccareIlTunnel(LinuxVpnBackend backend)
    {
        var w = new FakeLinuxVpnWorld(backend) { NextBridgeMissing = HttpStatusCode.NotFound };
        var cfg = FakeLinuxVpnWorld.Profile().ToConfig();
        await w.Vpn.ConnectAsync(cfg);
        var calls = w.Runner.Calls.Count;

        var r = await w.Vpn.SwitchAsync(cfg, LinuxVpnPath.Relay);
        Assert.False(r.Success);
        Assert.Equal(HttpStatusCode.NotFound, r.RelayMissing);
        Assert.Contains("HTTP 404", r.Message);
        Assert.Equal([FakeLinuxVpnWorld.Udp], w.Endpoints);
        Assert.DoesNotContain(w.Runner.Calls.Skip(calls), c => c.StartsWith("pkexec") || c.Contains("import"));
        Assert.True(Assert.Single(w.Bridges).Disposed);
    }

    [Fact]
    public async Task SempreViaHttps_PonteCheNonSiApre_SiAccendeInUdp()
    {
        var w = new FakeLinuxVpnWorld(LinuxVpnBackend.WgQuick) { BridgesOpen = false };
        var r = await w.Vpn.ConnectAsync(FakeLinuxVpnWorld.Profile(alwaysHttps: true).ToConfig());
        Assert.True(r.Success);
        Assert.Equal([FakeLinuxVpnWorld.Udp], w.Endpoints);
        Assert.Equal(1, w.Pkexec);
        Assert.Contains(w.Log, l => l.Contains("non aperto") && l.Contains("UDP"));
    }

    [Fact]
    public async Task Ponte_SiAspettaCheSiApra_AlMassimoCinqueSecondi()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), LinuxWireGuard.BridgeOpenTimeout);
        var w = new FakeLinuxVpnWorld(LinuxVpnBackend.NetworkManager, LinuxWireGuard.BridgeOpenTimeout) { BridgeOpensAfterChecks = 3 };
        var cfg = FakeLinuxVpnWorld.Profile().ToConfig();
        await w.Vpn.ConnectAsync(cfg);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.True((await w.Vpn.SwitchAsync(cfg, LinuxVpnPath.Relay)).Success);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4));
        Assert.Equal([FakeLinuxVpnWorld.Udp, "127.0.0.1:40000"], w.Endpoints);

        var slow = new FakeLinuxVpnWorld(LinuxVpnBackend.NetworkManager, TimeSpan.FromMilliseconds(300)) { BridgesOpen = false };
        await slow.Vpn.ConnectAsync(cfg);
        watch.Restart();
        Assert.True((await slow.Vpn.SwitchAsync(cfg, LinuxVpnPath.Relay)).RelayNotOpen);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(250));   // ha aspettato prima di rinunciare
        Assert.Equal([FakeLinuxVpnWorld.Udp], slow.Endpoints);
    }

    [Fact]
    public void ReteLocale_StessoContenutoInAltroOrdine_EUguale()
    {
        var a = new LinuxLocalNetwork([IPAddress.Parse("192.168.10.50"), IPAddress.Parse("172.20.10.3")],
            [IPAddress.Parse("192.168.10.1"), IPAddress.Parse("172.20.10.1")]);
        var b = new LinuxLocalNetwork([IPAddress.Parse("172.20.10.3"), IPAddress.Parse("192.168.10.50")],
            [IPAddress.Parse("172.20.10.1"), IPAddress.Parse("192.168.10.1")]);
        Assert.True(a.SameAs(b));
        Assert.False(a.SameAs(new LinuxLocalNetwork([IPAddress.Parse("192.168.10.50")], [IPAddress.Parse("192.168.10.1")])));
        Assert.True(LinuxLocalNetwork.None.SameAs(new LinuxLocalNetwork([], [])));
    }

    [Fact]
    public void CambioDiRete_NessunIndirizzoENessunGatewayInComune()
    {
        LinuxLocalNetwork Net(string address, string gateway) => new([IPAddress.Parse(address)], [IPAddress.Parse(gateway)]);
        var casa = Net("192.168.10.50", "192.168.10.1");
        Assert.True(LinuxLocalNetwork.IsChange(casa, Net("10.20.0.7", "10.20.0.1")));
        Assert.False(LinuxLocalNetwork.IsChange(casa, Net("192.168.10.77", "192.168.10.1")));      // stesso gateway
        Assert.False(LinuxLocalNetwork.IsChange(casa, Net("192.168.10.50", "192.168.10.254")));    // stesso indirizzo
        var doppia = new LinuxLocalNetwork([IPAddress.Parse("192.168.10.50"), IPAddress.Parse("172.20.10.3")],
            [IPAddress.Parse("192.168.10.1"), IPAddress.Parse("172.20.10.1")]);
        Assert.False(LinuxLocalNetwork.IsChange(casa, doppia));                                  // una scheda in più non conta
        Assert.False(LinuxLocalNetwork.IsChange(casa, LinuxLocalNetwork.None));                  // senza rete non si riparte
        Assert.True(LinuxLocalNetwork.IsChange(LinuxLocalNetwork.None, casa));
    }
}

public class ViaHttpsLinuxSupervisoreTests
{
    [Fact]
    public async Task Nm_UdpNonRisponde_DopoVentiSecondiPassaAlRelay_CinqueSecondiFinchéRisponde_PoiSessanta()
    {
        var w = new FakeLinuxVpnWorld { Works = FakeLinuxVpnWorld.IsRelay };
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());
        Assert.Equal("VPN collegata.", await auto.TickAsync());
        Assert.Equal([FakeLinuxVpnWorld.Udp], w.Endpoints);
        Assert.Equal(LinuxVpnAutoConnector.FastCheck, auto.NextCheck);
        w.Now += auto.NextCheck;

        Assert.Empty(await w.RunUntilAsync(auto, 19));
        Assert.Single(w.Endpoints);                      // 20 s in UDP
        var notices = await w.RunUntilAsync(auto, 25);
        Assert.Equal([FakeLinuxVpnWorld.Udp, "127.0.0.1:40000"], w.Endpoints);
        Assert.Equal(LinuxVpnPath.Relay, w.Vpn.CurrentPath);
        Assert.Contains("via HTTPS", Assert.Single(notices));
        Assert.Equal(LinuxVpnAutoConnector.SlowCheck, auto.NextCheck);
        Assert.Contains(w.Log, l => l.Contains("in UDP") && l.Contains("20 s"));
        Assert.Contains(w.Log, l => l.Contains("Tunnel acceso") && l.Contains("via HTTPS: la rete blocca WireGuard"));

        Assert.Empty(await w.RunUntilAsync(auto, 800));
        Assert.Equal(2, w.Endpoints.Count);              // il modo che funziona resta
    }

    [Fact]
    public async Task Nm_GiroCompletoAVuoto_DueMinutiDiPausa_PoiDiNuovoDallInizio()
    {
        var w = new FakeLinuxVpnWorld { Works = _ => false };
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());
        await w.RunUntilAsync(auto, 165);
        Assert.Equal([FakeLinuxVpnWorld.Udp, "127.0.0.1:40000"], w.Endpoints); // UDP 20 s, relay 30 s, poi pausa fino a 170 s
        Assert.Contains(w.Log, l => l.Contains("2 minuti"));
        Assert.True(w.Bridges[0].Disposed is false);
        await w.RunUntilAsync(auto, 195);
        Assert.Equal([FakeLinuxVpnWorld.Udp, "127.0.0.1:40000", FakeLinuxVpnWorld.Udp, "127.0.0.1:40001"], w.Endpoints);
        Assert.True(w.Bridges[0].Disposed);              // tornando all'UDP il ponte di prima si chiude
    }

    [Fact]
    public async Task Nm_RelayConosciutoPerCaso_UnaSolaRiprovaUdpDopoQuindiciMinuti()
    {
        var w = new FakeLinuxVpnWorld { Works = FakeLinuxVpnWorld.IsRelay };
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());
        await w.RunUntilAsync(auto, 920);
        Assert.Equal(2, w.Endpoints.Count);
        await w.RunUntilAsync(auto, 960);
        Assert.Equal([FakeLinuxVpnWorld.Udp, "127.0.0.1:40000", FakeLinuxVpnWorld.Udp, "127.0.0.1:40001"], w.Endpoints);
        Assert.Contains(w.Log, l => l.Contains("15 minuti"));
        await w.RunUntilAsync(auto, 4000);
        Assert.Equal(4, w.Endpoints.Count);              // una volta sola, fino al prossimo cambio di rete
    }

    [Fact]
    public async Task Nm_CambioDiRete_StabilePerSeiSecondi_RiparteDalPrimoModo_AlMassimoUnaVoltaAlMinuto()
    {
        var w = new FakeLinuxVpnWorld { Works = FakeLinuxVpnWorld.IsRelay };
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());
        await w.RunUntilAsync(auto, 84);                 // relay in uso dal secondo 20, controlli ogni 60 s (25, 85, ...)
        Assert.Equal(2, w.Endpoints.Count);

        w.Network = new([IPAddress.Parse("10.20.0.7")], [IPAddress.Parse("10.20.0.1")]);
        await w.RunUntilAsync(auto, 90);
        Assert.Equal(2, w.Endpoints.Count);              // non ancora stabile
        await w.RunUntilAsync(auto, 92);
        Assert.Equal([FakeLinuxVpnWorld.Udp, "127.0.0.1:40000", FakeLinuxVpnWorld.Udp], w.Endpoints);
        Assert.Contains(w.Log, l => l.Contains("rete è cambiata"));

        w.Network = new([IPAddress.Parse("172.20.10.3")], [IPAddress.Parse("172.20.10.1")]);
        await w.RunUntilAsync(auto, 150);
        Assert.Equal(4, w.Endpoints.Count);              // l'UDP non passa: di nuovo il relay, ma la rete nuova aspetta i 60 s
        Assert.True(FakeLinuxVpnWorld.IsRelay(w.Endpoints[3]));
        await w.RunUntilAsync(auto, 160);
        Assert.Equal(5, w.Endpoints.Count);
        Assert.Equal(FakeLinuxVpnWorld.Udp, w.Endpoints[4]);
    }

    [Fact]
    public async Task Nm_ServerSenzaRelay_IlTunnelNonVaSulPonte_UnaRigaNelRegistro_EUnTentativoOgniDueMinuti()
    {
        // Un relay sempre rifiutato (server vecchio, proxy): un tentativo via HTTPS ogni 2 minuti circa, non di più, e il
        // tunnel non va mai sul ponte.
        var w = new FakeLinuxVpnWorld { Works = _ => false, NextBridgeMissing = HttpStatusCode.NotFound };
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());
        await w.RunUntilAsync(auto, 1800);
        Assert.DoesNotContain(w.Endpoints, FakeLinuxVpnWorld.IsRelay);
        Assert.InRange(w.Bridges.Count, 14, 16);         // secondi 20, 140, 260, …
        Assert.All(w.Bridges, b => Assert.True(b.Disposed));
        Assert.All(w.BridgeTimes.Zip(w.BridgeTimes.Skip(1)), p =>
            Assert.InRange(p.Second - p.First, VpnRelay.MissingRetryShort, VpnRelay.MissingRetryShort + TimeSpan.FromSeconds(6)));
        Assert.Single(w.Log, l => l.Contains("HTTP 404") && l.Contains("va aggiornato")); // una riga sola, non una ogni 2 minuti
    }

    /// <summary>Fa girare il supervisore finché un ponte risponde «senza relay»: il momento in cui è stato creato.</summary>
    private static async Task<DateTime> RunUntilRefusedAsync(FakeLinuxVpnWorld w, LinuxVpnAutoConnector auto, int bridges, double maxSeconds)
    {
        while (w.Bridges.Count < bridges && !w.After(maxSeconds))
        {
            await auto.TickAsync();
            w.Now += auto.NextCheck;
        }
        Assert.Equal(bridges, w.Bridges.Count);
        Assert.NotNull(w.Bridges[^1].RelayMissingStatus);
        return w.BridgeTimes[^1];
    }

    [Fact]
    public async Task Nm_Automatico_RelayRifiutato400_UdpMuto_RiprovaViaHttpsDopoDueMinuti()
    {
        // Al lavoro: WireGuard in UDP bloccato e un 400 di passaggio dal relay (un proxy, il server che si riavvia). Prima la
        // VPN restava giù un'ora, e spegnere e riaccendere non bastava perché la rete non cambia.
        var w = new FakeLinuxVpnWorld { Works = _ => false, NextBridgeMissing = HttpStatusCode.BadRequest };
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());
        var refused = await RunUntilRefusedAsync(w, auto, 1, 60);
        Assert.Equal([FakeLinuxVpnWorld.Udp], w.Endpoints);
        w.NextBridgeMissing = null;                      // il rifiuto era di passaggio
        w.Works = FakeLinuxVpnWorld.IsRelay;             // dal relay il server risponde, l'UDP resta bloccato

        await w.RunUntilAsync(auto, (refused - FakeLinuxVpnWorld.Start).TotalSeconds + 200);

        Assert.Equal(2, w.Bridges.Count);
        Assert.InRange(w.BridgeTimes[1] - refused, VpnRelay.MissingRetryShort, VpnRelay.MissingRetryShort + TimeSpan.FromSeconds(6));
        Assert.Equal([FakeLinuxVpnWorld.Udp, "127.0.0.1:40001"], w.Endpoints); // nel frattempo solo l'UDP, poi il relay: lì resta
        Assert.Equal(LinuxVpnPath.Relay, w.Vpn.CurrentPath);
        Assert.False(w.Bridges[1].Disposed);
        Assert.Contains(w.Log, l => l == "VPN: riprovo anche il collegamento via HTTPS (sono passati 2 minuti).");
        Assert.Equal(TimeSpan.FromMinutes(2), VpnRelay.MissingRetryAfter(alwaysViaHttps: false, udpAnswers: true));
    }

    [Fact]
    public async Task Nm_SempreViaHttps_RelayRifiutato_UdpMuto_RiprovaViaHttpsDopoDueMinuti()
    {
        var w = new FakeLinuxVpnWorld { Works = _ => false, NextBridgeMissing = HttpStatusCode.BadRequest };
        var auto = w.Auto(FakeLinuxVpnWorld.Profile(alwaysHttps: true));
        // all'accensione il relay rifiuta e il tunnel va in UDP; dopo 20 s senza risposta il supervisore riprova il relay
        var refused = await RunUntilRefusedAsync(w, auto, 2, 60);
        Assert.Equal([FakeLinuxVpnWorld.Udp], w.Endpoints);
        w.NextBridgeMissing = null;
        w.Works = FakeLinuxVpnWorld.IsRelay;

        await w.RunUntilAsync(auto, (refused - FakeLinuxVpnWorld.Start).TotalSeconds + 200);

        Assert.Equal(3, w.Bridges.Count);
        Assert.InRange(w.BridgeTimes[2] - refused, VpnRelay.MissingRetryShort, VpnRelay.MissingRetryShort + TimeSpan.FromSeconds(6));
        Assert.Equal(LinuxVpnPath.Relay, w.Vpn.CurrentPath);
        Assert.Contains(w.Log, l => l == "VPN: riprovo anche il collegamento via HTTPS (sono passati 2 minuti e WireGuard in UDP non risponde).");
        Assert.Equal(TimeSpan.FromMinutes(2), VpnRelay.MissingRetryAfter(alwaysViaHttps: true, udpAnswers: false));
    }

    [Fact]
    public async Task Nm_SempreViaHttps_RelayRifiutato_UdpCheRisponde_RestaLOra_SenzaInterrompereIlTunnel()
    {
        var w = new FakeLinuxVpnWorld { NextBridgeMissing = HttpStatusCode.BadRequest };
        w.Works = e => e == FakeLinuxVpnWorld.Udp && w.After(25); // l'UDP risponde dal secondo 25
        var auto = w.Auto(FakeLinuxVpnWorld.Profile(alwaysHttps: true));
        var refused = await RunUntilRefusedAsync(w, auto, 2, 60);
        w.NextBridgeMissing = null;                      // il relay tornerebbe: ma il tunnel in UDP va, e non si interrompe

        await w.RunUntilAsync(auto, 4000);               // anche oltre l'ora
        Assert.Equal(2, w.Bridges.Count);
        Assert.Equal([FakeLinuxVpnWorld.Udp], w.Endpoints);
        Assert.DoesNotContain(w.Log, l => l.Contains("sono passati 2 minuti"));
        Assert.Equal(TimeSpan.FromHours(1), VpnRelay.MissingRetryAfter(alwaysViaHttps: true, udpAnswers: true));

        // Un rifiuto nuovo, poi l'UDP che va e che smette prima dell'ora: il tunnel in UDP ha risposto, quindi vale l'ora e
        // il relay non si riprova subito; torna nel giro alla riaccensione dell'UDP (dopo la pausa), che non ha risposto.
        var w2 = new FakeLinuxVpnWorld { NextBridgeMissing = HttpStatusCode.BadRequest };
        w2.Works = e => e == FakeLinuxVpnWorld.Udp ? w2.After(25) && !w2.After(600) : FakeLinuxVpnWorld.IsRelay(e);
        var auto2 = w2.Auto(FakeLinuxVpnWorld.Profile(alwaysHttps: true));
        await RunUntilRefusedAsync(w2, auto2, 2, 60);
        w2.NextBridgeMissing = null;
        await w2.RunUntilAsync(auto2, 700);
        Assert.Equal(2, w2.Bridges.Count);               // un'ora non è passata e il tunnel in UDP aveva risposto
        await w2.RunUntilAsync(auto2, 900);
        Assert.Equal(3, w2.Bridges.Count);
        Assert.Equal([FakeLinuxVpnWorld.Udp, FakeLinuxVpnWorld.Udp, "127.0.0.1:40002"], w2.Endpoints); // UDP riacceso, poi il relay
        Assert.Equal(LinuxVpnPath.Relay, w2.Vpn.CurrentPath);
    }

    [Fact]
    public async Task Nm_RelayBloccato_IlTunnelRestaInUdp_ESiRiprendeDaSolo()
    {
        var w = new FakeLinuxVpnWorld { BridgesOpen = false };
        w.Works = _ => w.After(100);                     // la rete torna a far passare l'UDP dopo 100 s
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());
        await w.RunUntilAsync(auto, 60);
        Assert.Equal([FakeLinuxVpnWorld.Udp], w.Endpoints);
        Assert.True(Assert.Single(w.Bridges).Disposed);
        Assert.Contains(w.Log, l => l.Contains("non aperto"));
        Assert.Contains(w.Log, l => l.Contains("2 minuti"));

        await w.RunUntilAsync(auto, 900);
        Assert.Equal([FakeLinuxVpnWorld.Udp], w.Endpoints);
        Assert.Equal(LinuxVpnAutoConnector.SlowCheck, auto.NextCheck);
    }

    [Fact]
    public async Task WgQuick_RelayBloccato_NessunaPassword_EIlRelaySiRiprovaDopoLaPausa()
    {
        var w = new FakeLinuxVpnWorld(LinuxVpnBackend.WgQuick) { Works = _ => false, BridgesOpen = false };
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());
        await w.RunUntilAsync(auto, 600);
        Assert.Equal([FakeLinuxVpnWorld.Udp], w.Endpoints);
        Assert.Equal(1, w.Pkexec);                       // solo l'accensione
        Assert.True(w.Bridges.Count >= 2);
        Assert.All(w.Bridges, b => Assert.True(b.Disposed));

        w.BridgesOpen = true;                            // il relay torna raggiungibile: un passaggio, una password
        await w.RunUntilAsync(auto, 800);
        Assert.Equal(FakeLinuxVpnWorld.Udp, w.Endpoints[0]);
        Assert.True(FakeLinuxVpnWorld.IsRelay(w.Endpoints[1]));
    }

    [Fact]
    public async Task TuttoIlTrafficoNelTunnel_NienteSupervisione_ComeNellaVecchiaVersione()
    {
        var w = new FakeLinuxVpnWorld { Works = _ => false };
        var auto = w.Auto(FakeLinuxVpnWorld.Profile(allowedIps: "0.0.0.0/0"));
        await w.RunUntilAsync(auto, 300);
        Assert.Equal([FakeLinuxVpnWorld.Udp], w.Endpoints);
        Assert.Empty(w.Bridges);
        Assert.Equal(0, w.Pings);
        Assert.DoesNotContain(w.Log, l => l.Contains("nessuna risposta"));
    }

    [Fact]
    public async Task IndirizzoFuoriDallaReteDellaVpn_NienteSupervisione()
    {
        var w = new FakeLinuxVpnWorld { Works = _ => false };
        var auto = w.Auto(FakeLinuxVpnWorld.Profile(address: "10.8.0.2/32"));
        await w.RunUntilAsync(auto, 300);
        Assert.Equal([FakeLinuxVpnWorld.Udp], w.Endpoints);
        Assert.Equal(0, w.Pings);
    }

    [Fact]
    public async Task RetiDelProfiloComprendonoIlServer_IlRelaySiSalta_ConUnaRiga()
    {
        var w = new FakeLinuxVpnWorld { Works = _ => false };
        var auto = w.Auto(FakeLinuxVpnWorld.Profile(allowedIps: "10.66.0.0/24, 198.51.100.0/24"));
        await w.RunUntilAsync(auto, 300);
        Assert.DoesNotContain(w.Endpoints, FakeLinuxVpnWorld.IsRelay);
        Assert.Empty(w.Bridges);
        Assert.Single(w.Log, l => l.Contains("AllowedIPs") && l.Contains("198.51.100.7"));
    }

    [Fact]
    public async Task WgQuick_ReteAssente_IlTentativoNonAvanza_NienteRegistroNePassword()
    {
        var w = new FakeLinuxVpnWorld(LinuxVpnBackend.WgQuick) { Works = FakeLinuxVpnWorld.IsRelay };
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());
        Assert.Equal("VPN collegata.", await auto.TickAsync());
        var home = w.Network;
        w.Network = LinuxLocalNetwork.None;              // Wi-Fi spento, o il PC si è appena svegliato
        w.Now += auto.NextCheck;
        await w.RunUntilAsync(auto, 300);
        Assert.Equal([FakeLinuxVpnWorld.Udp], w.Endpoints);
        Assert.Equal(1, w.Pkexec);
        Assert.DoesNotContain(w.Log, l => l.Contains("nessuna risposta"));

        w.Network = home;                                // la rete torna: il tentativo riparte da zero
        await w.RunUntilAsync(auto, 315);
        Assert.Equal(1, w.Pkexec);
        await w.RunUntilAsync(auto, 330);
        Assert.Equal(2, w.Pkexec);
        Assert.True(FakeLinuxVpnWorld.IsRelay(w.Endpoints[^1]));
    }

    [Fact]
    public async Task TunnelAcceso_NelRegistroSoloQuandoCambiaIlModo_NonAOgniBreveCaduta()
    {
        var w = new FakeLinuxVpnWorld();
        w.Works = _ => !w.After(120) || w.After(132);   // dieci secondi senza risposta, poi di nuovo bene
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());
        await w.RunUntilAsync(auto, 600);
        Assert.Single(w.Log, l => l.Contains("Tunnel acceso"));
        Assert.Equal([FakeLinuxVpnWorld.Udp], w.Endpoints);
    }

    [Fact]
    public async Task AppChiusaSulRelay_AlRiavvioAccesoMaNonRisponde_SiSistemaDaSolo()
    {
        var w = new FakeLinuxVpnWorld { Active = true, Endpoint = "127.0.0.1:39999" };
        w.Works = e => FakeLinuxVpnWorld.IsRelay(e) && e != "127.0.0.1:39999"; // il ponte della volta prima è morto con l'app
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());
        var notices = await w.RunUntilAsync(auto, 25);
        Assert.Equal(["127.0.0.1:40000"], w.Endpoints);
        Assert.Contains("via HTTPS", Assert.Single(notices));
    }

    [Fact]
    public async Task WgQuick_AppChiusaSulRelay_RelayBloccato_DopoLaPausaRimetteLUdp()
    {
        var w = new FakeLinuxVpnWorld(LinuxVpnBackend.WgQuick) { Active = true, Endpoint = "127.0.0.1:39999", BridgesOpen = false };
        w.Works = e => !FakeLinuxVpnWorld.IsRelay(e);    // il ponte della volta prima è morto con l'app; l'UDP passa
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());
        await w.RunUntilAsync(auto, 130);
        Assert.Equal(0, w.Pkexec);                       // il relay non si è aperto: niente password
        await w.RunUntilAsync(auto, 300);
        Assert.Equal([FakeLinuxVpnWorld.Udp], w.Endpoints);
        Assert.Equal(1, w.Pkexec);                       // il tunnel trovato acceso poteva essere sul ponte: si rimette l'UDP
        Assert.Single(w.Log, l => l.Contains("Tunnel acceso (UDP)"));
    }

    [Fact]
    public async Task Pannello_SempreViaHttpsConIlPonteChiuso_IlTunnelInUdpNonSiTocca()
    {
        var w = new FakeLinuxVpnWorld(LinuxVpnBackend.WgQuick) { BridgesOpen = false };
        await w.Vpn.ConnectAsync(FakeLinuxVpnWorld.Profile().ToConfig());
        var r = await w.Vpn.RestartAsync(FakeLinuxVpnWorld.Profile(alwaysHttps: true).ToConfig());
        Assert.True(r.Success);
        Assert.Equal(1, w.Pkexec);                       // solo l'accensione: niente password per rimettere lo stesso UDP
        Assert.Equal(2, w.Vpn.StartCount);
    }

    [Fact]
    public async Task SempreViaHttps_AccensioneColRelay_SenzaUdp()
    {
        var w = new FakeLinuxVpnWorld { Works = FakeLinuxVpnWorld.IsRelay };
        var auto = w.Auto(FakeLinuxVpnWorld.Profile(alwaysHttps: true));
        var notices = await w.RunUntilAsync(auto, 600);
        Assert.Equal(["127.0.0.1:40000"], w.Endpoints);
        Assert.Equal(["VPN collegata via HTTPS."], notices);
        Assert.Contains(w.Log, l => l.Contains("Tunnel acceso") && l.Contains("scelto nelle impostazioni"));
    }

    [Fact]
    public async Task WgQuick_DuePasswordPerPacchetto_PoiFermaEAvvisaUnaVolta_EDopoUnOraRiprova()
    {
        var w = new FakeLinuxVpnWorld(LinuxVpnBackend.WgQuick) { Works = _ => false };
        var profile = FakeLinuxVpnWorld.Profile();
        var auto = w.Auto(profile);
        var notices = await w.RunUntilAsync(auto, 1800);
        Assert.Equal([FakeLinuxVpnWorld.Udp, "127.0.0.1:40000"], w.Endpoints);
        var set = "pkexec wg set RdpManager peer " + profile.ServerPublicKey + " endpoint ";
        Assert.Single(w.Runner.Calls, c => c == set + "127.0.0.1:40000");
        Assert.Equal(2, w.Pkexec);                       // l'accensione e il passaggio: il pacchetto è finito
        Assert.Single(notices, n => n == LinuxVpnAutoConnector.StoppedNotice);
        Assert.True(auto.WaitingForUser);
        Assert.False(w.Bridges[0].Disposed);             // il tunnel resta com'è, sul ponte
        Assert.Contains(w.Log, l => l.Contains("non chiedo altre password"));

        // un'ora dopo l'ultima richiesta il pacchetto si rinnova: il ritorno all'UDP e di nuovo il passaggio, poi basta
        notices = await w.RunUntilAsync(auto, 3500);
        Assert.Equal(2, w.Pkexec);
        notices = await w.RunUntilAsync(auto, 4000);
        Assert.Equal([FakeLinuxVpnWorld.Udp, "127.0.0.1:40000", FakeLinuxVpnWorld.Udp, "127.0.0.1:40001"], w.Endpoints);
        Assert.Equal(4, w.Pkexec);
        Assert.Single(notices, n => n == LinuxVpnAutoConnector.StoppedNotice);
        Assert.Contains(w.Log, l => l.Contains("è passata un'ora"));

        // spenta e riaccesa dall'utente: un pacchetto nuovo, di nuovo ritorno e passaggio
        await w.Vpn.DisconnectAsync();
        await w.Vpn.ConnectAsync(profile.ToConfig());
        await w.RunUntilAsync(auto, (w.Now - FakeLinuxVpnWorld.Start).TotalSeconds + 120);
        Assert.Equal(5, w.Runner.Calls.Count(c => c.StartsWith("pkexec wg set")));
    }

    [Fact]
    public async Task WgQuick_PonteCheSmetteDiRispondere_RitornoAllUdpDopoTrentaSecondi()
    {
        var w = new FakeLinuxVpnWorld(LinuxVpnBackend.WgQuick);
        w.Works = e => w.After(400) ? !FakeLinuxVpnWorld.IsRelay(e) : FakeLinuxVpnWorld.IsRelay(e);
        var profile = FakeLinuxVpnWorld.Profile();
        var auto = w.Auto(profile);
        Assert.True((await w.Vpn.ConnectAsync(profile.ToConfig())).Success); // a mano: il pacchetto del supervisore è intero
        await w.RunUntilAsync(auto, 300);
        Assert.Equal(2, w.Endpoints.Count);              // l'UDP non passa: via HTTPS
        await w.RunUntilAsync(auto, 455);
        Assert.Equal(2, w.Endpoints.Count);              // il ponte ha ancora i suoi 30 s
        await w.RunUntilAsync(auto, 520);
        Assert.Equal(FakeLinuxVpnWorld.Udp, w.Endpoints[^1]);
        Assert.Equal(3, w.Pkexec);
    }

    [Fact]
    public async Task WgQuick_CambioDiRete_NonRiaccende_MaRinnovaIlPacchetto_EIlRelayTornaNelGiro()
    {
        var w = new FakeLinuxVpnWorld(LinuxVpnBackend.WgQuick) { Works = _ => false };
        var profile = FakeLinuxVpnWorld.Profile();
        var auto = w.Auto(profile);
        Assert.True((await w.Vpn.ConnectAsync(profile.ToConfig())).Success); // a mano: il pacchetto del supervisore è intero
        var notices = await w.RunUntilAsync(auto, 300);
        Assert.Equal([FakeLinuxVpnWorld.Udp, "127.0.0.1:40000", FakeLinuxVpnWorld.Udp], w.Endpoints);
        Assert.Equal(3, w.Pkexec);                       // a mano, il passaggio e il ritorno: pacchetto finito, VPN ferma
        Assert.Contains(LinuxVpnAutoConnector.StoppedNotice, notices);
        Assert.True(auto.WaitingForUser);

        // Rete nuova, dove passa solo il relay: niente password per il cambio di rete in sé, ma il pacchetto si rinnova e il
        // relay, già usato in questo pacchetto, torna nel giro.
        w.Network = new([IPAddress.Parse("10.20.0.7")], [IPAddress.Parse("10.20.0.1")]);
        w.Works = FakeLinuxVpnWorld.IsRelay;
        await w.RunUntilAsync(auto, 600);
        Assert.Contains(w.Log, l => l.Contains("rete è cambiata"));
        Assert.Equal([FakeLinuxVpnWorld.Udp, "127.0.0.1:40000", FakeLinuxVpnWorld.Udp, "127.0.0.1:40001"], w.Endpoints);
        Assert.Equal(4, w.Pkexec);
        Assert.False(auto.WaitingForUser);
        Assert.Contains(w.Log, l => l.Contains("Tunnel acceso (via HTTPS"));
    }
}

public class ViaHttpsPannelloTests
{
    [Fact]
    public async Task Collegamento_SempreViaHttps_SalvatoNelProfilo_StatoViaHttps_ECambioSubitoConLaVpnAccesa()
    {
        var path = Path.Combine(Path.GetTempPath(), "rdpm-vpn-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            FakeLinuxVpnWorld.Profile().Save(path);
            var w = new FakeLinuxVpnWorld();
            var vpn = new VpnViewModel(w.Vpn, null, new NullShellUi(), new FakeDialogs(), path,
                installer: new LinuxWireGuardInstaller(new RecordingRunner(), _ => true));
            Assert.Equal(0, vpn.ConnectionModeIndex);   // profilo vecchio: automatico
            await vpn.ToggleAsync();
            Assert.Equal("Accesa", vpn.Status);
            Assert.Contains("password", vpn.BackendNote);

            vpn.ConnectionModeIndex = 1;
            await vpn.ModeChange;
            Assert.True(VpnProfile.Load(path).SempreViaHttps);
            Assert.Equal([FakeLinuxVpnWorld.Udp, "127.0.0.1:40000"], w.Endpoints);
            Assert.Equal("Accesa via HTTPS", vpn.Status);

            vpn.ConnectionModeIndex = 0;
            await vpn.ModeChange;
            Assert.False(VpnProfile.Load(path).SempreViaHttps);
            Assert.Equal(FakeLinuxVpnWorld.Udp, w.Endpoints[^1]);
            Assert.Equal("Accesa", vpn.Status);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void CambiandoLHostDellEndpoint_IlCollegamentoViaHttpsDelServerVecchioSiToglie()
    {
        var path = Path.Combine(AppPaths.TestRoot!, "rdpm-vpn-" + Guid.NewGuid().ToString("N") + ".json");
        var profile = FakeLinuxVpnWorld.Profile();
        profile.Relay = "wss://vpn.example.org:8443/v1/vpn/relay";
        profile.Save(path);
        var vpn = new VpnViewModel(new FakeLinuxVpnWorld().Vpn, null, new NullShellUi(), new FakeDialogs(), path,
            installer: new LinuxWireGuardInstaller(new RecordingRunner(), _ => true));

        vpn.Endpoint = "VPN.example.org:51999";          // stesso server, altra porta: resta
        vpn.Persist();
        Assert.Equal("wss://vpn.example.org:8443/v1/vpn/relay", VpnProfile.Load(path).Relay);

        vpn.Endpoint = "server.example.com:51820";       // altro server: vale di nuovo l'endpoint (regola 3)
        vpn.Persist();
        Assert.Equal("", VpnProfile.Load(path).Relay);
    }
}

public class ViaHttpsFinestraTests
{
    [Fact]
    public void EventoDiRete_SiIgnoraSeLaReteLettaNonECambiata()
    {
        using var data = new TempData();
        var vm = Seed.Main(data);
        var net = new LinuxLocalNetwork([IPAddress.Parse("192.168.10.50")], [IPAddress.Parse("192.168.10.1")]);
        vm.LocalNetwork = () => net;
        Assert.True(vm.NetworkReallyChanged());
        net = new LinuxLocalNetwork([IPAddress.Parse("192.168.10.50")], [IPAddress.Parse("192.168.10.1")]);
        Assert.False(vm.NetworkReallyChanged());         // stessa rete (per esempio il tunnel che si accende)
        net = new LinuxLocalNetwork([IPAddress.Parse("10.20.0.7")], [IPAddress.Parse("10.20.0.1")]);
        Assert.True(vm.NetworkReallyChanged());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VpnAutomatica_IndirizzoNonValido_NelRegistroSenzaEccezione(bool uri)
    {
        using var data = new TempData();
        var vm = Seed.Main(data);
        vm.VpnProfilePath = Path.Combine(AppPaths.TestRoot!, "rdpm-vpn-" + Guid.NewGuid().ToString("N") + ".json");
        FakeLinuxVpnWorld.Profile().Save(vm.VpnProfilePath);
        var conf = Path.Combine(AppPaths.TestRoot!, "finestra-" + Guid.NewGuid().ToString("N") + ".conf");
        Exception error = uri ? new UriFormatException("IPv6 senza parentesi") : new FormatException("formato");
        vm.VpnFactory = () => new LinuxWireGuard(new RecordingRunner((_, _) => throw error), conf, LinuxVpnBackend.NetworkManager);
        vm.StartBlockB(vm.Ui, background: true);
        try
        {
            Assert.Null(await Record.ExceptionAsync(vm.AutoConnectVpnAsync));
        }
        finally
        {
            vm.ShutdownBlockB();
        }
    }
}
