using RdpManager.Core;
using RdpManager.Linux.Features;
using RdpManager.Platform.Linux;

namespace RdpManager.Linux.Tests;

/// <summary>
/// La riconferma su Linux: con un indirizzo nuovo dal server, NetworkManager reimporta il tunnel acceso nello stesso modo di
/// adesso (UDP o via HTTPS, senza password); con wg-quick lo riaccende il supervisore al giro dopo (due richieste della
/// password, dentro il suo pacchetto), e solo senza supervisore o col pacchetto finito si avvisa. Spento resta spento.
/// </summary>
public class RiconfermaLinuxTests
{
    private const string NewAddress = "10.66.0.9/32";

    /// <summary>L'esito di una riconferma con l'indirizzo nuovo (il profilo è quello già salvato, con l'indirizzo cambiato).</summary>
    private static VpnReconfirmResult Moved(VpnProfile before)
    {
        var after = VpnProfile.Load(Save(before));
        after.Address = NewAddress;
        return new VpnReconfirmResult(VpnReconfirmChange.Address, after);
    }

    private static string Save(VpnProfile profile)
    {
        var path = Path.Combine(AppPaths.TestRoot!, "rdpm-vpn-riconferma-" + Guid.NewGuid().ToString("N") + ".json");
        profile.Save(path);
        return path;
    }

    [Fact]
    public async Task Nm_InUdp_IndirizzoNuovo_SiReimportaSubito_SenzaPassword()
    {
        var w = new FakeLinuxVpnWorld();
        var profile = FakeLinuxVpnWorld.Profile();
        Assert.True((await w.Vpn.ConnectAsync(profile.ToConfig())).Success);
        var starts = w.Vpn.StartCount;

        var line = await VpnViewModel.ApplyReconfirmAsync(Moved(profile), w.Vpn);

        Assert.Contains("10.66.0.9", line);
        Assert.Equal(["10.66.0.2/32", NewAddress], w.Addresses);
        Assert.Equal(FakeLinuxVpnWorld.Udp, w.Endpoints[^1]);
        Assert.Equal(LinuxVpnPath.Udp, w.Vpn.CurrentPath);
        Assert.Equal(starts + 1, w.Vpn.StartCount);       // conta come accensione: il supervisore la controlla da vicino
        Assert.Equal(0, w.Pkexec);
    }

    [Fact]
    public async Task Nm_ViaHttps_IndirizzoNuovo_RestaViaHttps()
    {
        var w = new FakeLinuxVpnWorld();
        var profile = FakeLinuxVpnWorld.Profile();
        var cfg = profile.ToConfig();
        Assert.True((await w.Vpn.ConnectAsync(cfg)).Success);
        Assert.True((await w.Vpn.SwitchAsync(cfg, LinuxVpnPath.Relay)).Success);

        var line = await VpnViewModel.ApplyReconfirmAsync(Moved(profile), w.Vpn);

        Assert.Contains("10.66.0.9", line);
        Assert.Equal(NewAddress, w.Addresses[^1]);
        Assert.Equal("127.0.0.1:40001", w.Endpoints[^1]); // un ponte nuovo, non l'UDP che la rete blocca
        Assert.Equal(LinuxVpnPath.Relay, w.Vpn.CurrentPath);
        Assert.True(w.Bridges[0].Disposed);
        Assert.False(w.Bridges[1].Disposed);
    }

    [Fact]
    public async Task Nm_ViaHttps_IlPonteNuovoNonSiApre_SiRiaccendeInUdpColProfiloNuovo()
    {
        var w = new FakeLinuxVpnWorld();
        var profile = FakeLinuxVpnWorld.Profile();
        var cfg = profile.ToConfig();
        await w.Vpn.ConnectAsync(cfg);
        Assert.True((await w.Vpn.SwitchAsync(cfg, LinuxVpnPath.Relay)).Success);
        w.BridgesOpen = false;

        var line = await VpnViewModel.ApplyReconfirmAsync(Moved(profile), w.Vpn);

        Assert.Contains("10.66.0.9", line);
        Assert.Equal(NewAddress, w.Addresses[^1]);       // col vecchio indirizzo il server scarterebbe i pacchetti
        Assert.Equal(FakeLinuxVpnWorld.Udp, w.Endpoints[^1]);
        Assert.Equal(LinuxVpnPath.Udp, w.Vpn.CurrentPath); // poi il supervisore riprova il collegamento via HTTPS
    }

    [Fact]
    public async Task WgQuick_IndirizzoNuovo_AvvisaSenzaChiedereLaPassword()
    {
        var w = new FakeLinuxVpnWorld(LinuxVpnBackend.WgQuick);
        var profile = FakeLinuxVpnWorld.Profile();
        Assert.True((await w.Vpn.ConnectAsync(profile.ToConfig())).Success);
        var pkexec = w.Pkexec;

        var line = await VpnViewModel.ApplyReconfirmAsync(Moved(profile), w.Vpn);

        Assert.Contains("spegni e riaccendi", line);
        Assert.Contains("10.66.0.9", line);
        Assert.Equal(pkexec, w.Pkexec);
        Assert.Equal(["10.66.0.2/32"], w.Addresses);
    }

    [Theory]
    [InlineData(LinuxVpnBackend.NetworkManager)]
    [InlineData(LinuxVpnBackend.WgQuick)]
    public async Task VpnSpenta_NonSiAccende(LinuxVpnBackend backend)
    {
        var w = new FakeLinuxVpnWorld(backend);
        var line = await VpnViewModel.ApplyReconfirmAsync(Moved(FakeLinuxVpnWorld.Profile()), w.Vpn);
        Assert.Equal("", line);                          // il profilo nuovo vale dalla prossima accensione
        Assert.Empty(w.Addresses);
        Assert.False(w.Active);
    }

    [Fact]
    public async Task SoloIlNomeONienteDiNuovo_IlTunnelNonSiTocca()
    {
        var w = new FakeLinuxVpnWorld();
        var profile = FakeLinuxVpnWorld.Profile();
        await w.Vpn.ConnectAsync(profile.ToConfig());
        var calls = w.Runner.Calls.Count;

        Assert.Equal("", await VpnViewModel.ApplyReconfirmAsync(new VpnReconfirmResult(VpnReconfirmChange.Name, profile), w.Vpn));
        Assert.Equal("", await VpnViewModel.ApplyReconfirmAsync(VpnReconfirmResult.Nothing, w.Vpn));
        Assert.Equal(calls, w.Runner.Calls.Count);
    }

    [Fact]
    public async Task DallaRiconfermaAlTunnel_ConLOrologioFinto()
    {
        var w = new FakeLinuxVpnWorld();
        var profile = FakeLinuxVpnWorld.Profile();
        var path = Save(profile);
        Assert.True((await w.Vpn.ConnectAsync(profile.ToConfig())).Success);
        var now = FakeLinuxVpnWorld.Start;
        var sent = new List<string>();
        var reconfirm = new VpnReconfirm(() => true, (name, key, address, _, _) =>
            {
                sent.Add(address);
                return Task.FromResult(new VpnGrant(name, NewAddress, profile.ServerPublicKey, FakeLinuxVpnWorld.Udp,
                    "10.66.0.0/24", "", 25));
            }, () => path, () => now, w.Log.Add);
        w.Vpn.Started += reconfirm.VpnStarted;

        now = now.AddSeconds(59);
        Assert.Equal("", await VpnViewModel.ApplyReconfirmAsync(await reconfirm.TickAsync(), w.Vpn));
        Assert.Empty(sent);
        now = now.AddSeconds(1);
        var line = await VpnViewModel.ApplyReconfirmAsync(await reconfirm.TickAsync(), w.Vpn);

        Assert.Equal(["10.66.0.2"], sent);
        Assert.Contains("10.66.0.9", line);
        Assert.Equal(NewAddress, VpnProfile.Load(path).Address);
        Assert.Equal(NewAddress, w.Addresses[^1]);
        Assert.Equal(now.AddMinutes(1), reconfirm.NextUtc); // riacceso: si riconferma un minuto dopo

        now = now.AddMinutes(1);
        Assert.Equal("", await VpnViewModel.ApplyReconfirmAsync(await reconfirm.TickAsync(), w.Vpn));
        Assert.Equal(["10.66.0.2", "10.66.0.9"], sent);
        Assert.Equal(2, w.Addresses.Count);              // stesso indirizzo: niente di nuovo
    }

    // La riconferma non dipende dal tunnel: il giro di controllo la fa per prima, con un blocco di errori suo.

    [Fact]
    public async Task PcToltoDalServer_NessunModoRisponde_LaRiconfermaParteDopoUnMinuto_EPoiAlmenoOgniQuindici()
    {
        var w = new FakeLinuxVpnWorld { Works = _ => false }; // il server non conosce più la chiave: niente handshake da nessuna parte
        var profile = FakeLinuxVpnWorld.Profile();
        var path = Save(profile);
        var sent = new List<DateTime>();
        var reconfirm = new VpnReconfirm(() => true, (name, _, _, _, _) =>
            {
                sent.Add(w.Now);
                return Task.FromResult(new VpnGrant(name, profile.Address, profile.ServerPublicKey, FakeLinuxVpnWorld.Udp,
                    "10.66.0.0/24", "", 25)); // rientra con lo stesso indirizzo
            }, () => path, () => w.Now, w.Log.Add);
        w.Vpn.Started += reconfirm.VpnStarted; // come nell'app: ogni accensione la anticipa a un minuto dopo
        var round = new LinuxVpnWatchRound(w.Auto(profile), () => w.Vpn, reconfirm, null, _ => { }, w.Log.Add);

        var end = FakeLinuxVpnWorld.Start.AddMinutes(40);
        while (w.Now <= end)
            w.Now += await round.RunAsync();

        Assert.NotEmpty(sent);
        Assert.InRange(sent[0], FakeLinuxVpnWorld.Start.AddMinutes(1), FakeLinuxVpnWorld.Start.AddMinutes(2));
        foreach (var (before, after) in sent.Zip(sent.Skip(1).Append(end)))
            Assert.True(after - before <= VpnReconfirm.Interval + LinuxVpnAutoConnector.SlowCheck, $"{before:T} → {after:T}");
        Assert.Equal(0, w.Pkexec);
        Assert.Equal(profile.Address, VpnProfile.Load(path).Address);
    }

    [Fact]
    public async Task SupervisoreCheFallisceAOgniGiro_LaRiconfermaParteAUnMinuto_EPoiOgniQuindici()
    {
        var w = new FakeLinuxVpnWorld();
        var profile = FakeLinuxVpnWorld.Profile();
        var path = Save(profile);
        var sent = new List<DateTime>();
        var reconfirm = new VpnReconfirm(() => true, (name, _, _, _, _) =>
            {
                sent.Add(w.Now);
                return Task.FromResult(new VpnGrant(name, profile.Address, profile.ServerPublicKey, FakeLinuxVpnWorld.Udp,
                    "10.66.0.0/24", "", 25));
            }, () => path, () => w.Now, w.Log.Add);
        var broken = new LinuxVpnAutoConnector(w.Vpn, () => throw new IOException("profilo illeggibile"), () => true, () => w.Now);
        var log = new List<string>();
        var round = new LinuxVpnWatchRound(broken, () => w.Vpn, reconfirm, null, _ => { }, log.Add, utcNow: () => w.Now);

        while (w.Now <= FakeLinuxVpnWorld.Start.AddMinutes(17))
            w.Now += await round.RunAsync();

        Assert.Equal([FakeLinuxVpnWorld.Start.AddMinutes(1), FakeLinuxVpnWorld.Start.AddMinutes(16)], sent);
        // Lo stesso errore a ogni giro: nel registro una volta ogni 15 minuti (al primo giro e al sedicesimo).
        Assert.Equal(2, log.Count(l => l.Contains("profilo illeggibile")));
    }

    [Fact]
    public async Task WgQuick_IndirizzoNuovo_IlSupervisoreRiaccendeIlTunnelAlGiroDopo()
    {
        var w = new FakeLinuxVpnWorld(LinuxVpnBackend.WgQuick);
        var profile = FakeLinuxVpnWorld.Profile();
        var auto = w.Auto(profile);
        Assert.True((await w.Vpn.ConnectAsync(profile.ToConfig())).Success);
        await w.RunUntilAsync(auto, 60);
        var pkexec = w.Pkexec;

        var moved = Moved(profile);
        Assert.Equal("", await VpnViewModel.ApplyReconfirmAsync(moved, w.Vpn, default, auto)); // niente avviso: ci pensa il supervisore
        Assert.Equal(pkexec, w.Pkexec);
        profile.Address = NewAddress; // il profilo salvato dalla riconferma, letto dal supervisore
        var notices = await w.RunUntilAsync(auto, (w.Now - FakeLinuxVpnWorld.Start).TotalSeconds);

        Assert.Equal(["10.66.0.2/32", NewAddress], w.Addresses);
        Assert.Equal(pkexec + 2, w.Pkexec);                        // wg-quick down e up
        Assert.Equal(["VPN aggiornata: il server ha dato a questo PC l'indirizzo " + moved.PcAddress + "."], notices);
        Assert.Contains("10.66.0.9", moved.PcAddress);
        Assert.True(w.Active);
    }

    [Fact]
    public async Task WgQuick_IndirizzoNuovo_ColPacchettoFinito_AvvisaUnaVolta_EPoiLoFaAlRinnovo()
    {
        // l'UDP non passa: il supervisore ha già speso una richiesta della password per il passaggio via HTTPS
        var w = new FakeLinuxVpnWorld(LinuxVpnBackend.WgQuick) { Works = FakeLinuxVpnWorld.IsRelay };
        var profile = FakeLinuxVpnWorld.Profile();
        var auto = w.Auto(profile);
        Assert.True((await w.Vpn.ConnectAsync(profile.ToConfig())).Success);
        await w.RunUntilAsync(auto, 120);
        Assert.Equal(2, w.Pkexec);

        auto.RequestReapply(NewAddress);
        profile.Address = NewAddress;
        var notices = await w.RunUntilAsync(auto, 1800);
        Assert.Equal([LinuxVpnAutoConnector.ReapplyNotice(NewAddress)], notices); // una volta sola
        Assert.Equal(2, w.Pkexec);

        // un'ora dopo l'ultima richiesta il pacchetto si rinnova: il tunnel si riaccende col profilo nuovo
        notices = await w.RunUntilAsync(auto, 3800);
        Assert.Contains(NewAddress, w.Addresses);
        Assert.Contains("VPN aggiornata: il server ha dato a questo PC l'indirizzo 10.66.0.9/32.", notices);
    }
}
