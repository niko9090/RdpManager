using RdpManager.Core;
using RdpManager.Linux.Features;
using RdpManager.Platform.Linux;

namespace RdpManager.Linux.Tests;

/// <summary>
/// Il server trasloca nella sua rete (indirizzo LAN nuovo, <see cref="VpnServerLan"/>) mentre la VPN passa via HTTPS: il
/// ponte non usa l'indirizzo LAN, quindi non si ricollega niente e il collegamento via HTTPS resta. L'indirizzo nuovo si
/// salva e vale quando il tunnel torna in UDP (il supervisore rilegge il profilo a ogni cambio).
/// </summary>
public class IndirizzoDiCasaViaHttpsTests
{
    // Nella stessa /24 dell'indirizzo del PC finto (10.0.0.5): in UDP il tunnel usa l'indirizzo LAN.
    private const string LanBefore = "10.0.0.20:51820";
    private const string LanAfter = "10.0.0.30:51820";

    private static (string Path, VpnProfile Profile) Saved()
    {
        var path = Path.Combine(AppPaths.TestRoot!, "rdpm-vpn-lan-" + Guid.NewGuid().ToString("N") + ".json");
        var profile = FakeLinuxVpnWorld.Profile();
        profile.LanEndpoint = LanBefore;
        profile.LanEndpointAsked = true;
        profile.Save(path);
        return (path, profile);
    }

    [Fact]
    public async Task Nm_ViaHttps_NuovoIndirizzoLan_SiSalvaSenzaToccareIlPonte_EValeTornandoInUdp()
    {
        var w = new FakeLinuxVpnWorld();
        var (path, profile) = Saved();
        var cfg = profile.ToConfig();
        Assert.True((await w.Vpn.ConnectAsync(cfg)).Success);
        Assert.True((await w.Vpn.SwitchAsync(cfg, LinuxVpnPath.Relay)).Success);
        Assert.Equal([LanBefore, "127.0.0.1:40000"], w.Endpoints);
        var calls = w.Runner.Calls.Count;
        var starts = w.Vpn.StartCount;

        var line = await VpnViewModel.FollowServerLanAsync(LanAfter, w.Vpn, path);

        Assert.Equal("", line);
        Assert.Equal(LanAfter, VpnProfile.Load(path).LanEndpoint);
        Assert.DoesNotContain(w.Runner.Calls.Skip(calls), c => c.Contains("import") || c.Contains("delete") || c.Contains(" down"));
        Assert.Equal([LanBefore, "127.0.0.1:40000"], w.Endpoints);
        Assert.Equal(LinuxVpnPath.Relay, w.Vpn.CurrentPath);
        Assert.False(Assert.Single(w.Bridges).Disposed);
        Assert.Equal(starts, w.Vpn.StartCount);           // non è un'accensione: il supervisore non riparte da capo
        Assert.True(w.Active);

        // Quando il supervisore torna in UDP usa il profilo salvato: l'indirizzo LAN nuovo.
        Assert.True((await w.Vpn.SwitchAsync(VpnProfile.Load(path).ToConfig(), LinuxVpnPath.Udp)).Success);
        Assert.Equal(LanAfter, w.Endpoints[^1]);
    }

    [Fact]
    public async Task WgQuick_ViaHttps_NuovoIndirizzoLan_NienteAvvisoENientePassword()
    {
        var w = new FakeLinuxVpnWorld(LinuxVpnBackend.WgQuick);
        var (path, profile) = Saved();
        var cfg = profile.ToConfig();
        Assert.True((await w.Vpn.ConnectAsync(cfg)).Success);
        Assert.True((await w.Vpn.SwitchAsync(cfg, LinuxVpnPath.Relay)).Success);
        var pkexec = w.Pkexec;

        var line = await VpnViewModel.FollowServerLanAsync(LanAfter, w.Vpn, path);

        Assert.Equal("", line);                          // il ponte non usa l'indirizzo LAN: niente da spegnere e riaccendere
        Assert.Equal(pkexec, w.Pkexec);
        Assert.Equal(LanAfter, VpnProfile.Load(path).LanEndpoint);
        Assert.Equal(LinuxVpnPath.Relay, w.Vpn.CurrentPath);
        Assert.Equal("127.0.0.1:40000", w.Endpoints[^1]);
    }

    [Fact]
    public async Task Nm_InUdp_NuovoIndirizzoLan_SiRicollegaComePrima()
    {
        var w = new FakeLinuxVpnWorld();
        var (path, profile) = Saved();
        Assert.True((await w.Vpn.ConnectAsync(profile.ToConfig())).Success);

        var line = await VpnViewModel.FollowServerLanAsync(LanAfter, w.Vpn, path);

        Assert.Contains("nuovo indirizzo", line);
        Assert.Equal([LanBefore, LanAfter], w.Endpoints);
        Assert.Equal(LinuxVpnPath.Udp, w.Vpn.CurrentPath);
    }

    [Fact]
    public async Task WgQuick_InUdp_NuovoIndirizzoLan_AvvisaSenzaChiedereLaPassword()
    {
        var w = new FakeLinuxVpnWorld(LinuxVpnBackend.WgQuick);
        var (path, profile) = Saved();
        Assert.True((await w.Vpn.ConnectAsync(profile.ToConfig())).Success);
        var pkexec = w.Pkexec;

        var line = await VpnViewModel.FollowServerLanAsync(LanAfter, w.Vpn, path);

        Assert.Contains("spegni e riaccendi", line);
        Assert.Equal(pkexec, w.Pkexec);
        Assert.Equal(LanAfter, VpnProfile.Load(path).LanEndpoint);
    }
}
