using System.Net;
using System.Text;
using RdpManager.Core;

namespace RdpManager.Tests;

/// <summary>
/// Il server può traslocare su un'altra macchina della sua rete: con l'elenco dei PC (<c>GET v1/vpn/overview</c>) pubblica
/// l'indirizzo che ha adesso, e il profilo già registrato lo segue senza registrarsi di nuovo.
/// </summary>
public class IndirizzoDiCasaDalServerTests
{
    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private const string Devices = "\"devices\":[{\"name\":\"Casa\",\"address\":\"10.66.0.2\",\"connected\":true,\"lastContact\":null}]";

    private static readonly string ServerKey = WireGuardKeys.Generate().PublicKey;

    /// <summary>Un profilo completo, come dopo la registrazione, salvato in una cartella temporanea.</summary>
    private static (string Dir, string Path, VpnProfile Profile) Registered(string lanEndpoint)
    {
        var dir = Path.Combine(Path.GetTempPath(), "rdpm-vpn-lan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "vpn.json");
        var p = new VpnProfile
        {
            Address = "10.66.0.5/32", ServerPublicKey = ServerKey, Endpoint = "vpn.example.com:51820",
            LanEndpoint = lanEndpoint, LanEndpointAsked = true, PcName = "Ufficio", Dns = "10.66.0.1", AutoConnect = false,
        };
        p.GenerateKeys();
        p.Save(path);
        return (dir, path, p);
    }

    [Theory]
    [InlineData("192.168.1.170:51820", "192.168.1.170:51820")]
    [InlineData("  192.168.1.170:51820\n", "192.168.1.170:51820")]
    [InlineData("10.0.0.1:1", "10.0.0.1:1")]
    public void Un_indirizzo_valido_si_tiene_ripulito(string text, string expected)
    {
        Assert.Equal(expected, VpnServerLan.Normalize(text));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("192.168.1.170")]
    [InlineData("192.168.1.170:0")]
    [InlineData("192.168.1.170:70000")]
    [InlineData("192.168.1:51820")]
    [InlineData("192.168.1.256:51820")]
    [InlineData("192.168.01.170:51820")]
    [InlineData("casa.example:51820")]
    [InlineData("127.0.0.1:51820")]
    [InlineData("0.0.0.0:51820")]
    [InlineData("fe80::1:51820")]
    public void Un_indirizzo_non_valido_vale_come_assente(string? text)
    {
        Assert.Equal("", VpnServerLan.Normalize(text));
    }

    [Fact]
    public async Task L_elenco_dei_PC_porta_l_indirizzo_del_server_nella_sua_rete()
    {
        var handler = new FakeHandler(_ => Json("{\"network\":\"10.66.0.0/24\",\"lanEndpoint\":\"192.168.1.170:51820\"," + Devices + "}"));
        using var client = new VpnDashboardClient("https://sync.example.com:8443", handler);

        var overview = await client.GetOverviewAsync("tok");

        Assert.Equal("192.168.1.170:51820", overview.LanEndpoint);
        Assert.Single(overview.Devices);
        Assert.Single(await client.GetDevicesAsync("tok")); // l'elenco di sempre non cambia
    }

    [Theory]
    [InlineData("")]                                        // server più vecchio: il campo non c'è
    [InlineData("\"lanEndpoint\":\"\",")]
    [InlineData("\"lanEndpoint\":null,")]
    [InlineData("\"lanEndpoint\":51820,")]
    [InlineData("\"lanEndpoint\":\"casa.example:51820\",")]
    public async Task Senza_un_indirizzo_valido_l_elenco_arriva_lo_stesso(string extra)
    {
        var handler = new FakeHandler(_ => Json("{" + extra + Devices + "}"));
        using var client = new VpnDashboardClient("https://sync.example.com", handler);

        var overview = await client.GetOverviewAsync("tok");

        Assert.Equal("", overview.LanEndpoint);
        Assert.Single(overview.Devices);
    }

    [Fact]
    public void Il_server_ha_traslocato_il_profilo_prende_l_indirizzo_nuovo_e_nient_altro()
    {
        var (dir, path, before) = Registered("192.168.1.199:51820");
        try
        {
            var followed = VpnServerLan.Follow("192.168.1.170:51820", path);

            Assert.NotNull(followed);
            Assert.Equal("192.168.1.170:51820", followed!.LanEndpoint);
            var saved = VpnProfile.Load(path);
            Assert.Equal("192.168.1.170:51820", saved.LanEndpoint);
            Assert.True(saved.LanEndpointAsked);
            // Chiave, indirizzo VPN, endpoint pubblico, server, nome e opzioni restano quelli di prima.
            Assert.Equal(before.PrivateKeyProtected, saved.PrivateKeyProtected);
            Assert.Equal(before.PublicKey, saved.PublicKey);
            Assert.Equal(before.Address, saved.Address);
            Assert.Equal(before.Endpoint, saved.Endpoint);
            Assert.Equal(before.ServerPublicKey, saved.ServerPublicKey);
            Assert.Equal(before.PcName, saved.PcName);
            Assert.Equal(before.Dns, saved.Dns);
            Assert.False(saved.AutoConnect);
            Assert.Equal("192.168.1.170:51820", saved.ToConfig().LanEndpoint);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Un_profilo_registrato_senza_indirizzo_di_casa_lo_riceve()
    {
        var (dir, path, _) = Registered("");
        try
        {
            Assert.Equal("192.168.1.170:51820", VpnServerLan.Follow("192.168.1.170:51820", path)?.LanEndpoint);
            Assert.Equal("192.168.1.170:51820", VpnProfile.Load(path).LanEndpoint);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("192.168.1.199:51820")] // è già quello
    [InlineData("")]                    // il server non lo pubblica
    [InlineData(null)]
    [InlineData("casa.example:51820")]  // non valido
    public void Niente_da_cambiare_il_file_non_si_riscrive(string? published)
    {
        var (dir, path, _) = Registered("192.168.1.199:51820");
        try
        {
            var written = File.GetLastWriteTimeUtc(path);
            var text = File.ReadAllText(path);

            Assert.Null(VpnServerLan.Follow(published, path));

            Assert.Equal(text, File.ReadAllText(path));
            Assert.Equal(written, File.GetLastWriteTimeUtc(path));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Un_PC_non_ancora_registrato_non_si_tocca()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rdpm-vpn-lan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "vpn.json");
            Assert.Null(VpnServerLan.Follow("192.168.1.170:51820", path)); // nessun profilo
            Assert.False(File.Exists(path));

            var half = new VpnProfile();
            half.GenerateKeys(); // chiavi senza indirizzo né server
            half.Save(path);
            Assert.Null(VpnServerLan.Follow("192.168.1.170:51820", path));
            Assert.Equal("", VpnProfile.Load(path).LanEndpoint);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
