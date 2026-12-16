using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using RdpManager.Core;
using RdpManager.Linux.Features;
using RdpManager.Platform.Linux;

namespace RdpManager.Linux.Tests;

/// <summary>
/// La VPN su Linux non si arrende (1.26.2): niente tetto alle riaccensioni con NetworkManager (attese 1, 2, 5, 15 minuti),
/// con wg-quick due richieste della password per «pacchetto» (rinnovato al cambio di rete, dopo un'ora e con «Ricollega»),
/// l'IP del server cambiato con un solo «wg set», il profilo nuovo della riconferma rimesso dal supervisore, i tempi massimi
/// dei comandi, lo spegnimento che non aspetta la password, la prova TCP quando il ping non si può fare.
/// </summary>
public class VpnNonSiArrendeTests
{
    private static List<double> Gaps(IReadOnlyList<DateTime> times) =>
        times.Zip(times.Skip(1)).Select(p => (p.Second - p.First).TotalMinutes).ToList();

    /// <summary>Adesso, in secondi dall'inizio: con <see cref="FakeLinuxVpnWorld.RunUntilAsync"/> fa girare un controllo subito.</summary>
    private static double Elapsed(FakeLinuxVpnWorld w) => (w.Now - FakeLinuxVpnWorld.Start).TotalSeconds;

    [Fact]
    public async Task NetworkManager_DieciAccensioniFallite_IlSupervisoreRiprovaAncora_Dopo1_2_5_15Minuti()
    {
        var w = new FakeLinuxVpnWorld { UpFails = true };
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());

        var notices = await w.RunUntilAsync(auto, 3 * 3600);

        Assert.True(w.UpTimes.Count >= 10, $"accensioni provate: {w.UpTimes.Count}");
        Assert.True(auto.Failures >= 10);
        var gaps = Gaps(w.UpTimes);
        Assert.Equal([1, 2, 5, 15], gaps.Take(4));
        Assert.All(gaps.Skip(3), g => Assert.Equal(15, g)); // poi ogni 15 minuti, per sempre
        Assert.Contains(notices, n => n.StartsWith("VPN non collegata", StringComparison.Ordinal) && n.EndsWith("Riprovo fra 15 minuti.", StringComparison.Ordinal));
        Assert.DoesNotContain(notices, n => n.Contains("Ricollega", StringComparison.Ordinal)); // con NetworkManager niente pulsante
        Assert.False(auto.WaitingForUser);

        // l'ultima prova è di meno di 15 minuti fa: ce n'è ancora un'altra
        var last = w.UpTimes[^1];
        await w.RunUntilAsync(auto, (last - FakeLinuxVpnWorld.Start).TotalSeconds + 15 * 60);
        Assert.Equal(last.AddMinutes(15), w.UpTimes[^1]);
    }

    [Fact]
    public async Task NetworkManager_AccesaAManoDopoIFallimenti_ESorvegliataDiNuovo()
    {
        var w = new FakeLinuxVpnWorld { UpFails = true };
        var profile = FakeLinuxVpnWorld.Profile();
        var auto = w.Auto(profile);
        await w.RunUntilAsync(auto, 3600);
        Assert.True(auto.Failures >= 5);

        // accesa dal pannello: il conto si azzera e il supervisore la segue (l'UDP non risponde: passa via HTTPS)
        w.UpFails = false;
        w.Works = FakeLinuxVpnWorld.IsRelay;
        Assert.True((await w.Vpn.ConnectAsync(profile.ToConfig())).Success);
        var notices = await w.RunUntilAsync(auto, 3600 + 120);
        Assert.Equal(0, auto.Failures);
        Assert.True(FakeLinuxVpnWorld.IsRelay(w.Endpoints[^1]));
        Assert.Contains("VPN collegata via HTTPS: la rete blocca WireGuard.", notices);

        // se poi cade, si riaccende subito (non dopo i 15 minuti di prima)
        w.Active = false;
        var before = w.UpTimes.Count;
        await w.RunUntilAsync(auto, 3600 + 240);
        Assert.True(w.UpTimes.Count > before);
        Assert.True(w.Active);
    }

    [Fact]
    public async Task NetworkManager_AccensioneFallita_ColCambioDiReteSiRiprovaSubito()
    {
        var w = new FakeLinuxVpnWorld { UpFails = true };
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());
        await w.RunUntilAsync(auto, 10 * 60); // 0, 1, 3, 8 minuti: la prossima a 23
        Assert.Equal(4, w.UpTimes.Count);

        w.Network = new([IPAddress.Parse("10.20.0.7")], [IPAddress.Parse("10.20.0.1")]);
        w.UpFails = false;
        await w.RunUntilAsync(auto, 11 * 60);
        Assert.Equal(5, w.UpTimes.Count);
        Assert.True(w.UpTimes[^1] < FakeLinuxVpnWorld.Start.AddMinutes(12));
        Assert.True(w.Active);
        Assert.Contains(w.Log, l => l.Contains("la rete è cambiata: riprovo subito", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WgQuick_PacchettoFinito_RicollegaRiprovaSubito_EDopoUnOraRiprovaDaSolo()
    {
        var w = new FakeLinuxVpnWorld(LinuxVpnBackend.WgQuick) { UpFails = true };
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());

        var notices = await w.RunUntilAsync(auto, 600);
        Assert.Equal(2, w.Pkexec);                                   // due richieste della password, poi basta
        Assert.Single(notices, n => n.EndsWith(LinuxVpnAutoConnector.StoppedNotice, StringComparison.Ordinal));
        Assert.True(auto.WaitingForUser);

        // «Ricollega»: subito un'altra prova, con un pacchetto nuovo
        auto.RetryNow();
        notices = await w.RunUntilAsync(auto, Elapsed(w));
        Assert.Equal(3, w.Pkexec);
        Assert.Contains(w.Log, l => l.Contains("«Ricollega»: riprovo subito", StringComparison.Ordinal));
        notices = await w.RunUntilAsync(auto, Elapsed(w) + 600);
        Assert.Equal(4, w.Pkexec);
        Assert.Single(notices, n => n.EndsWith(LinuxVpnAutoConnector.StoppedNotice, StringComparison.Ordinal));

        // la password annullata non ferma per sempre: un'ora dopo l'ultima richiesta si riprova da solo, e stavolta va
        w.UpFails = false;
        var stoppedAt = w.UpTimes[^1];
        await w.RunUntilAsync(auto, (stoppedAt - FakeLinuxVpnWorld.Start).TotalSeconds + 3500);
        Assert.Equal(4, w.Pkexec);
        notices = await w.RunUntilAsync(auto, (stoppedAt - FakeLinuxVpnWorld.Start).TotalSeconds + 3700);
        Assert.Equal(5, w.Pkexec);
        Assert.True(w.Active);
        Assert.False(auto.WaitingForUser);
        Assert.Contains("VPN collegata.", notices);
    }

    [Fact]
    public async Task WgQuick_PacchettoFinito_IlCambioDiReteRiprovaSubito()
    {
        var w = new FakeLinuxVpnWorld(LinuxVpnBackend.WgQuick) { UpFails = true };
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());
        await w.RunUntilAsync(auto, 600);
        Assert.Equal(2, w.Pkexec);
        Assert.True(auto.WaitingForUser);

        w.Network = new([IPAddress.Parse("10.20.0.7")], [IPAddress.Parse("10.20.0.1")]);
        w.UpFails = false;
        await w.RunUntilAsync(auto, Elapsed(w));
        Assert.Equal(3, w.Pkexec);
        Assert.True(w.Active);
        Assert.False(auto.WaitingForUser);
    }

    [Fact]
    public async Task WgQuick_IlServerCambiaIndirizzo_UnSoloWgSet_ENienteViaHttps()
    {
        var resolver = new FakeEndpointResolver();
        var w = new FakeLinuxVpnWorld(LinuxVpnBackend.WgQuick, resolver: resolver);
        var serverIp = "203.0.113.7";
        resolver.Answer = (h, _) => FakeEndpointResolver.From(h, serverIp, VpnAddressSource.Network);
        w.Works = e => e == serverIp + ":51820";
        var profile = FakeLinuxVpnWorld.Profile();
        var auto = w.Auto(profile);
        Assert.True((await w.Vpn.ConnectAsync(profile.ToConfig())).Success);
        await w.RunUntilAsync(auto, 120);
        Assert.Equal(["203.0.113.7:51820"], w.Endpoints);

        serverIp = "203.0.113.9"; // il server ha cambiato indirizzo: il vecchio non risponde più
        await w.RunUntilAsync(auto, 400);

        var sets = w.Runner.Calls.Where(c => c.StartsWith("pkexec wg set", StringComparison.Ordinal)).ToList();
        Assert.Single(sets);
        Assert.EndsWith("endpoint 203.0.113.9:51820", sets[0]);
        Assert.Equal("203.0.113.9:51820", w.Endpoints[^1]);
        Assert.Empty(w.Bridges);                                     // non è passata via HTTPS
        Assert.Equal(2, w.Pkexec);                                   // l'accensione a mano e il cambio dell'endpoint
        Assert.Contains(w.Log, l => l.Contains("ha cambiato indirizzo (203.0.113.7 → 203.0.113.9)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WgQuick_IndirizzoUguale_NessunWgSet_SiPassaViaHttps()
    {
        var resolver = new FakeEndpointResolver();
        var w = new FakeLinuxVpnWorld(LinuxVpnBackend.WgQuick, resolver: resolver) { Works = FakeLinuxVpnWorld.IsRelay };
        var profile = FakeLinuxVpnWorld.Profile();
        var auto = w.Auto(profile);
        Assert.True((await w.Vpn.ConnectAsync(profile.ToConfig())).Success);
        await w.RunUntilAsync(auto, 200);
        Assert.DoesNotContain(w.Runner.Calls, c => c.StartsWith("pkexec wg set", StringComparison.Ordinal) && !c.Contains("127.0.0.1", StringComparison.Ordinal));
        Assert.True(FakeLinuxVpnWorld.IsRelay(w.Endpoints[^1]));
    }

    [Fact]
    public async Task WgQuick_TempoMassimoDiPkexec_LaRichiestaAppesaSiChiude()
    {
        var runner = new HangingRunner();
        var log = new List<string>();
        var vpn = runner.Vpn(log, pkexecTimeout: TimeSpan.FromMilliseconds(300));
        var watch = Stopwatch.StartNew();

        var r = await vpn.ConnectAsync(FakeLinuxVpnWorld.Profile().ToConfig()).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.False(r.Success);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20));
        Assert.True(runner.Cancelled >= 1);                          // il runner vero lo ferma con tutto l'albero dei processi
        Assert.Contains(log, l => l.StartsWith("VPN: la richiesta della password è rimasta senza risposta per 0", StringComparison.Ordinal)
                                  && l.EndsWith("3 s: l'ho chiusa.", StringComparison.Ordinal));
        Assert.Equal(TimeSpan.FromMinutes(2), LinuxWireGuard.PkexecTimeout);
        Assert.Equal(TimeSpan.FromSeconds(30), LinuxWireGuard.CommandTimeout);
    }

    [Fact]
    public async Task TempoMassimoDegliAltriComandi_IpAppesoSiFerma()
    {
        var runner = new HangingRunner { HangOn = "ip" };
        var log = new List<string>();
        var vpn = runner.Vpn(log, commandTimeout: TimeSpan.FromMilliseconds(200));
        Assert.False(await vpn.IsConnectedAsync().WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Contains(log, l => l.StartsWith("VPN: «ip» non ha risposto entro 0", StringComparison.Ordinal)
                                  && l.EndsWith("2 s: l'ho fermato.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Spegni_NonAspettaLaRichiestaDellaPasswordAperta()
    {
        var runner = new HangingRunner();
        var log = new List<string>();
        var vpn = runner.Vpn(log, pkexecTimeout: TimeSpan.FromMinutes(10));
        var connecting = vpn.ConnectAsync(FakeLinuxVpnWorld.Profile().ToConfig());
        await runner.Hanging.Task.WaitAsync(TimeSpan.FromSeconds(20)); // la richiesta della password è aperta

        var watch = Stopwatch.StartNew();
        var off = await vpn.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(off.Success);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20));
        Assert.True(vpn.StoppedByUser);

        var r = await connecting.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(r.Success);
        Assert.Equal(LinuxWireGuard.InterruptedMessage, r.Message);
        Assert.Contains(log, l => l.Contains("operazione interrotta dallo spegnimento", StringComparison.Ordinal));
        Assert.Contains(runner.Calls, c => c.StartsWith("pkexec wg-quick down", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PingImpossibile_DallaTerzaVoltaSiProvaLaPortaTcpDelServerNelTunnel()
    {
        var probes = new List<(IPAddress Address, int Port)>();
        bool? ping = null;
        bool? probe = true;
        var runner = new RecordingRunner((file, _) => file == "wg" ? new ProcessResult(1, "", "Operation not permitted") : new ProcessResult(0, "", ""));
        var vpn = new LinuxWireGuard(runner, Path.Combine(AppPaths.TestRoot!, "probe-" + Guid.NewGuid().ToString("N") + ".conf"),
            LinuxVpnBackend.WgQuick, ping: (_, _, _) => Task.FromResult(ping),
            probe: (a, port, _, _) =>
            {
                probes.Add((a, port));
                return Task.FromResult(probe);
            });
        var config = FakeLinuxVpnWorld.Profile().ToConfig();
        var since = DateTime.UtcNow;

        Assert.Null(await vpn.RespondsAsync(config, since));
        Assert.Null(await vpn.RespondsAsync(config, since));
        Assert.Empty(probes);
        Assert.True(await vpn.RespondsAsync(config, since));
        Assert.Equal([(IPAddress.Parse(VpnDefaults.ServerAddress), LinuxWireGuard.ProbePort)], probes);
        probe = false;
        Assert.False(await vpn.RespondsAsync(config, since));        // nessuna risposta in tempo: non risponde

        // il ping torna: vale il ping, e il conto riparte da capo
        ping = true;
        Assert.True(await vpn.RespondsAsync(config, since));
        ping = null;
        Assert.Null(await vpn.RespondsAsync(config, since));
        Assert.Equal(2, probes.Count);
    }

    [Fact]
    public async Task ProvaTcp_RispostaORifiutoDiconoCheIlServerCe()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            Assert.True(await LinuxWireGuard.ProbeTcpAsync(IPAddress.Loopback, port, TimeSpan.FromSeconds(10), default));
        }
        finally
        {
            listener.Stop();
        }
        // porta chiusa: il rifiuto è una risposta (attraverso il tunnel arriva solo se il tunnel porta)
        Assert.True(await LinuxWireGuard.ProbeTcpAsync(IPAddress.Loopback, port, TimeSpan.FromSeconds(10), default));
    }

    [Fact]
    public async Task NetworkManager_DaVerificare_DopoCinqueMinutiProvaIlModoDopo_AlMassimoOgniQuindici()
    {
        var w = new FakeLinuxVpnWorld { Ping = () => null };        // né handshake né ping: non si sa se risponde
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());

        await w.RunUntilAsync(auto, 4 * 60);
        Assert.Single(w.Endpoints);                                  // prima dei 5 minuti non si cambia niente
        await w.RunUntilAsync(auto, 7 * 60);
        Assert.Equal(2, w.Endpoints.Count);
        Assert.True(FakeLinuxVpnWorld.IsRelay(w.Endpoints[^1]));
        Assert.Contains(w.Log, l => l.Contains("non riesco a verificare che il tunnel risponda", StringComparison.Ordinal));

        await w.RunUntilAsync(auto, 20 * 60);
        Assert.Equal(2, w.Endpoints.Count);                          // non prima di 15 minuti
        await w.RunUntilAsync(auto, 23 * 60);
        Assert.Equal(3, w.Endpoints.Count);
        Assert.Equal(FakeLinuxVpnWorld.Udp, w.Endpoints[^1]);
    }

    [Fact]
    public async Task WgQuick_DaVerificare_NonSiCambiaModoAllaCieca_ENonSiChiedeLaPassword()
    {
        var w = new FakeLinuxVpnWorld(LinuxVpnBackend.WgQuick) { Ping = () => null };
        var profile = FakeLinuxVpnWorld.Profile();
        var auto = w.Auto(profile);
        Assert.True((await w.Vpn.ConnectAsync(profile.ToConfig())).Success);

        await w.RunUntilAsync(auto, 40 * 60);
        Assert.Equal(1, w.Pkexec);
        Assert.Single(w.Log, l => l.Contains("con wg-quick non cambio modo alla cieca", StringComparison.Ordinal));
        Assert.False(auto.WaitingForUser);
    }

    /// <summary>Un runner che lascia appeso un comando (la richiesta della password) finché non lo si annulla.</summary>
    private sealed class HangingRunner : IProcessRunner
    {
        private static readonly ProcessResult Ok = new(0, "", "");
        public string HangOn = "pkexec";
        public bool Active;
        public int Cancelled;
        public List<string> Calls { get; } = [];
        public TaskCompletionSource Hanging { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LinuxWireGuard Vpn(List<string> log, TimeSpan? pkexecTimeout = null, TimeSpan? commandTimeout = null) =>
            new(this, Path.Combine(AppPaths.TestRoot!, "hang-" + Guid.NewGuid().ToString("N") + ".conf"), LinuxVpnBackend.WgQuick,
                () => [IPAddress.Parse("10.0.0.5")], ping: (_, _, _) => Task.FromResult<bool?>(true), log: log.Add,
                pkexecTimeout: pkexecTimeout, commandTimeout: commandTimeout);

        public async Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string? stdin = null, CancellationToken ct = default)
        {
            lock (Calls)
                Calls.Add(fileName + " " + string.Join(' ', arguments));
            var hang = fileName == HangOn && (fileName != "pkexec" || arguments[1] == "up");
            if (hang)
            {
                Hanging.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Increment(ref Cancelled);
                    throw;
                }
            }
            if (fileName == "pkexec" && arguments[1] == "down")
                Active = false;
            if (fileName == "ip")
                return new ProcessResult(Active ? 0 : 1, "", "");
            if (fileName == "wg")
                return new ProcessResult(1, "", "Operation not permitted");
            return Ok;
        }
    }
}

/// <summary>Il giro del controllo: una parte che fallisce non salta le altre, lo stesso errore non riempie il registro.</summary>
public class GiroDelControlloTests
{
    [Fact]
    public async Task ErroreInattesoNellaRiconferma_IlSupervisoreGiraLoStesso_EIlRegistroDiceIlTipo()
    {
        var w = new FakeLinuxVpnWorld();
        var profile = FakeLinuxVpnWorld.Profile();
        var path = Path.Combine(AppPaths.TestRoot!, "giro-" + Guid.NewGuid().ToString("N") + ".json");
        profile.Save(path);
        var reconfirm = new VpnReconfirm(() => true, (_, _, _, _, _) => throw new KeyNotFoundException("chiave assente"),
            () => path, () => w.Now, w.Log.Add);
        var log = new List<string>();
        var round = new LinuxVpnWatchRound(w.Auto(profile), () => w.Vpn, reconfirm, null, _ => { }, log.Add, utcNow: () => w.Now);

        while (w.Now <= FakeLinuxVpnWorld.Start.AddMinutes(2))
            w.Now += await round.RunAsync();

        Assert.True(w.Active);                                       // il supervisore ha acceso il tunnel lo stesso
        var line = Assert.Single(log, l => l.StartsWith("VPN: riconferma del profilo non riuscita: ", StringComparison.Ordinal));
        Assert.Contains("chiave assente", line);
        Assert.Contains("(errore inatteso: KeyNotFoundException)", line);
    }

    [Fact]
    public async Task SupervisoreCheFallisce_LaRichiestaDelProfiloParteLoStesso_OgniQuindiciMinuti()
    {
        var w = new FakeLinuxVpnWorld();
        var broken = new LinuxVpnAutoConnector(w.Vpn, () => throw new InvalidCastException("profilo strano"), () => true, () => w.Now);
        var asked = new List<DateTime>();
        var notices = new List<string>();
        var log = new List<string>();
        var round = new LinuxVpnWatchRound(broken, () => w.Vpn, null, null, notices.Add, log.Add,
            provision: _ =>
            {
                asked.Add(w.Now);
                return Task.FromResult(asked.Count == 2 ? "VPN: profilo ricevuto." : "");
            },
            utcNow: () => w.Now);

        while (w.Now <= FakeLinuxVpnWorld.Start.AddMinutes(40))
            w.Now += await round.RunAsync();

        // al primo giro no (all'avvio la chiede già l'avvio stesso), poi ogni 15 minuti
        Assert.Equal(2, asked.Count);
        Assert.Equal(15, Math.Round((asked[0] - FakeLinuxVpnWorld.Start).TotalMinutes));
        Assert.Equal(15, Math.Round((asked[1] - asked[0]).TotalMinutes));
        Assert.Equal(["VPN: profilo ricevuto."], notices);
        // lo stesso errore del supervisore: una riga ogni 15 minuti, col tipo
        var errors = log.Where(l => l.StartsWith("VPN automatica non riuscita: ", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, errors.Count);
        Assert.All(errors, e => Assert.Contains("(errore inatteso: InvalidCastException)", e));
    }

    [Fact]
    public async Task UnErroreDiversoSiScriveSubito()
    {
        var w = new FakeLinuxVpnWorld();
        var message = "primo";
        var broken = new LinuxVpnAutoConnector(w.Vpn, () => throw new IOException(message), () => true, () => w.Now);
        var log = new List<string>();
        var round = new LinuxVpnWatchRound(broken, () => w.Vpn, null, null, _ => { }, log.Add, utcNow: () => w.Now);
        await round.RunAsync();
        await round.RunAsync();
        message = "secondo";
        await round.RunAsync();
        Assert.Equal(["VPN automatica non riuscita: primo", "VPN automatica non riuscita: secondo"], log);
    }

    [Fact]
    public async Task ArrestoDelProgramma_IlGiroFinisceSenzaScrivereErrori()
    {
        var w = new FakeLinuxVpnWorld();
        var log = new List<string>();
        var asked = 0;
        var round = new LinuxVpnWatchRound(w.Auto(FakeLinuxVpnWorld.Profile()), () => w.Vpn, null, null, _ => { }, log.Add,
            provision: _ =>
            {
                asked++;
                return Task.FromResult("");
            }, utcNow: () => w.Now);
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        await round.RunAsync(stop.Token);
        Assert.Empty(log);
        Assert.Equal(0, asked);
    }
}

/// <summary>«Avvia all'accesso» su Linux: la voce in ~/.config/autostart (nelle prove: nella cartella delle prove).</summary>
public class AvvioAllAccessoTests
{
    private static string Folder() => Path.Combine(AppPaths.TestRoot!, "autostart-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Voce_CreataAggiornataETolta_EQuellaDellUtenteNonSiTocca()
    {
        var folder = Folder();
        var path = Path.Combine(folder, LinuxAutostart.FileName);
        const string exe = "/opt/rdpmanager/RdpManager";

        Assert.StartsWith("Avvio all'accesso: voce creata", LinuxAutostart.Apply(true, folder, exe));
        var text = File.ReadAllText(path);
        Assert.Contains("Exec=/opt/rdpmanager/RdpManager --nascosto\n", text);
        Assert.Contains("Type=Application\n", text);
        Assert.Contains(LinuxAutostart.Marker, text);
        Assert.Equal("", LinuxAutostart.Apply(true, folder, exe));   // uguale: niente da fare
        Assert.StartsWith("Avvio all'accesso: voce aggiornata", LinuxAutostart.Apply(true, folder, "/home/Utente/App/RdpManager.AppImage"));
        Assert.Contains("Exec=/home/Utente/App/RdpManager.AppImage --nascosto", File.ReadAllText(path));
        Assert.StartsWith("Avvio all'accesso: voce tolta", LinuxAutostart.Apply(false, folder, exe));
        Assert.False(File.Exists(path));
        Assert.Equal("", LinuxAutostart.Apply(false, folder, exe));
        Assert.Equal("", LinuxAutostart.Apply(true, folder, null)); // senza programma da avviare non si scrive niente
        Assert.False(File.Exists(path));

        // una voce con lo stesso nome scritta dall'utente resta com'è
        const string mine = "[Desktop Entry]\nType=Application\nExec=/usr/bin/altro\n";
        File.WriteAllText(path, mine);
        Assert.Equal("", LinuxAutostart.Apply(true, folder, exe));
        Assert.Equal("", LinuxAutostart.Apply(false, folder, exe));
        Assert.Equal(mine, File.ReadAllText(path));
    }

    [Fact]
    public void Voce_SoloConImpostazioneAccesa_EVpnAutomaticaORuoloGestore()
    {
        var auto = FakeLinuxVpnWorld.Profile();
        var empty = new VpnProfile();
        Assert.True(LinuxAutostart.Wanted(true, auto, AppRole.DesktopAndVpn));
        Assert.False(LinuxAutostart.Wanted(false, auto, AppRole.DesktopAndVpn));
        Assert.False(LinuxAutostart.Wanted(true, empty, AppRole.DesktopAndVpn));
        Assert.True(LinuxAutostart.Wanted(true, empty, AppRole.VpnManager));
        Assert.False(LinuxAutostart.Wanted(false, empty, AppRole.VpnManager));
        auto.AutoConnect = false;
        Assert.False(LinuxAutostart.Wanted(true, auto, AppRole.DesktopAndVpn));
        Assert.True(new AppSettings().StartAtLogin);                 // accesa di base
    }

    [Fact]
    public void Programma_LAppImageSeSiGiraDaLi_EIlPercorsoNellaRigaExec()
    {
        Assert.Equal("/home/Utente/RdpManager.AppImage",
            LinuxAutostart.ExecPath(n => n == "APPIMAGE" ? "/home/Utente/RdpManager.AppImage" : null, "/tmp/.mount_x/RdpManager"));
        Assert.Equal("/opt/rdpmanager/RdpManager", LinuxAutostart.ExecPath(_ => null, "/opt/rdpmanager/RdpManager"));
        Assert.Equal("/opt/rdpmanager/RdpManager", LinuxAutostart.ExecPath(n => n == "APPIMAGE" ? "relativo" : null, "/opt/rdpmanager/RdpManager"));

        Assert.Equal("/opt/rdpmanager/RdpManager", LinuxAutostart.QuoteExec("/opt/rdpmanager/RdpManager"));
        Assert.Equal("\"/home/Utente/Le mie app/RdpManager\"", LinuxAutostart.QuoteExec("/home/Utente/Le mie app/RdpManager"));
        Assert.Equal("/home/Utente/100%%/RdpManager", LinuxAutostart.QuoteExec("/home/Utente/100%/RdpManager"));
        // dentro le virgolette \ davanti a $, poi ogni \ raddoppiato (regola delle stringhe del file .desktop)
        Assert.Equal("\"/home/Utente/a\\\\$b/RdpManager\"", LinuxAutostart.QuoteExec("/home/Utente/a$b/RdpManager"));
        Assert.Equal(Path.Combine(AppPaths.TestRoot!, "autostart"), LinuxAutostart.DefaultFolder());
    }
}
