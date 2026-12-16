using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using RdpManager.Core;
using RdpManager.Platform.Linux;

namespace RdpManager.Linux.Tests;

/// <summary>Chi trova l'indirizzo del server, finto: risponde come dice <see cref="Answer"/> e ricorda domande e conferme.</summary>
internal sealed class FakeEndpointResolver : IVpnEndpointResolver
{
    public static readonly IPAddress Home = IPAddress.Parse("203.0.113.7");

    public Func<string, bool, VpnResolvedAddress?> Answer { get; set; } =
        (host, _) => new VpnResolvedAddress(host, Home, VpnAddressSource.Network);
    /// <summary>Se c'è vale questa (risposte che arrivano dopo, o mai).</summary>
    public Func<string, bool, CancellationToken, Task<VpnResolvedAddress?>>? AnswerAsync { get; set; }
    public List<(string Host, bool Network)> Asked { get; } = [];
    public List<(string Host, IPAddress Address)> Confirmed { get; } = [];
    public Action? OnAsk { get; set; }

    public Task<VpnResolvedAddress?> ResolveAsync(string host, bool tryNetwork, CancellationToken ct = default)
    {
        lock (Asked)
            Asked.Add((host, tryNetwork));
        OnAsk?.Invoke();
        return AnswerAsync is { } later ? later(host, tryNetwork, ct) : Task.FromResult(Answer(host, tryNetwork));
    }

    public void Confirm(string host, IPAddress address)
    {
        lock (Confirmed)
            Confirmed.Add((host, address));
    }

    public static VpnResolvedAddress From(string host, string ip, VpnAddressSource source) => new(host, IPAddress.Parse(ip), source);
}

/// <summary>La regola del nome del server: rete, poi DNS-over-HTTPS, poi l'ultimo IP buono; solo record A.</summary>
public class VpnEndpointResolverTests
{
    private const string Name = "vpn.example.org";

    private static string SavedFile() => Path.Combine(AppPaths.TestRoot!, "indirizzi", Guid.NewGuid().ToString("N"), "indirizzi-server.txt");

    private static string Json(string ip) =>
        "{\"Status\":0,\"Question\":[{\"name\":\"vpn.example.org\",\"type\":1}],\"Answer\":[{\"name\":\"vpn.example.org\",\"type\":1,\"TTL\":300,\"data\":\"" + ip + "\"}]}";

    private static Task<IPAddress[]> NoNetwork(string host, CancellationToken ct) => throw new SocketException((int)SocketError.HostNotFound);

    private static Task<string> NoDoh(Uri query, CancellationToken ct) => throw new HttpRequestException("bloccato dal firewall");

    [Fact]
    public async Task LaReteCheRisponde_Vince_EDoHNonParte()
    {
        var asked = new List<Uri>();
        var resolver = new VpnEndpointResolver(SavedFile(),
            (host, _) => Task.FromResult(new[] { IPAddress.Parse("2001:db8::7"), IPAddress.Parse("203.0.113.7") }),
            (q, _) => { asked.Add(q); return Task.FromResult(Json("203.0.113.8")); });

        var found = await resolver.ResolveAsync("VPN.example.org.");
        Assert.NotNull(found);
        Assert.Equal(IPAddress.Parse("203.0.113.7"), found.Address); // solo IPv4
        Assert.Equal(VpnAddressSource.Network, found.Source);
        Assert.Equal("VPN: indirizzo del server vpn.example.org: 203.0.113.7 (fonte: rete).", found.LogLine);
        Assert.Empty(asked);
    }

    [Fact]
    public async Task DnsMuto_DoHSuCloudflareEGoogle_SoloRecordA()
    {
        var asked = new List<Uri>();
        var resolver = new VpnEndpointResolver(SavedFile(), NoNetwork, (q, _) =>
        {
            lock (asked)
                asked.Add(q);
            return q.Host == "1.1.1.1" ? Task.FromResult(Json("203.0.113.8")) : NoDoh(q, default);
        });

        var found = await resolver.ResolveAsync(Name);
        Assert.Equal(IPAddress.Parse("203.0.113.8"), found!.Address);
        Assert.Equal(VpnAddressSource.DnsOverHttps, found.Source);
        Assert.Equal("VPN: indirizzo del server vpn.example.org: 203.0.113.8 (fonte: DNS-over-HTTPS).", found.LogLine);
        Assert.Equal(
            ["https://1.1.1.1/dns-query?name=vpn.example.org&type=A", "https://8.8.8.8/resolve?name=vpn.example.org&type=A"],
            asked.Select(u => u.AbsoluteUri).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task DoH_LeDueRichiesteSonoInParallelo_VinceLaPrimaCheRisponde()
    {
        // Ognuna aspetta che sia partita anche l'altra: una dopo l'altra non finirebbero mai (e scadrebbero i 3 s).
        var started = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken cloudflare = default;
        var resolver = new VpnEndpointResolver(SavedFile(), NoNetwork, async (q, ct) =>
        {
            if (q.Host == "1.1.1.1")
                cloudflare = ct; // prima di ogni attesa: la si chiama durante ResolveAsync
            if (Interlocked.Increment(ref started) == 2)
                both.TrySetResult();
            await both.Task.WaitAsync(ct);
            if (q.Host == "1.1.1.1")
                await Task.Delay(Timeout.Infinite, ct); // Cloudflare non risponde
            return Json("203.0.113.9");
        });

        var watch = Stopwatch.StartNew();
        var found = await resolver.ResolveAsync(Name);
        Assert.Equal(IPAddress.Parse("203.0.113.9"), found!.Address);
        Assert.Equal(VpnAddressSource.DnsOverHttps, found.Source);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
        Assert.True(cloudflare.IsCancellationRequested); // la richiesta più lenta si annulla
    }

    [Fact]
    public async Task DoH_AlMassimoTreSecondi_AncheSeLaRichiestaNonAscoltaIlToken()
    {
        Assert.Equal(TimeSpan.FromSeconds(3), VpnEndpointResolver.DohTimeout);
        var never = new TaskCompletionSource<string>();
        var resolver = new VpnEndpointResolver(SavedFile(), NoNetwork, (_, _) => never.Task) { DohLimit = TimeSpan.FromMilliseconds(200) };

        var watch = Stopwatch.StartNew();
        Assert.Null(await resolver.ResolveAsync(Name));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
    }

    [Fact]
    public async Task DnsDelSistemaCheNonFinisce_SiPassaADoH()
    {
        var never = new TaskCompletionSource<IPAddress[]>();
        var resolver = new VpnEndpointResolver(SavedFile(), (_, _) => never.Task, (_, _) => Task.FromResult(Json("203.0.113.8")))
        {
            NetworkLimit = TimeSpan.FromMilliseconds(200),
        };
        var found = await resolver.ResolveAsync(Name);
        Assert.Equal(VpnAddressSource.DnsOverHttps, found!.Source);
    }

    [Fact]
    public async Task RisposteDiUnDnsCheBlocca_NonValgono()
    {
        var resolver = new VpnEndpointResolver(SavedFile(),
            (_, _) => Task.FromResult(new[] { IPAddress.Any, IPAddress.Loopback }),
            (_, _) => Task.FromResult(Json("203.0.113.8")));
        Assert.Equal(VpnAddressSource.DnsOverHttps, (await resolver.ResolveAsync(Name))!.Source);
    }

    [Theory]
    [InlineData("{\"Status\":3,\"Question\":[{\"name\":\"vpn.example.org\",\"type\":1}]}")]                 // NXDOMAIN
    [InlineData("{\"Status\":0,\"Answer\":[{\"name\":\"vpn.example.org\",\"type\":28,\"data\":\"2001:db8::8\"}]}")] // solo AAAA
    [InlineData("{\"Status\":0,\"Answer\":[{\"name\":\"vpn.example.org\",\"type\":1,\"data\":\"0.0.0.0\"}]}")]      // bloccato
    [InlineData("{\"Status\":2}")]
    [InlineData("<html>pagina del proxy</html>")]
    [InlineData("")]
    public void DoH_SenzaRecordABuono_Niente(string json) => Assert.Null(VpnEndpointResolver.FirstARecord(json));

    [Fact]
    public void DoH_ICnameSiSaltano()
    {
        const string json = "{\"Status\":0,\"Answer\":[{\"name\":\"vpn.example.org\",\"type\":5,\"TTL\":300,\"data\":\"casa.example.net.\"},"
                            + "{\"name\":\"casa.example.net\",\"type\":1,\"TTL\":300,\"data\":\"203.0.113.10\"}]}";
        Assert.Equal(IPAddress.Parse("203.0.113.10"), VpnEndpointResolver.FirstARecord(json));
    }

    [Fact]
    public async Task NienteReteNeDoH_LUltimoIpBuonoSalvato()
    {
        var file = SavedFile();
        var resolver = new VpnEndpointResolver(file, NoNetwork, NoDoh);
        Assert.Null(await resolver.ResolveAsync(Name));

        resolver.Confirm("VPN.Example.org.", IPAddress.Parse("203.0.113.11"));
        resolver.Confirm("altro.example.org", IPAddress.Parse("198.51.100.20"));
        var found = await resolver.ResolveAsync(Name);
        Assert.Equal(IPAddress.Parse("203.0.113.11"), found!.Address);
        Assert.Equal(VpnAddressSource.Saved, found.Source);
        Assert.Equal("VPN: indirizzo del server vpn.example.org: 203.0.113.11 (fonte: IP salvato).", found.LogLine);

        // Un'altra istanza (riavvio del programma) lo ritrova nel file.
        Assert.Equal(IPAddress.Parse("203.0.113.11"), new VpnEndpointResolver(file, NoNetwork, NoDoh).Saved(Name));
        Assert.Contains("vpn.example.org 203.0.113.11", File.ReadAllLines(file));
    }

    [Fact]
    public async Task SiSalvaSoloLIndirizzoConfermato_NonQuelloRisolto()
    {
        var file = SavedFile();
        var resolver = new VpnEndpointResolver(file, (_, _) => Task.FromResult(new[] { IPAddress.Parse("203.0.113.7") }), NoDoh);
        Assert.Equal(VpnAddressSource.Network, (await resolver.ResolveAsync(Name))!.Source);
        Assert.False(File.Exists(file)); // un DNS che filtra può dare un indirizzo sbagliato: si salva solo se il tunnel risponde

        resolver.Confirm(Name, IPAddress.Any);   // un indirizzo che non serve non si salva
        Assert.False(File.Exists(file));
        resolver.Confirm(Name, IPAddress.Parse("203.0.113.7"));
        resolver.Confirm(Name, IPAddress.Parse("203.0.113.12")); // il server ha cambiato IP: vale l'ultimo
        Assert.Equal(["vpn.example.org 203.0.113.12"], File.ReadAllLines(file));
    }

    [Theory]
    [InlineData("vpn.example.org:51820", "vpn.example.org")]
    [InlineData("203.0.113.7:51820", null)]
    [InlineData("[2001:db8::7]:51820", null)]
    [InlineData("senza-porta", null)]
    [InlineData("", null)]
    public void IlNomeDaRisolvere_SoloSeLEndpointNonHaGiaUnIp(string endpoint, string? name)
        => Assert.Equal(name, VpnEndpointResolver.NameIn(endpoint));

    [Fact]
    public void LEndpointConLIp_TieneLaPorta()
        => Assert.Equal("203.0.113.7:51820", VpnEndpointResolver.WithAddress("vpn.example.org:51820", IPAddress.Parse("203.0.113.7")));
}

/// <summary>Linux: a WireGuard va l'endpoint con l'IP; senza nessun indirizzo il tunnel resta com'è e si riprova.</summary>
public class IndirizzoServerLinuxTests
{
    private const string Name = "vpn.example.org";
    private static readonly VpnRelayRoute NoDns = VpnRelayRoute.Unknown; // il DNS del sistema non ha dato l'IP del relay

    private static (FakeLinuxVpnWorld World, FakeEndpointResolver Resolver) World(LinuxVpnBackend backend = LinuxVpnBackend.NetworkManager)
    {
        var resolver = new FakeEndpointResolver();
        return (new FakeLinuxVpnWorld(backend, resolver: resolver), resolver);
    }

    private static bool TouchesTunnel(string call) =>
        call.Contains("import") || call.Contains("delete") || call.Contains(" up") || call.StartsWith("pkexec", StringComparison.Ordinal);

    [Theory]
    [InlineData(LinuxVpnBackend.NetworkManager)]
    [InlineData(LinuxVpnBackend.WgQuick)]
    public async Task AWireGuardVaLEndpointConLIp_ENelRegistroCeLaFonte(LinuxVpnBackend backend)
    {
        var (w, resolver) = World(backend);
        var callsAtAsk = -1;
        resolver.OnAsk = () => callsAtAsk = w.Runner.Calls.Count;

        var r = await w.Vpn.ConnectAsync(FakeLinuxVpnWorld.Profile().ToConfig());
        Assert.True(r.Success);
        Assert.Equal(["203.0.113.7:51820"], w.Endpoints);      // né NetworkManager né wg-quick risolvono il nome
        Assert.Equal([(Name, true)], resolver.Asked);
        Assert.DoesNotContain(w.Runner.Calls.Take(callsAtAsk), TouchesTunnel); // il nome si risolve prima di toccare il tunnel
        Assert.Contains("VPN: indirizzo del server vpn.example.org: 203.0.113.7 (fonte: rete).", w.Log);
    }

    [Fact]
    public async Task LaRigaDelRegistro_DiceLaFonte_UnaVoltaSolaFinchéNonCambia()
    {
        var (w, resolver) = World();
        var cfg = FakeLinuxVpnWorld.Profile().ToConfig();
        await w.Vpn.ConnectAsync(cfg);
        await w.Vpn.ConnectAsync(cfg);
        Assert.Single(w.Log, l => l.Contains("fonte: rete"));

        resolver.Answer = (h, _) => FakeEndpointResolver.From(h, "203.0.113.8", VpnAddressSource.DnsOverHttps);
        await w.Vpn.ConnectAsync(cfg);
        resolver.Answer = (h, _) => FakeEndpointResolver.From(h, "203.0.113.7", VpnAddressSource.Saved);
        await w.Vpn.ConnectAsync(cfg);
        Assert.Contains("VPN: indirizzo del server vpn.example.org: 203.0.113.8 (fonte: DNS-over-HTTPS).", w.Log);
        Assert.Contains("VPN: indirizzo del server vpn.example.org: 203.0.113.7 (fonte: IP salvato).", w.Log);
        Assert.Equal(["203.0.113.7:51820", "203.0.113.7:51820", "203.0.113.8:51820", "203.0.113.7:51820"], w.Endpoints);
    }

    [Theory]
    [InlineData(LinuxVpnBackend.NetworkManager)]
    [InlineData(LinuxVpnBackend.WgQuick)]
    public async Task NessunIndirizzo_IlTunnelAccesoRestaComE(LinuxVpnBackend backend)
    {
        var (w, resolver) = World(backend);
        var cfg = FakeLinuxVpnWorld.Profile().ToConfig();
        Assert.True((await w.Vpn.ConnectAsync(cfg)).Success);
        var calls = w.Runner.Calls.Count;
        resolver.Answer = (_, _) => null;
        w.Route = NoDns;

        var r = await w.Vpn.SwitchAsync(cfg, LinuxVpnPath.Udp);
        Assert.False(r.Success);
        Assert.True(r.NameUnresolved);
        Assert.True(r.TunnelUntouched);
        Assert.Contains("Non trovo l'indirizzo del server vpn.example.org", r.Message);

        // Anche dal pannello: l'UDP senza indirizzo, il relay senza indirizzo (e senza proxy): niente ponte, tunnel com'è.
        // Lo stesso nome per l'UDP e per il relay si cerca una volta sola per giro.
        var asked = resolver.Asked.Count;
        var restart = await w.Vpn.RestartAsync(cfg);
        Assert.True(restart.NameUnresolved);
        Assert.Equal([(Name, true)], resolver.Asked.Skip(asked));
        Assert.Empty(w.Bridges);
        Assert.DoesNotContain(w.Runner.Calls.Skip(calls), TouchesTunnel);
        Assert.True(w.Active);
        Assert.Equal(["203.0.113.7:51820"], w.Endpoints);
        Assert.Single(w.Log, l => l.Contains("Non trovo l'indirizzo del server vpn.example.org"));
    }

    [Fact]
    public async Task RelaySenzaDns_IlPonteVaAllIpDiDoH()
    {
        var (w, resolver) = World();
        w.Route = NoDns;
        resolver.Answer = (h, _) => FakeEndpointResolver.From(h, "203.0.113.8", VpnAddressSource.DnsOverHttps);

        var r = await w.Vpn.ConnectAsync(FakeLinuxVpnWorld.Profile(alwaysHttps: true).ToConfig());
        Assert.True(r.Success);
        Assert.Equal([(Name, true)], resolver.Asked);    // lo stesso nome dell'UDP: una ricerca sola per tutti e due
        Assert.Equal(IPAddress.Parse("203.0.113.8"), Assert.Single(w.Bridges).ServerIp);
        Assert.Contains("VPN: indirizzo del server vpn.example.org: 203.0.113.8 (fonte: DNS-over-HTTPS).", w.Log);
    }

    [Fact]
    public async Task RelayConUnAltroNome_LoCercaSenzaRifareIlDnsDelSistema()
    {
        var (w, resolver) = World();
        w.Route = NoDns;                                   // la ricerca del percorso ha già provato il DNS del sistema
        resolver.Answer = (h, network) => h == "sync.example.com" && !network
            ? FakeEndpointResolver.From(h, "203.0.113.30", VpnAddressSource.DnsOverHttps) : null;
        var cfg = FakeLinuxVpnWorld.Profile(alwaysHttps: true).ToConfig() with { Relay = "wss://sync.example.com:8443/v1/vpn/relay" };

        Assert.True((await w.Vpn.ConnectAsync(cfg)).Success);
        Assert.Contains(("sync.example.com", false), resolver.Asked);
        Assert.Equal(IPAddress.Parse("203.0.113.30"), Assert.Single(w.Bridges).ServerIp);
    }

    [Fact]
    public async Task RelayConLIpDiUnDnsCheBlocca_SiChiedeADoH()
    {
        var (w, resolver) = World();
        w.Route = new VpnRelayRoute(IPAddress.Any);       // il DNS aziendale risponde 0.0.0.0
        resolver.Answer = (h, _) => FakeEndpointResolver.From(h, "203.0.113.8", VpnAddressSource.DnsOverHttps);

        Assert.True((await w.Vpn.ConnectAsync(FakeLinuxVpnWorld.Profile(alwaysHttps: true).ToConfig())).Success);
        Assert.Equal(IPAddress.Parse("203.0.113.8"), Assert.Single(w.Bridges).ServerIp);
    }

    [Fact]
    public async Task SenzaIndirizzoPerLUdp_SiPassaAlRelay_ConUnProxyIlNomeLoRisolveLui()
    {
        var (w, resolver) = World();
        resolver.Answer = (_, _) => null;
        w.Route = new VpnRelayRoute(null, new Uri("http://proxy.example.com:3128"), IPAddress.Parse("192.0.2.10"));

        var r = await w.Vpn.ConnectAsync(FakeLinuxVpnWorld.Profile().ToConfig());
        Assert.True(r.Success);
        Assert.Contains("via HTTPS", r.Message);
        Assert.Equal([(Name, true)], resolver.Asked);
        Assert.Null(Assert.Single(w.Bridges).ServerIp);
        Assert.True(FakeLinuxVpnWorld.IsRelay(Assert.Single(w.Endpoints)));
    }

    [Fact]
    public async Task SiSalvaLIndirizzoSoloQuandoIlTunnelRisponde()
    {
        var (w, resolver) = World();
        var cfg = FakeLinuxVpnWorld.Profile().ToConfig();
        w.Works = _ => false;
        await w.Vpn.ConnectAsync(cfg);
        Assert.False(await w.Vpn.RespondsAsync(cfg, FakeLinuxVpnWorld.Start));
        Assert.Empty(resolver.Confirmed);

        w.Works = e => e == "203.0.113.7:51820";
        Assert.True(await w.Vpn.RespondsAsync(cfg, FakeLinuxVpnWorld.Start));
        Assert.Equal([(Name, IPAddress.Parse("203.0.113.7"))], resolver.Confirmed);

        // Via HTTPS: l'IP del relay a cui è andato il ponte.
        w.Works = _ => true;
        await w.Vpn.SwitchAsync(cfg, LinuxVpnPath.Relay);
        Assert.True(await w.Vpn.RespondsAsync(cfg, FakeLinuxVpnWorld.Start));
        Assert.Equal((Name, IPAddress.Parse("198.51.100.7")), resolver.Confirmed[^1]);
    }

    [Fact]
    public async Task UnIndirizzoVeroSiSalvaNelFile_EServeQuandoIlDnsNonRispondePiù()
    {
        var file = Path.Combine(AppPaths.TestRoot!, "indirizzi", Guid.NewGuid().ToString("N"), "indirizzi-server.txt");
        var dnsWorks = true;
        var resolver = new VpnEndpointResolver(file,
            (_, _) => dnsWorks ? Task.FromResult(new[] { IPAddress.Parse("203.0.113.7") }) : throw new SocketException((int)SocketError.TryAgain),
            (_, _) => throw new HttpRequestException("DNS-over-HTTPS bloccato"));
        var w = new FakeLinuxVpnWorld(resolver: resolver);
        var cfg = FakeLinuxVpnWorld.Profile().ToConfig();

        await w.Vpn.ConnectAsync(cfg);
        Assert.True(await w.Vpn.RespondsAsync(cfg, FakeLinuxVpnWorld.Start));
        Assert.Equal(["vpn.example.org 203.0.113.7"], File.ReadAllLines(file));

        dnsWorks = false; // al lavoro: il DNS filtra il nome e DNS-over-HTTPS è bloccato
        Assert.True((await w.Vpn.SwitchAsync(cfg, LinuxVpnPath.Udp)).Success);
        Assert.Equal("203.0.113.7:51820", w.Endpoints[^1]);
        Assert.Contains("VPN: indirizzo del server vpn.example.org: 203.0.113.7 (fonte: IP salvato).", w.Log);
    }

    [Theory]
    [InlineData(LinuxVpnBackend.NetworkManager)]
    [InlineData(LinuxVpnBackend.WgQuick)]
    public async Task TunnelSpentoSenzaIndirizzo_SiRiprovaOgni30Secondi_ENonSiSmette(LinuxVpnBackend backend)
    {
        var (w, resolver) = World(backend);
        resolver.Answer = (_, _) => null;
        w.Route = NoDns;
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());

        var notices = new List<string>();
        for (var i = 0; i < 10; i++)
        {
            if (await auto.TickAsync() is { Length: > 0 } notice)
                notices.Add(notice);
            Assert.Equal(TimeSpan.FromSeconds(30), auto.NextCheck);
            w.Now += auto.NextCheck;
        }
        var only = Assert.Single(notices);
        Assert.Contains("Non trovo l'indirizzo del server vpn.example.org", only);
        Assert.Contains("Riprovo fra 30 s e quando cambia la rete.", only);
        Assert.Equal(0, auto.Failures);                         // non smette dopo tre tentativi
        Assert.Equal(10, resolver.Asked.Count(a => a.Network));
        Assert.DoesNotContain(w.Runner.Calls, TouchesTunnel);
        Assert.Empty(w.Bridges);
        Assert.Single(w.Log, l => l.Contains("Non trovo l'indirizzo"));

        // Il DNS torna: al giro dopo la VPN si accende.
        resolver.Answer = (h, _) => FakeEndpointResolver.From(h, "203.0.113.7", VpnAddressSource.Network);
        Assert.Equal("VPN collegata.", await auto.TickAsync());
        Assert.Equal(["203.0.113.7:51820"], w.Endpoints);
    }

    [Fact]
    public async Task TunnelSpentoSenzaIndirizzo_UnCambioDiReteRiprovaSubito()
    {
        var (w, resolver) = World();
        resolver.Answer = (_, _) => null;
        w.Route = NoDns;
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());
        await auto.TickAsync();
        Assert.Equal(1, resolver.Asked.Count(a => a.Network));

        // Al cambio di rete l'app richiama il supervisore dopo un secondo, senza aspettare i 30 s.
        w.Now += TimeSpan.FromSeconds(1);
        w.Network = new LinuxLocalNetwork([IPAddress.Parse("192.0.2.50")], [IPAddress.Parse("192.0.2.1")]);
        resolver.Answer = (h, _) => FakeEndpointResolver.From(h, "203.0.113.8", VpnAddressSource.DnsOverHttps);
        Assert.Equal("VPN collegata.", await auto.TickAsync());
        Assert.Equal(["203.0.113.8:51820"], w.Endpoints);
    }

    [Fact]
    public async Task TunnelAccesoEDnsCheSiRompe_IlTunnelRestaESiRiprovaOgni30Secondi()
    {
        var (w, resolver) = World();
        w.Works = e => e == "203.0.113.9:51820";              // l'IP vecchio non risponde più, quello nuovo sì
        resolver.Answer = (h, _) => w.After(1) && !w.After(400) ? null
            : FakeEndpointResolver.From(h, w.After(400) ? "203.0.113.9" : "203.0.113.7", VpnAddressSource.Network);
        w.Route = NoDns;
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());

        await w.RunUntilAsync(auto, 300);
        Assert.Equal(["203.0.113.7:51820"], w.Endpoints);     // nessuna reimportazione senza indirizzo
        Assert.True(w.Active);
        Assert.Single(w.Log, l => l.Contains("non trovo l'indirizzo del server: il tunnel resta com'è. Riprovo fra 30 s"));
        Assert.DoesNotContain(w.Log, l => l.Contains("riprovo tra 2 minuti"));
        Assert.InRange(resolver.Asked.Count(a => a.Network), 8, 11); // un tentativo ogni 30 s circa, dopo i primi 20 s

        await w.RunUntilAsync(auto, 500);
        Assert.Equal("203.0.113.9:51820", w.Endpoints[^1]);
        Assert.Contains(w.Log, l => l.Contains("Tunnel acceso (UDP)"));
    }

    [Fact]
    public async Task WgQuick_SenzaIndirizzo_NessunaPasswordPerLUdp_ENonSiSmette()
    {
        var (w, resolver) = World(LinuxVpnBackend.WgQuick);
        // UDP bloccato: il relay va fino a 100 s. Il DNS non risponde da 50 s a 400 s.
        w.Works = e => FakeLinuxVpnWorld.IsRelay(e) ? !w.After(100) : e == "203.0.113.9:51820";
        resolver.Answer = (h, network) => w.After(50) && !w.After(400) ? null
            : FakeEndpointResolver.From(h, w.After(400) ? "203.0.113.9" : "203.0.113.7", VpnAddressSource.Network);
        var profile = FakeLinuxVpnWorld.Profile();
        var auto = w.Auto(profile);
        // Accesa a mano: il supervisore ha il suo pacchetto intero di due richieste della password.
        Assert.True((await w.Vpn.ConnectAsync(profile.ToConfig())).Success);

        await w.RunUntilAsync(auto, 390);
        Assert.Equal(2, w.Pkexec);                            // accensione e passaggio via HTTPS: niente password per l'UDP
        Assert.True(FakeLinuxVpnWorld.IsRelay(w.Endpoints[^1]));
        Assert.DoesNotContain(w.Log, l => l.Contains("non provo altro"));
        Assert.Contains(w.Log, l => l.Contains("non trovo l'indirizzo del server"));

        await w.RunUntilAsync(auto, 520);                     // il DNS torna: il ritorno all'UDP, l'ultima password
        Assert.Equal("203.0.113.9:51820", w.Endpoints[^1]);
        Assert.Equal(3, w.Pkexec);
    }
}
