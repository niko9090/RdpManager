using System.Net;
using System.Text.Json;
using RdpManager.Core;
using RdpManager.Vpn;

namespace RdpManager.Tests;

/// <summary>
/// Hairpin NAT: un PC nella LAN del server, col solo nome pubblico, non fa mai l'handshake (il router non rimanda in dentro
/// l'UDP verso il proprio IP pubblico). Il profilo porta anche l'endpoint LAN e il client sceglie quello giusto.
/// </summary>
public class VpnLanEndpointTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly IPAddress[] OnLan = [IPAddress.Parse("192.168.10.50"), IPAddress.Parse("fe80::1")];
    private static readonly IPAddress[] Elsewhere = [IPAddress.Parse("10.0.5.8")];

    private static string ConfWithLan() => VpnTestConf.Conf("LanEndpoint = 192.168.10.117:51820\nAllowedIPs = 10.66.0.0/24\n");

    [Fact]
    public void LanEndpoint_ConfSenzaLan_ResteCompatibile()
    {
        var c = WireGuardConfig.Parse(VpnTestConf.Conf());
        Assert.True(c.IsValid, string.Join(" ", c.Validate()));
        Assert.Equal("", c.LanEndpoint);
        Assert.DoesNotContain("LanEndpoint", c.ToConf());
    }

    [Fact]
    public void LanEndpoint_ConfConLan_SiLeggeESiRiscrive()
    {
        var c = WireGuardConfig.Parse(ConfWithLan());
        Assert.True(c.IsValid, string.Join(" ", c.Validate()));
        Assert.Equal("192.168.10.117:51820", c.LanEndpoint);
        Assert.Equal("203.0.113.5:51820", c.Endpoint);
        Assert.Equal("192.168.10.117:51820", WireGuardConfig.Parse(c.ToConf()).LanEndpoint);
    }

    [Fact]
    public void LanEndpoint_NellaLanDelServer_SiRiconosceDallIndirizzoLocale()
    {
        Assert.True(VpnEndpointChoice.OnServerLan("192.168.10.117:51820", OnLan));
        Assert.False(VpnEndpointChoice.OnServerLan("192.168.10.117:51820", Elsewhere));
        Assert.False(VpnEndpointChoice.OnServerLan("", OnLan));
        Assert.False(VpnEndpointChoice.OnServerLan("nas.local:51820", OnLan));
        Assert.Equal("192.168.10.117:51820", VpnEndpointChoice.Apply(WireGuardConfig.Parse(ConfWithLan()), true).Endpoint);
        Assert.Equal("203.0.113.5:51820", VpnEndpointChoice.Apply(WireGuardConfig.Parse(ConfWithLan()), false).Endpoint);
        Assert.Equal("203.0.113.5:51820", VpnEndpointChoice.Apply(WireGuardConfig.Parse(VpnTestConf.Conf()), true).Endpoint);
    }

    [Fact]
    public void Grant_ConEndpointLan_SiSalvaNelProfilo_ESenzaResteVuoto()
    {
        var key = WireGuardKeys.Generate().PublicKey;
        var withLan = VpnGrant.Parse(JsonDocument.Parse(
            "{\"name\":\"PC\",\"address\":\"10.66.0.5/32\",\"serverPublicKey\":\"" + key + "\",\"endpoint\":\"vpn.example.com:51820\",\"lanEndpoint\":\"192.168.10.117:51820\"}").RootElement);
        Assert.Equal("192.168.10.117:51820", withLan.LanEndpoint);
        var profile = new VpnProfile();
        profile.GenerateKeys();
        VpnProvisioning.Apply(profile, withLan);
        Assert.Equal("192.168.10.117:51820", profile.ToConfig().LanEndpoint);

        var old = VpnGrant.Parse(JsonDocument.Parse(
            "{\"name\":\"PC\",\"address\":\"10.66.0.5/32\",\"serverPublicKey\":\"" + key + "\",\"endpoint\":\"vpn.example.com:51820\"}").RootElement);
        Assert.Equal("", old.LanEndpoint);
    }

    [Fact]
    public void Stato_SenzaHandshake_DiceNonCollegato_EVecchiFileDiStatoRestanoLeggibili()
    {
        var running = new VpnStatus(null, 100, 0, T0.AddSeconds(60)) { StartedUtc = T0 };
        Assert.True(running.ServerUnreachable(T0.AddSeconds(60), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5)));
        Assert.False(new VpnStatus(T0, 1, 1, T0).ServerUnreachable(T0.AddMinutes(1), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5)));

        var roundTrip = VpnStatus.Parse(running.Format());
        Assert.Equal(T0, roundTrip!.StartedUtc);
        var old = VpnStatus.Parse("handshake=0\ntx=1\nrx=2\naggiornato=" + T0.ToFileTimeUtc() + "\n");
        Assert.NotNull(old);
        Assert.Null(old!.StartedUtc);
        Assert.False(old.ServerUnreachable(T0.AddHours(1), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5))); // senza avvio non si sa
    }

    [Fact]
    public void Panoramica_SchedaAccesaMaServerSenzaRisposta_NonCollegata()
    {
        var wg = new AdapterInfo("RdpManager", "RdpManager Tunnel", System.Net.NetworkInformation.NetworkInterfaceType.Unknown, IPAddress.Parse("10.66.0.2"), 32, NetworkKind.WireGuard);
        Assert.True(NetworkOverview.Build([wg]).VpnConnected);
        var bad = NetworkOverview.Build([wg], null, serverUnreachable: true);
        Assert.False(bad.VpnConnected);
        Assert.Contains("NON COLLEGATA", bad.Headline);
        Assert.Contains("non risponde", bad.Headline);
    }
}
