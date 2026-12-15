using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using RdpManager.Core;

namespace RdpManager.Tests;

/// <summary>
/// Collegamento di riserva via HTTPS nel Core di RdpManager (lo usa la VPN di Linux): indirizzo del relay (regole 1-2-3),
/// chiave Relay e «sempre via HTTPS» nel profilo, reti che coprono il server del relay, percorso col proxy.
/// </summary>
public class ViaHttpsCoreTests
{
    private const string Key = "YWJjZGVmZ2hpamtsbW5vcHFyc3R1dnd4eXphYmNkZWY=";

    private static WireGuardConfig Config(string relay = "", string endpoint = "vpn.example.com:51820") => new()
    {
        PrivateKey = Key, Address = "10.66.0.5/32", PeerPublicKey = Key, Endpoint = endpoint, Relay = relay,
    };

    [Fact]
    public void Indirizzo_Regola1DalProfilo_Regola3DallEndpoint_RelaySbagliatoIgnorato()
    {
        Assert.Equal(new Uri("wss://relay.example.com:9443/relay"), VpnRelay.AddressFor(Config("wss://relay.example.com:9443/relay")));
        Assert.Equal(new Uri("wss://vpn.example.com:8443/v1/vpn/relay"), VpnRelay.AddressFor(Config()));
        var wrong = Config("https://relay.example.com/relay");
        Assert.True(VpnRelay.HasInvalidRelayKey(wrong));
        Assert.Equal(new Uri("wss://vpn.example.com:8443/v1/vpn/relay"), VpnRelay.AddressFor(wrong));
        Assert.True(wrong.IsValid);                // un Relay sbagliato non rende invalido il profilo
        Assert.Null(VpnRelay.AddressFor(Config(endpoint: "")));
    }

    [Fact]
    public void HostDellEndpoint_SenzaPortaESenzaParentesi_PerRiconoscereUnAltroServer()
    {
        Assert.Equal("vpn.example.com", VpnRelay.EndpointHost(" vpn.example.com:51820 "));
        Assert.Equal("203.0.113.10", VpnRelay.EndpointHost("203.0.113.10:51820"));
        Assert.Equal("2001:db8::1", VpnRelay.EndpointHost("[2001:db8::1]:51820"));
        Assert.Equal("2001:db8::1:51820", VpnRelay.EndpointHost("2001:db8::1:51820")); // non si legge: resta com'è
        Assert.Equal("vpn.example.com", VpnRelay.EndpointHost("vpn.example.com"));
        Assert.Equal("", VpnRelay.EndpointHost(null));
    }

    [Fact]
    public void Regola2_DallIndirizzoHttpsDelServer_StessoHostEPorta_PercorsoSostituito()
    {
        Assert.Equal(new Uri("wss://server.example.com:8443/v1/vpn/relay"), VpnRelay.FromServerUrl("https://server.example.com:8443/qualcosa"));
        Assert.Equal(new Uri("wss://sync.example.com/v1/vpn/relay"), VpnRelay.FromServerUrl("https://sync.example.com"));
        Assert.Null(VpnRelay.FromServerUrl("http://127.0.0.1:8787"));
        Assert.Null(VpnRelay.FromServerUrl(""));
    }

    [Fact]
    public void Conf_RelaySiLeggeESiScrive_SempreViaHttpsNo()
    {
        var conf = Config("wss://relay.example.com/v1/vpn/relay") with { AlwaysRelay = true };
        var text = conf.ToConf();
        Assert.Contains("Relay = wss://relay.example.com/v1/vpn/relay", text);
        Assert.DoesNotContain("AlwaysRelay", text);
        Assert.DoesNotContain("Sempre", text);
        var back = WireGuardConfig.Parse(text);
        Assert.Equal("wss://relay.example.com/v1/vpn/relay", back.Relay);
        Assert.False(back.AlwaysRelay);
        Assert.DoesNotContain("Relay", Config().ToConf()); // senza chiave il .conf resta quello di prima
    }

    [Fact]
    public void Profilo_RelayESempreViaHttps_VuotiNeiFileVecchi_EArrivanoNellaConfigurazione()
    {
        var path = Path.Combine(Path.GetTempPath(), "rdpm-relay-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{\"Address\":\"10.66.0.5/32\",\"Endpoint\":\"vpn.example.com:51820\"}");
            var old = VpnProfile.Load(path);
            Assert.Equal("", old.Relay);
            Assert.False(old.SempreViaHttps);

            var p = new VpnProfile { Address = "10.66.0.5/32", Endpoint = "vpn.example.com:51820", ServerPublicKey = Key,
                Relay = "wss://sync.example.com/v1/vpn/relay", SempreViaHttps = true };
            p.GenerateKeys();
            p.Save(path);
            var loaded = VpnProfile.Load(path);
            Assert.Equal("wss://sync.example.com/v1/vpn/relay", loaded.Relay);
            Assert.True(loaded.SempreViaHttps);
            var cfg = loaded.ToConfig();
            Assert.Equal("wss://sync.example.com/v1/vpn/relay", cfg.Relay);
            Assert.True(cfg.AlwaysRelay);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Provisioning_ConServerHttps_ScriveIlRelay_SenzaIndirizzoNonLoTocca()
    {
        using var doc = JsonDocument.Parse($"{{\"name\":\"PC\",\"address\":\"10.66.0.7/32\",\"serverPublicKey\":\"{Key}\",\"endpoint\":\"vpn.example.com:51820\"}}");
        var grant = VpnGrant.Parse(doc.RootElement);
        var profile = new VpnProfile();
        VpnProvisioning.Apply(profile, grant, "https://server.example.com:8443");
        Assert.Equal("wss://server.example.com:8443/v1/vpn/relay", profile.Relay);
        VpnProvisioning.Apply(profile, grant);     // rotazione della chiave: l'indirizzo del server non c'è, il Relay resta
        Assert.Equal("wss://server.example.com:8443/v1/vpn/relay", profile.Relay);
        VpnProvisioning.Apply(profile, grant, "http://127.0.0.1:8787");
        Assert.Equal("", profile.Relay);           // server in http: vale l'endpoint (regola 3)
    }

    [Fact]
    public void RetiCheCopronoIlServerDelRelay()
    {
        var ip = IPAddress.Parse("198.51.100.7");
        Assert.False(VpnRelay.AllowedIpsCover("10.66.0.0/24", ip));
        Assert.True(VpnRelay.AllowedIpsCover("10.66.0.0/24, 198.51.100.0/24", ip));
        Assert.True(VpnRelay.AllowedIpsCover("0.0.0.0/0", ip));
        Assert.True(VpnRelay.AllowedIpsCover("10.66.0.0/24,198.51.100.7/32", ip));
        Assert.False(VpnRelay.AllowedIpsCover("10.66.0.0/24, rete-sbagliata", ip));
        Assert.True(VpnRelay.HasAllTraffic("10.66.0.0/24, 0.0.0.0/0"));
        Assert.False(VpnRelay.HasAllTraffic("10.66.0.0/24"));
    }

    [Fact]
    public void AspettoDiWireGuard_ESenzaRelay()
    {
        var keepalive = new byte[32];
        keepalive[0] = 4;
        Assert.True(VpnRelay.LooksLikeWireGuard(keepalive));
        Assert.False(VpnRelay.LooksLikeWireGuard(new byte[31]));
        keepalive[0] = 5;
        Assert.False(VpnRelay.LooksLikeWireGuard(keepalive));
        Assert.True(VpnRelay.IsMissingOnServer(HttpStatusCode.NotFound));
        Assert.True(VpnRelay.IsMissingOnServer(HttpStatusCode.UpgradeRequired));
        Assert.False(VpnRelay.IsMissingOnServer(HttpStatusCode.ServiceUnavailable));
    }

    [Fact]
    public async Task Percorso_ColProxyDiSistema_SiRisolveIlProxy_SenzaDiretto()
    {
        var resolved = new List<string>();
        Task<IPAddress[]> Resolve(string host, CancellationToken _)
        {
            resolved.Add(host);
            return Task.FromResult(new[] { IPAddress.Parse(host == "proxy.azienda.example" ? "192.0.2.10" : "198.51.100.7") });
        }
        var address = new Uri("wss://server.example.com:8443/v1/vpn/relay");
        var direct = await VpnRelayRoute.FindAsync(address, null, Resolve);
        Assert.Equal(IPAddress.Parse("198.51.100.7"), direct.ServerIp);
        Assert.Equal(direct.ServerIp, direct.OutsideTunnel);

        var proxy = new WebProxy("http://proxy.azienda.example:3128");
        var through = await VpnRelayRoute.FindAsync(address, proxy, Resolve);
        Assert.Null(through.ServerIp);
        Assert.Equal(IPAddress.Parse("192.0.2.10"), through.OutsideTunnel);
        Assert.Equal(["server.example.com", "proxy.azienda.example"], resolved);
    }
}

/// <summary>Il ponte del Core contro il relay vero di rdpm-sync (in-process, ws:// su 127.0.0.1) e un «WireGuard del server» finto.</summary>
public class ViaHttpsPonteConServerVeroTests : IAsyncLifetime
{
    private sealed class FakeWg : RdpmSync.IWireGuardPeers
    {
        public IReadOnlyCollection<string> ReservedAddresses() => [];
        public Task ApplyAsync(IReadOnlyCollection<RdpmSync.WgPeer> desired, CancellationToken ct = default) => Task.CompletedTask;
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rdpm-relay-e2e-" + Guid.NewGuid().ToString("N"));
    private readonly UdpClient _serverWireGuard = new(new IPEndPoint(IPAddress.Loopback, 0));
    private Microsoft.AspNetCore.Builder.WebApplication _app = null!;
    private string _url = "";

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        var options = new RdpmSync.SyncOptions
        {
            DatabasePath = Path.Combine(_dir, "db.sqlite"),
            ServerHashIterations = 1000,
            VpnServerPublicKey = WireGuardKeys.Generate().PublicKey,
            VpnEndpoint = "vpn.example.com:51820",
            VpnRelayStartupCheck = false, // niente byte di prova alla porta di WireGuard
            VpnRelayTarget = $"127.0.0.1:{((IPEndPoint)_serverWireGuard.Client.LocalEndPoint!).Port}",
        };
        _app = RdpmSync.SyncApp.Build(options, null, "http://127.0.0.1:0", new FakeWg());
        _app.Start();
        _url = _app.Urls.First();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _serverWireGuard.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static byte[] Wg(byte type, int length = 48)
    {
        var data = new byte[length];
        data[0] = type;
        data[8] = 0x5A;
        return data;
    }

    [Fact]
    public async Task DatagrammiNeiDueSensi_AttraversoIlRelayDelServer()
    {
        var relay = new UriBuilder(_url) { Scheme = "ws", Path = VpnRelay.PathOnServer }.Uri;
        using var bridge = new VpnRelayBridge(useSystemProxy: false);
        var local = bridge.Start(relay, null);
        Assert.Equal(IPAddress.Loopback, local.Address);
        using var wireGuard = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); // il WireGuard di questo PC

        // finché il WebSocket non è aperto i datagrammi si scartano: si ripete fino a che arriva
        UdpReceiveResult atServer = default;
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            await wireGuard.SendAsync(Wg(1), local);
            using var wait = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            try
            {
                atServer = await _serverWireGuard.ReceiveAsync(wait.Token);
                break;
            }
            catch (OperationCanceledException)
            {
            }
        }
        Assert.Equal(Wg(1), atServer.Buffer);
        Assert.True(bridge.Connected);

        await _serverWireGuard.SendAsync(Wg(2, 92), atServer.RemoteEndPoint); // la risposta del server
        using var back = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var atPc = await wireGuard.ReceiveAsync(back.Token);
        Assert.Equal(Wg(2, 92), atPc.Buffer);
        Assert.Null(bridge.RelayMissingStatus);
    }

    [Fact]
    public async Task IndirizzoSenzaRelay_404_EIlPonteNonRiprova()
    {
        var wrong = new UriBuilder(_url) { Scheme = "ws", Path = "/v1/vpn/non-esiste" }.Uri;
        using var bridge = new VpnRelayBridge(useSystemProxy: false);
        bridge.Start(wrong, null);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (bridge.RelayMissingStatus is null && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        Assert.Equal(HttpStatusCode.NotFound, bridge.RelayMissingStatus);
        Assert.False(bridge.Connected);
    }
}
