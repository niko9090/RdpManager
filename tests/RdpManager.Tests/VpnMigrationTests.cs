using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using RdpManager.Core;
using RdpManager.UI;
using RdpManager.Vpn;

namespace RdpManager.Tests;

/// <summary>
/// Passaggio dal tunnel integrato a marshmelloVPN (1.21): quando si chiede, cosa si scarica (solo indirizzi fissi), cosa
/// succede se l'installer non corrisponde, il segnale «--migra» al servizio, e dopo il passaggio il vecchio tunnel non torna.
/// Nessun servizio o scaricamento vero: tutto finto, cartelle temporanee.
/// </summary>
public sealed class VpnMigrationTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rdpm-migra-" + Guid.NewGuid().ToString("N"));

    public VpnMigrationTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ---------- finti ----------

    /// <summary>Gestore dei servizi finto: quali servizi esistono, in che stato sono, cosa gli si è chiesto.</summary>
    private sealed class FakeServices : IServiceManager
    {
        public readonly Dictionary<string, TunnelState> Services = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Calls = [];
        public bool StartWithArgsFails;

        public FakeServices(bool oldTunnel = false, bool client = false, TunnelState oldState = TunnelState.Spento)
        {
            if (oldTunnel)
                Services[WireGuardNtTunnel.ServiceName] = oldState;
            if (client)
                Services[MarshmelloVpnInstall.ServiceName] = TunnelState.Acceso;
        }

        public TunnelState Query(string name) => Services.TryGetValue(name, out var s) ? s : TunnelState.Spento;
        public bool Exists(string name) => Services.ContainsKey(name);

        public void Start(string name)
        {
            Calls.Add("start " + name);
            Services[name] = TunnelState.Acceso;
        }

        public void Start(string name, IReadOnlyList<string> args)
        {
            Calls.Add("start " + name + " " + string.Join(' ', args));
            if (StartWithArgsFails)
                throw new InvalidOperationException("negato");
            Services[name] = TunnelState.Acceso;
        }

        public void Stop(string name)
        {
            Calls.Add("stop " + name);
            Services[name] = TunnelState.Spento;
        }

        public void Create(string name, string display, string bin)
        {
            Calls.Add("create " + name);
            Services[name] = TunnelState.Spento;
        }

        public void GrantUserControl(string name) => Calls.Add("grant " + name);
        public void SetRestartOnFailure(string name) => Calls.Add("failure " + name);

        public void Delete(string name)
        {
            Calls.Add("delete " + name);
            Services.Remove(name);
        }
    }

    /// <summary>Scaricamento finto: scrive il contenuto preparato per quell'indirizzo e ricorda gli indirizzi chiesti.</summary>
    private sealed class FakeDownloader(Dictionary<Uri, byte[]> files) : IMigraDownloader
    {
        public readonly List<Uri> Requested = [];
        public Exception? Fail;

        public Task DownloadAsync(Uri url, string destination, IProgress<int>? progress, CancellationToken ct)
        {
            Requested.Add(url);
            progress?.Report(50);
            progress?.Report(100);
            if (Fail is not null)
                throw Fail;
            if (!files.TryGetValue(url, out var bytes))
                throw new HttpRequestException("404 " + url);
            File.WriteAllBytes(destination, bytes);
            return Task.CompletedTask;
        }
    }

    /// <summary>Installer finto: ricorda cosa si è eseguito e fa quello che farebbe marshmelloVPN (scrive l'esito).</summary>
    private sealed class FakeRunner(Func<string, string, int> onRun) : IMigraRunner
    {
        public readonly List<(string Exe, string Args)> Runs = [];
        /// <summary>Solo quelli avviati come installer (con la cartella temporanea propria nella versione vera).</summary>
        public readonly List<string> InstallerRuns = [];

        public int Run(string exePath, string arguments)
        {
            Runs.Add((exePath, arguments));
            return onRun(exePath, arguments);
        }

        public int RunInstaller(string setupPath, string arguments)
        {
            InstallerRuns.Add(setupPath);
            return Run(setupPath, arguments);
        }
    }

    private sealed class FakeTunnel : IWireGuardTunnel
    {
        public int Attempts;
        public TunnelState Stato { get; private set; } = TunnelState.Spento;

        public void Accendi(WireGuardConfig config)
        {
            Attempts++;
            Stato = TunnelState.Acceso;
        }

        public void Spegni() => Stato = TunnelState.Spento;
    }

    private sealed class CountingElevator : IVpnElevator
    {
        public int Runs;

        public int RunHelper(IReadOnlyList<string> args)
        {
            Runs++;
            return WireGuardNtTunnel.ExitOk;
        }
    }

    private static readonly byte[] SetupBytes = Encoding.ASCII.GetBytes("MZ installer finto di marshmelloVPN");

    private static string Sums(byte[] setup) =>
        Convert.ToHexString(SHA256.HashData(setup)).ToLowerInvariant() + "  " + VpnMigrator.SetupName + "\n";

    private string Common => Path.Combine(_dir, "ProgramData");
    private string Work => Path.Combine(_dir, "ProgramData", "RdpManager", "vpn", "migra");
    private string MarkerPath => Path.Combine(_dir, "ProgramData", "RdpManager", "vpn", "migra-esito.txt");

    private VpnMigrator Migrator(FakeDownloader downloader, FakeRunner runner, List<string>? log = null, Func<string?>? clientExe = null) =>
        new(downloader, runner, Work, Common, line => log?.Add(line))
        {
            MarkerPath = MarkerPath,
            InstalledClientExe = clientExe ?? (() => null),
        };

    private void WriteClientOutcome(bool success, string reason)
    {
        Directory.CreateDirectory(MarshmelloVpnInstall.DataFolder(Common));
        File.WriteAllText(success ? MarshmelloVpnInstall.MigratedFile(Common) : MarshmelloVpnInstall.MigrationFailedFile(Common),
            $"esito={(success ? "riuscita" : "non riuscita")}\r\nquando=2026-12-03T12:00:00Z\r\nmotivo={reason}\r\n");
    }

    // ---------- quando si chiede il passaggio ----------

    private static VpnMigrationFacts AllTrue(VpnMigrationMarker? marker = null) => new(true, false, true, marker);

    [Fact]
    public void Trigger_TutteLeCondizioniVere_SiChiede()
    {
        Assert.True(VpnMigrationTrigger.ShouldTrigger(AllTrue(), Now));
    }

    [Fact]
    public void Trigger_OgniCondizioneFalsa_NonSiChiede()
    {
        Assert.False(VpnMigrationTrigger.ShouldTrigger(AllTrue() with { OldServiceExists = false }, Now));
        Assert.False(VpnMigrationTrigger.ShouldTrigger(AllTrue() with { ClientServiceExists = true }, Now));
        Assert.False(VpnMigrationTrigger.ShouldTrigger(AllTrue() with { OldConfExists = false }, Now));
        Assert.False(VpnMigrationTrigger.ShouldTrigger(
            AllTrue(new VpnMigrationMarker(VpnMigrationMarker.Failed, Now.AddHours(-1), "x")), Now));
    }

    [Fact]
    public void Trigger_DopoUnFallimento_Aspetta24Ore()
    {
        var at23 = new VpnMigrationMarker(VpnMigrationMarker.Failed, Now.AddHours(-23), "SHA256 diverso");
        var at25 = new VpnMigrationMarker(VpnMigrationMarker.Failed, Now.AddHours(-25), "SHA256 diverso");
        Assert.False(VpnMigrationTrigger.ShouldTrigger(AllTrue(at23), Now));
        Assert.True(VpnMigrationTrigger.ShouldTrigger(AllTrue(at25), Now));
    }

    [Fact]
    public void Trigger_TentativoInCorso_NonSiRipete_MaSeERimastoAppesoSiRiprova()
    {
        Assert.False(VpnMigrationTrigger.ShouldTrigger(AllTrue(new VpnMigrationMarker(VpnMigrationMarker.InProgress, Now.AddMinutes(-10), "")), Now));
        Assert.True(VpnMigrationTrigger.ShouldTrigger(AllTrue(new VpnMigrationMarker(VpnMigrationMarker.InProgress, Now.AddMinutes(-40), "")), Now));
    }

    [Fact]
    public void Trigger_MarshmelloInstallataMaImportazioneFallita_SiRiprova()
    {
        Assert.True(VpnMigrationTrigger.ShouldTrigger(AllTrue() with { ClientServiceExists = true, ClientImportFailed = true }, Now));
        // senza il vecchio tunnel non c'è niente da riprovare
        Assert.False(VpnMigrationTrigger.ShouldTrigger(new VpnMigrationFacts(false, true, true, null, true), Now));
    }

    [Fact]
    public void Trigger_RaccoglieIFattiDaServiziEFile()
    {
        var programData = Path.Combine(Common, "RdpManager");
        var services = new FakeServices(oldTunnel: true);
        Assert.False(VpnMigrationTrigger.Gather(services, programData, Common, Now).OldConfExists);
        Directory.CreateDirectory(VpnPaths.Directory(programData));
        File.WriteAllText(VpnPaths.Conf(programData, VpnDefaults.TunnelName), "[Interface]");
        var facts = VpnMigrationTrigger.Gather(services, programData, Common, Now);
        Assert.Equal(new VpnMigrationFacts(true, false, true, null, false, OldTunnelHealthy: false), facts); // nessuno stato.txt
        WriteOldTunnelStatus(Now.AddMinutes(-1));
        Assert.True(VpnMigrationTrigger.Gather(services, programData, Common, Now).OldTunnelHealthy);

        new VpnMigrationMarker(VpnMigrationMarker.Failed, Now.AddHours(-2), "prova").Write(VpnMigrationPaths.Marker(programData));
        WriteClientOutcome(false, "nessun handshake");
        facts = VpnMigrationTrigger.Gather(services, programData, Common, Now);
        Assert.Equal(VpnMigrationMarker.Failed, facts.Marker!.State);
        Assert.Equal(Now.AddHours(-2), facts.Marker.WhenUtc);
        Assert.True(facts.ClientImportFailed);
        Assert.False(VpnMigrationTrigger.TryRun(services, programData, Common, Now, _ => { }));
        Assert.Empty(services.Calls);
        // 25 ore dopo il fallimento si riprova, ma solo con il tunnel integrato che parla col server (handshake recente)
        Assert.False(VpnMigrationTrigger.TryRun(services, programData, Common, Now.AddHours(23), _ => { }));
        Assert.Empty(services.Calls);
        WriteOldTunnelStatus(Now.AddHours(23).AddMinutes(-1));
        Assert.True(VpnMigrationTrigger.TryRun(services, programData, Common, Now.AddHours(23), _ => { }));
        Assert.Contains("start RdpManagerVpn --migra", services.Calls);
    }

    private void WriteOldTunnelStatus(DateTime handshakeUtc, string? programData = null)
    {
        programData ??= Path.Combine(Common, "RdpManager");
        Directory.CreateDirectory(VpnPaths.Directory(programData));
        File.WriteAllText(VpnPaths.Status(programData), new VpnStatus(handshakeUtc, 1, 1, handshakeUtc).Format());
    }

    [Fact]
    public void Trigger_TunnelIntegratoSenzaHandshakeRecente_SiAspetta()
    {
        // Subito dopo un aggiornamento o un cambio di chiave il tunnel integrato non parla ancora col server: marshmelloVPN
        // erediterebbe una configurazione che non va. Si riprova al controllo dopo (ogni 15 minuti).
        Assert.False(VpnMigrationTrigger.ShouldTrigger(AllTrue() with { OldTunnelHealthy = false }, Now));
        Assert.True(VpnMigrationTrigger.CheckInterval <= TimeSpan.FromMinutes(15));
    }

    [Fact]
    public void Trigger_TunnelSano_SoloConHandshakeDegliUltimiMinuti()
    {
        var programData = Path.Combine(Common, "RdpManager");
        Assert.False(VpnMigrationTrigger.IsOldTunnelHealthy(programData, Now)); // nessuno stato.txt
        WriteOldTunnelStatus(Now.AddMinutes(-4));
        Assert.True(VpnMigrationTrigger.IsOldTunnelHealthy(programData, Now));
        WriteOldTunnelStatus(Now.AddMinutes(-6));
        Assert.False(VpnMigrationTrigger.IsOldTunnelHealthy(programData, Now));
        File.WriteAllText(VpnPaths.Status(programData), new VpnStatus(null, 0, 0, Now).Format()); // mai un handshake
        Assert.False(VpnMigrationTrigger.IsOldTunnelHealthy(programData, Now));
    }

    [Fact]
    public void Richiesta_ServizioSpento_SiAvviaConMigra()
    {
        var services = new FakeServices(oldTunnel: true);
        Assert.True(VpnMigrationTrigger.Request(services, _ => { }, sleep: _ => { }));
        Assert.Equal(["start RdpManagerVpn --migra"], services.Calls);
    }

    [Fact]
    public void Richiesta_ServizioAcceso_PrimaSiFerma_PercheWindowsNonConsegnaGliArgomenti()
    {
        var services = new FakeServices(oldTunnel: true, oldState: TunnelState.Acceso);
        Assert.True(VpnMigrationTrigger.Request(services, _ => { }, sleep: _ => { }));
        Assert.Equal(["stop RdpManagerVpn", "start RdpManagerVpn --migra"], services.Calls);
    }

    [Fact]
    public void Richiesta_AvvioRifiutato_IlTunnelSiRiaccendeComePrima()
    {
        var services = new FakeServices(oldTunnel: true, oldState: TunnelState.Acceso) { StartWithArgsFails = true };
        Assert.False(VpnMigrationTrigger.Request(services, _ => { }, sleep: _ => { }));
        Assert.Equal(["stop RdpManagerVpn", "start RdpManagerVpn --migra", "start RdpManagerVpn"], services.Calls);
        Assert.Equal(TunnelState.Acceso, services.Query(WireGuardNtTunnel.ServiceName));
    }

    // ---------- «--migra» al servizio e «--vpn-migra» ----------

    [Theory]
    [InlineData(new[] { "--migra" }, true)]
    [InlineData(new[] { "RdpManagerVpn", "--migra" }, true)]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "--migra", "C:\\altro.exe" }, false)]
    [InlineData(new[] { "altro", "--migra" }, false)]
    [InlineData(new[] { "RdpManagerVpn", "--migra", "x" }, false)]
    [InlineData(new[] { "--MIGRA" }, false)]
    [InlineData(new[] { "-migra" }, false)]
    [InlineData(new[] { "--migra " }, false)]
    public void Servizio_SoloEsattamenteMigra_AvviaIlPassaggio(string[] args, bool expected)
    {
        Assert.Equal(expected, VpnMigrateServiceArgs.IsMigrateRequest(args));
    }

    [Fact]
    public void Servizio_VettoreDiStartService_HaIlNomeDelServizioPerPrimo()
    {
        // StartService vuole il nome del servizio come primo argomento: senza, ServiceMain riceveva solo «--migra» come
        // argv[0], lo saltava come nome e il passaggio non partiva mai (provato su un PC vero).
        Assert.Equal(["RdpManagerVpn", "--migra"], ScControl.ServiceArgVector("RdpManagerVpn", ["--migra"]));
        Assert.Empty(ScControl.ServiceArgVector("RdpManagerVpn", []));
        var received = ScControl.ServiceArgVector(WireGuardNtTunnel.ServiceName, [VpnMigrateServiceArgs.Flag]);
        Assert.True(VpnMigrateServiceArgs.IsMigrateRequest(received[1..]));                 // ServiceMain salta argv[0]
        Assert.True(VpnMigrateServiceArgs.IsMigrateRequest(received));                      // nome ripetuto dal sistema
    }

    [Fact]
    public void Servizio_ArgomentiDiServiceMain_SiLeggonoSenzaIlNomeDelServizio()
    {
        string[] native = ["RdpManagerVpn", "--migra"];
        var strings = native.Select(Marshal.StringToHGlobalUni).ToArray();
        var argv = Marshal.AllocHGlobal(IntPtr.Size * strings.Length);
        try
        {
            for (int i = 0; i < strings.Length; i++)
                Marshal.WriteIntPtr(argv, i * IntPtr.Size, strings[i]);
            var args = VpnServiceHost.StartArgs((uint)strings.Length, argv);
            Assert.Equal(["--migra"], args);
            Assert.True(VpnMigrateServiceArgs.IsMigrateRequest(args));
            Assert.Empty(VpnServiceHost.StartArgs(1, argv)); // avvio normale: solo il nome
            Assert.False(VpnMigrateServiceArgs.IsMigrateRequest(VpnServiceHost.StartArgs(1, argv)));
        }
        finally
        {
            Marshal.FreeHGlobal(argv);
            foreach (var s in strings)
                Marshal.FreeHGlobal(s);
        }
    }

    [Fact]
    public void Comando_VpnMigra_NonAccettaPercorsiOIndirizzi()
    {
        Assert.True(VpnMigrateCommand.IsMigrateMode(["--vpn-migra"]));
        Assert.False(VpnMigrateCommand.IsMigrateMode(["--vpn-migra", "https://example.com/altro.exe"]));
        Assert.False(VpnMigrateCommand.IsMigrateMode(["--vpn-migra", "C:\\temp\\setup.exe"]));
        Assert.False(VpnMigrateCommand.IsMigrateMode([]));
        // il servizio normale non si confonde con il passaggio
        Assert.False(VpnServiceArgs.TryParse(["--vpn-migra"], out _));
    }

    // ---------- il passaggio vero e proprio ----------

    [Fact]
    public void Indirizzi_SonoFissi_SullaReleaseDiMarshmelloVPN()
    {
        Assert.Equal("https://github.com/niko9090/marshmelloVPN/releases/latest/download/RdpManagerVPN-Setup.exe", VpnMigrator.SetupUrl.AbsoluteUri);
        Assert.Equal("https://github.com/niko9090/marshmelloVPN/releases/latest/download/SHA256SUMS.txt", VpnMigrator.SumsUrl.AbsoluteUri);
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /MIGRA=1", VpnMigrator.SilentArguments);
        Assert.Equal("https://github.com/niko9090/marshmelloVPN/releases/latest", MarshmelloVpnInstall.ReleasesUrl);
    }

    [Fact]
    public async Task Passaggio_Riuscito_ScaricaSoloDagliIndirizziFissi_AvviaLInstallerConMigra_ETogliEIlSegno()
    {
        var downloader = new FakeDownloader(new()
        {
            [VpnMigrator.SumsUrl] = Encoding.ASCII.GetBytes(Sums(SetupBytes)),
            [VpnMigrator.SetupUrl] = SetupBytes,
        });
        var runner = new FakeRunner((exe, args) =>
        {
            Assert.Equal(SetupBytes, File.ReadAllBytes(exe)); // il file avviato è proprio quello verificato
            WriteClientOutcome(true, "Tunnel di RdpManager importato: marshmelloVPN è collegata.");
            return 0;
        });
        var log = new List<string>();

        var result = await Migrator(downloader, runner, log).RunAsync();

        Assert.True(result.Success, result.Message);
        Assert.Contains("collegata", result.Message);
        Assert.Equal([VpnMigrator.SumsUrl, VpnMigrator.SetupUrl], downloader.Requested);
        var run = Assert.Single(runner.Runs);
        Assert.Equal(Path.Combine(Work, VpnMigrator.SetupName), run.Exe);
        Assert.Equal(VpnMigrator.SilentArguments, run.Args);
        Assert.Equal([run.Exe], runner.InstallerRuns); // avviato come installer: cartella temporanea propria, non %TEMP%
        Assert.False(File.Exists(MarkerPath));
        Assert.False(File.Exists(run.Exe)); // l'installer non resta in giro
    }

    [Fact]
    public async Task Passaggio_Sha256Diverso_LInstallerNonParte_ESiLasciaIlSegno()
    {
        var downloader = new FakeDownloader(new()
        {
            [VpnMigrator.SumsUrl] = Encoding.ASCII.GetBytes(Sums(SetupBytes)),
            [VpnMigrator.SetupUrl] = Encoding.ASCII.GetBytes("MZ installer sostituito da qualcun altro"),
        });
        var runner = new FakeRunner((_, _) => 0);

        var result = await Migrator(downloader, runner).RunAsync();

        Assert.False(result.Success);
        Assert.Contains("SHA256", result.Message);
        Assert.Empty(runner.Runs);
        var marker = VpnMigrationMarker.Read(MarkerPath);
        Assert.NotNull(marker);
        Assert.Equal(VpnMigrationMarker.Failed, marker!.State);
        Assert.True(DateTime.UtcNow - marker.WhenUtc < TimeSpan.FromMinutes(5));
        Assert.False(File.Exists(Path.Combine(Work, VpnMigrator.SetupName)));
        // e per 24 ore non si richiede
        Assert.False(VpnMigrationTrigger.ShouldTrigger(AllTrue(marker), DateTime.UtcNow.AddHours(23)));
        Assert.True(VpnMigrationTrigger.ShouldTrigger(AllTrue(marker), DateTime.UtcNow.AddHours(25)));
    }

    [Fact]
    public async Task Passaggio_SommeSenzaLInstaller_NonSiScaricaNeSiAvvia()
    {
        var downloader = new FakeDownloader(new() { [VpnMigrator.SumsUrl] = Encoding.ASCII.GetBytes("abc  altro.exe\n") });
        var runner = new FakeRunner((_, _) => 0);
        var result = await Migrator(downloader, runner).RunAsync();
        Assert.False(result.Success);
        Assert.Equal([VpnMigrator.SumsUrl], downloader.Requested);
        Assert.Empty(runner.Runs);
        Assert.Equal(VpnMigrationMarker.Failed, VpnMigrationMarker.Read(MarkerPath)!.State);
    }

    [Fact]
    public async Task Passaggio_RetiNonRaggiungibile_SegnoConLOra()
    {
        var downloader = new FakeDownloader(new()) { Fail = new HttpRequestException("nessuna rete") };
        var runner = new FakeRunner((_, _) => 0);
        var result = await Migrator(downloader, runner).RunAsync();
        Assert.False(result.Success);
        Assert.Contains("nessuna rete", result.Message);
        Assert.Empty(runner.Runs);
        Assert.Contains("nessuna rete", VpnMigrationMarker.Read(MarkerPath)!.Reason);
    }

    [Fact]
    public async Task Passaggio_ImportazioneFallita_SiRiportaIlMotivoDiMarshmelloVPN()
    {
        var downloader = new FakeDownloader(new()
        {
            [VpnMigrator.SumsUrl] = Encoding.ASCII.GetBytes(Sums(SetupBytes)),
            [VpnMigrator.SetupUrl] = SetupBytes,
        });
        var runner = new FakeRunner((_, _) =>
        {
            WriteClientOutcome(false, "Il server non ha risposto entro 30 secondi.");
            return 0; // l'installer finisce comunque: conta l'esito scritto da marshmelloVPN
        });
        var result = await Migrator(downloader, runner).RunAsync();
        Assert.False(result.Success);
        Assert.Contains("entro 30 secondi", result.Message);
        Assert.Contains("entro 30 secondi", VpnMigrationMarker.Read(MarkerPath)!.Reason);
    }

    [Fact]
    public async Task Passaggio_InstallerSenzaEsito_NonSiConsideraRiuscito()
    {
        var downloader = new FakeDownloader(new()
        {
            [VpnMigrator.SumsUrl] = Encoding.ASCII.GetBytes(Sums(SetupBytes)),
            [VpnMigrator.SetupUrl] = SetupBytes,
        });
        var result = await Migrator(downloader, new FakeRunner((_, _) => 0)).RunAsync();
        Assert.False(result.Success);
        Assert.Equal(VpnMigrationMarker.Failed, VpnMigrationMarker.Read(MarkerPath)!.State);
    }

    [Fact]
    public async Task Passaggio_MarshmelloGiaInstallata_SiRifaSoloLImportazione_SenzaScaricare()
    {
        var exe = Path.Combine(_dir, "RdpManager VPN", MarshmelloVpnInstall.ExeName);
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllText(exe, "MZ");
        var downloader = new FakeDownloader(new());
        var runner = new FakeRunner((_, _) =>
        {
            WriteClientOutcome(true, "Vecchio tunnel tolto.");
            return 0;
        });
        var result = await Migrator(downloader, runner, clientExe: () => exe).RunAsync();
        Assert.True(result.Success, result.Message);
        Assert.Empty(downloader.Requested);
        Assert.Equal([(exe, VpnMigrator.ImportArgument)], runner.Runs);
        Assert.Empty(runner.InstallerRuns); // marshmelloVPN installata non è un installer: niente cartelle temporanee in Programmi
    }

    [Fact]
    public async Task Passaggio_UacRifiutato_DallaFinestra_SiDiceAnnullato()
    {
        var downloader = new FakeDownloader(new()
        {
            [VpnMigrator.SumsUrl] = Encoding.ASCII.GetBytes(Sums(SetupBytes)),
            [VpnMigrator.SetupUrl] = SetupBytes,
        });
        var migrator = new VpnMigrator(downloader, new FakeRunner((_, _) => VpnMigrator.Cancelled), Work, Common, _ => { })
        {
            InstallerArguments = VpnMigrator.VisibleArguments,
        };
        var result = await migrator.RunAsync();
        Assert.False(result.Success);
        Assert.True(result.Cancelled);
        Assert.False(File.Exists(MarkerPath)); // dalla finestra non si scrive il segno del processo SYSTEM
    }

    // ---------- «Scarica e installa marshmelloVPN…» (PC senza VPN) ----------

    private VpnMigrator Installer(FakeDownloader downloader, FakeRunner runner, Func<bool> detected, List<(string, int?)>? status = null) =>
        new(downloader, runner, Path.Combine(_dir, "temp"), Common, _ => { })
        {
            InstallOnly = true,
            InstallerArguments = VpnMigrator.InstallArguments,
            ClientDetected = detected,
            Status = (t, p) => status?.Add((t, p)),
        };

    private static FakeDownloader GoodDownloads(byte[]? setup = null) => new(new()
    {
        [VpnMigrator.SumsUrl] = Encoding.ASCII.GetBytes(Sums(SetupBytes)),
        [VpnMigrator.SetupUrl] = setup ?? SetupBytes,
    });

    [Fact]
    public async Task Installa_Riuscita_AvviaLInstallerSenzaMigra_ERilevaMarshmello()
    {
        var installed = false;
        var runner = new FakeRunner((_, _) => { installed = true; return 0; });
        var status = new List<(string, int?)>();
        var downloader = GoodDownloads();

        var result = await Installer(downloader, runner, () => installed, status).RunAsync();

        Assert.True(result.Success, result.Message);
        Assert.Equal([VpnMigrator.SumsUrl, VpnMigrator.SetupUrl], downloader.Requested);
        var run = Assert.Single(runner.Runs);
        Assert.Equal("/SILENT /SUPPRESSMSGBOXES /NORESTART", run.Args);
        Assert.DoesNotContain("MIGRA", run.Args);
        Assert.Equal([run.Exe], runner.InstallerRuns);
        Assert.Contains(status, s => s.Item2 == 100);          // la barra arriva in fondo
        Assert.Contains(status, s => s.Item2 is null);         // poi l'installazione (indeterminata)
        Assert.False(File.Exists(MarkerPath));                 // nessun segno del passaggio automatico
    }

    [Fact]
    public async Task Installa_Sha256Diverso_NonSiAvvia_ESiCancellaIlFile()
    {
        var runner = new FakeRunner((_, _) => 0);
        var result = await Installer(GoodDownloads(Encoding.ASCII.GetBytes("MZ altro")), runner, () => true).RunAsync();
        Assert.False(result.Success);
        Assert.Contains("non corrisponde", result.Message);
        Assert.Empty(runner.Runs);
        Assert.False(File.Exists(Path.Combine(_dir, "temp", VpnMigrator.SetupName)));
    }

    [Fact]
    public async Task Installa_UacRifiutato_SiDiceENonSiRompeNiente()
    {
        var result = await Installer(GoodDownloads(), new FakeRunner((_, _) => VpnMigrator.Cancelled), () => false).RunAsync();
        Assert.False(result.Success);
        Assert.True(result.Cancelled);
        Assert.Contains("permesso di amministratore", result.Message);
        Assert.False(File.Exists(Path.Combine(_dir, "temp", VpnMigrator.SetupName)));
    }

    [Fact]
    public async Task Installa_InstallerFinitoMaMarshmelloNonRilevata_NonRiuscita()
    {
        var result = await Installer(GoodDownloads(), new FakeRunner((_, _) => 0), () => false).RunAsync();
        Assert.False(result.Success);
    }

    [Fact]
    public async Task Installa_Annulla_DuranteLoScaricamento_NonParteNiente()
    {
        using var cts = new CancellationTokenSource();
        var downloader = GoodDownloads();
        var runner = new FakeRunner((_, _) => 0);
        var migrator = new VpnMigrator(downloader, runner, Path.Combine(_dir, "temp"), Common, _ => { })
        {
            InstallOnly = true,
            Status = (_, p) => { if (p == 100) cts.Cancel(); }, // Annulla premuto a scaricamento finito
        };
        var result = await migrator.RunAsync(cts.Token);
        Assert.False(result.Success);
        Assert.True(result.Cancelled);
        Assert.Empty(runner.Runs);
    }

    [Fact]
    public void Segno_SiScriveESiRilegge()
    {
        var m = new VpnMigrationMarker(VpnMigrationMarker.Failed, Now, "riga\r\naltra");
        var back = VpnMigrationMarker.Parse(m.Format());
        Assert.Equal(m with { Reason = "riga  altra" }, back);
        Assert.Null(VpnMigrationMarker.Parse("esito=non riuscita\r\n"));
        Assert.Null(VpnMigrationMarker.Parse(""));
    }

    // ---------- dopo il passaggio ----------

    [Fact]
    public void DopoIlPassaggio_VpnJsonSiRinominaUnaVoltaSola()
    {
        var profile = Path.Combine(_dir, "vpn.json");
        File.WriteAllText(profile, "{}");

        var first = VpnClientTakeover.Apply(clientInstalled: true, profile, migratedMarkerExists: true);
        Assert.Equal(new VpnClientTakeover.Outcome(true, true, true), first);
        Assert.False(File.Exists(profile));
        Assert.Equal("{}", File.ReadAllText(profile + ".migrato"));

        var second = VpnClientTakeover.Apply(clientInstalled: true, profile, migratedMarkerExists: true);
        Assert.Equal(VpnClientTakeover.Nothing, second); // niente icona né avviso una seconda volta

        // un vpn.json ricomparso non sovrascrive quello messo da parte
        File.WriteAllText(profile, "{\"nuovo\":1}");
        Assert.Equal(VpnClientTakeover.Nothing, VpnClientTakeover.Apply(true, profile, true));
        Assert.Equal("{}", File.ReadAllText(profile + ".migrato"));
    }

    [Fact]
    public void DopoIlPassaggio_SenzaMarshmello_NonSiToccaNiente_EInstallataAMano_NienteIcona()
    {
        var profile = Path.Combine(_dir, "vpn.json");
        File.WriteAllText(profile, "{}");
        Assert.Equal(VpnClientTakeover.Nothing, VpnClientTakeover.Apply(clientInstalled: false, profile, migratedMarkerExists: true));
        Assert.True(File.Exists(profile));

        var byHand = VpnClientTakeover.Apply(clientInstalled: true, profile, migratedMarkerExists: false);
        Assert.True(byHand.ProfileRetired);
        Assert.True(byHand.ShowNotice);
        Assert.False(byHand.StartTray);
        Assert.Contains("marshmelloVPN", VpnClientTakeover.Notice);
        Assert.Contains("si aggiorna da sola", VpnClientTakeover.Notice);
    }

    [Fact]
    public void DopoIlPassaggio_AccensioneAutomaticaNonRicreaMaiIlVecchioServizio()
    {
        using var migrated = MarshmelloTunnelForTests.Migrated();
        var services = new FakeServices(client: true);
        var tunnel = new FakeTunnel();
        var profile = new VpnProfile { Address = "10.66.0.2/32", ServerPublicKey = Convert.ToBase64String(new byte[32]), PcName = "pc", Endpoint = "vpn.example.com:51820", AutoConnect = true };
        profile.GenerateKeys();

        Assert.Equal("", VpnAutoStart.Run(profile, tunnel, services, _ => { }));
        Assert.Equal("", new VpnAutoReconnect(tunnel, services).Check(profile, _ => { }));
        Assert.Equal(0, tunnel.Attempts);
        Assert.False(new VpnExitHandler(tunnel, services).OnExit(windowsEnding: false));

        // anche chiamando il tunnel vero (finto il gestore dei servizi): niente assistente, niente servizio creato
        var elevator = new CountingElevator();
        var real = new WireGuardNtTunnel(elevator, services, Path.Combine(_dir, "staging"));
        var ex = Assert.Throws<VpnException>(() => real.Accendi(profile.ToConfig()));
        Assert.Contains("marshmelloVPN", ex.Message);
        Assert.Equal(0, elevator.Runs);
        Assert.DoesNotContain(services.Calls, c => c.StartsWith("create", StringComparison.Ordinal));
        Assert.False(services.Exists(WireGuardNtTunnel.ServiceName));
    }

    [Fact]
    public void DopoIlPassaggio_LAssistenteElevatoNonRicreaIlServizio_ENonLasciaLaChiave()
    {
        using var migrated = MarshmelloTunnelForTests.Migrated();
        var services = new FakeServices(client: true);
        var programData = Path.Combine(_dir, "pd");
        var staging = Path.Combine(_dir, "staging.conf");
        File.WriteAllText(staging, WireGuardConfig.Parse(VpnTestConf.Conf()).ToConf());
        var helper = new VpnHelper(services, programData, @"C:\app\RdpManager.exe") { Sleep = _ => { }, Restrict = _ => { }, PrepareInbox = _ => { } };

        Assert.Equal(WireGuardNtTunnel.ExitFailed, helper.Run([VpnHelper.Argument, "su", staging]));
        Assert.DoesNotContain(services.Calls, c => c.StartsWith("create", StringComparison.Ordinal));
        Assert.False(File.Exists(VpnPaths.Conf(programData, VpnDefaults.TunnelName)));
        Assert.False(File.Exists(staging));
    }

    // ---------- voce del menu e Plancia ----------

    [Theory]
    [InlineData(true, false, VpnMenuState.OldTunnel)]
    [InlineData(false, true, VpnMenuState.OpenClient)]
    [InlineData(true, true, VpnMenuState.OpenClient)]
    [InlineData(false, false, VpnMenuState.InstallClient)]
    public void Menu_VoceSecondoCosaCeSulPc(bool oldTunnel, bool client, VpnMenuState expected)
    {
        Assert.Equal(expected, MarshmelloVpnInstall.MenuState(oldTunnel, client));
        Assert.Equal(expected, MarshmelloVpnInstall.MenuState(new FakeServices(oldTunnel, client)));
    }

    [Fact]
    public void Menu_TestiDelleVoci()
    {
        Assert.Equal("&marshmelloVPN (WireGuard)…", MainForm.VpnMenuText(VpnMenuState.OldTunnel));
        Assert.Equal("Apri &marshmelloVPN", MainForm.VpnMenuText(VpnMenuState.OpenClient));
        Assert.Equal("Scarica e installa &marshmelloVPN…", MainForm.VpnMenuText(VpnMenuState.InstallClient));
    }

    // ---------- rilevamento e stato di marshmelloVPN ----------

    [Fact]
    public void Stato_SiLeggeDaStatoTxt_ComeDiceIlContratto()
    {
        var path = Path.Combine(_dir, "stato.txt");
        var hs = Now.AddMinutes(-1);
        File.WriteAllText(path, $"handshake={hs.ToFileTimeUtc()}\ntx=10\nrx=20\naggiornato={Now.ToFileTimeUtc()}\navviato={Now.AddHours(-1).ToFileTimeUtc()}\nfutura=7\n");
        var status = MarshmelloVpnInstall.ReadStatus(path);
        Assert.NotNull(status);
        Assert.Equal(hs, status!.LastHandshakeUtc);
        Assert.True(MarshmelloVpnInstall.IsConnected(TunnelState.Acceso, status, Now));
        Assert.Equal("collegata", MarshmelloVpnInstall.Describe(TunnelState.Acceso, status, Now));
        Assert.False(MarshmelloVpnInstall.IsConnected(TunnelState.Spento, status, Now));       // servizio fermo
        Assert.False(MarshmelloVpnInstall.IsConnected(TunnelState.Acceso, status, Now.AddMinutes(6))); // handshake vecchio
        Assert.Equal("non collegata: il server non risponde", MarshmelloVpnInstall.Describe(TunnelState.Acceso, status, Now.AddMinutes(6)));
        Assert.Null(MarshmelloVpnInstall.ReadStatus(Path.Combine(_dir, "manca.txt")));
        Assert.Equal("spenta", MarshmelloVpnInstall.Describe(TunnelState.Spento, null, Now));
    }

    [Fact]
    public void Stato_NellaPlancia_ConLeParoleDiAndroid()
    {
        var path = Path.Combine(_dir, "stato.txt");
        File.WriteAllText(path, $"handshake={Now.AddMinutes(-1).ToFileTimeUtc()}\ntx=10\nrx=20\naggiornato={Now.ToFileTimeUtc()}\navviato={Now.AddHours(-1).ToFileTimeUtc()}\n");
        var status = MarshmelloVpnInstall.ReadStatus(path);
        Assert.NotNull(status);
        var starting = VpnStatus.Parse($"tx=0\nrx=0\naggiornato={Now.ToFileTimeUtc()}\navviato={Now.AddSeconds(-5).ToFileTimeUtc()}\n");

        Assert.Equal("VPN spenta", MarshmelloVpnInstall.PlanciaText(TunnelState.Spento, null, Now));
        Assert.Equal("Mi collego…", MarshmelloVpnInstall.PlanciaText(TunnelState.InAvvio, null, Now));
        Assert.Equal("Mi collego…", MarshmelloVpnInstall.PlanciaText(TunnelState.Acceso, starting, Now));
        Assert.Equal("Non collegato: il server non risponde", MarshmelloVpnInstall.PlanciaText(TunnelState.Acceso, status, Now.AddMinutes(6)));
        Assert.Equal("VPN collegata", MarshmelloVpnInstall.PlanciaText(TunnelState.Acceso, status, Now));
        Assert.Equal("Stato della VPN non disponibile", MarshmelloVpnInstall.PlanciaText(TunnelState.Errore, null, Now));
        // il menu resta com'era
        Assert.Equal("in collegamento…", MarshmelloVpnInstall.Describe(TunnelState.Acceso, starting, Now));
    }

    [Fact]
    public void Programma_DallaChiaveDiDisinstallazione_OppureNiente()
    {
        var dir = @"C:\Program Files\RdpManager VPN\";
        var exe = Path.Combine(dir, MarshmelloVpnInstall.ExeName);
        Assert.Equal(exe, MarshmelloVpnInstall.ClientExe(() => dir, p => p == exe));
        Assert.Null(MarshmelloVpnInstall.ClientExe(() => null, _ => false));
        Assert.Equal(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{3B1E6C52-8A4D-4F0B-9D27-5C61A7E0F4B9}_is1", MarshmelloVpnInstall.UninstallKey);
        Assert.Equal("RdpManagerVpnClient", MarshmelloVpnInstall.ServiceName);
    }

    [Fact]
    public void Rilevamento_NelDubbio_MarshmelloSiConsideraInstallata()
    {
        Assert.True(MarshmelloVpnInstall.IsInstalled(new ThrowingControl()));
        Assert.Null(MarshmelloVpnInstall.Detect(new ThrowingControl()));
    }

    [Fact]
    public void GestoreDeiServiziCheNonRisponde_NienteSecondoTunnel_MaIlProfiloVecchioNonSiMetteDaParte()
    {
        var log = new List<string>();
        // per accendere il tunnel integrato: nel dubbio gestisce marshmelloVPN (mai due tunnel)
        Assert.True(MarshmelloVpnInstall.ManagesTunnel(new ThrowingControl(), log.Add, Common));
        // per mettere da parte il profilo vecchio (MainForm): nel dubbio no, il profilo resta
        Assert.False(MarshmelloVpnInstall.ManagesTunnel(new ThrowingControl(), log.Add, Common, whenUnknown: false));
        Assert.All(log, l => Assert.Contains("Non riesco a capire se marshmelloVPN è installata", l));

        var profile = Path.Combine(_dir, "vpn.json");
        File.WriteAllText(profile, "{}");
        var outcome = VpnClientTakeover.Apply(MarshmelloVpnInstall.ManagesTunnel(new ThrowingControl(), commonAppData: Common, whenUnknown: false),
            profile, migratedMarkerExists: false);
        Assert.Equal(VpnClientTakeover.Nothing, outcome);
        Assert.True(File.Exists(profile));
    }

    [Fact]
    public void Trigger_MarshmelloInstallataSenzaUnTunnelSuo_SiRifaIlPassaggio()
    {
        var programData = Path.Combine(Common, "RdpManager");
        Directory.CreateDirectory(VpnPaths.Directory(programData));
        File.WriteAllText(VpnPaths.Conf(programData, VpnDefaults.TunnelName), "[Interface]");
        WriteOldTunnelStatus(Now.AddMinutes(-1));
        var services = new FakeServices(oldTunnel: true, client: true);

        var facts = VpnMigrationTrigger.Gather(services, programData, Common, Now);
        Assert.True(facts.ClientImportFailed); // né migrato.txt né vpn.conf
        Assert.True(VpnMigrationTrigger.ShouldTrigger(facts, Now));

        WriteClientOutcome(true, "ok");
        Assert.False(VpnMigrationTrigger.Gather(services, programData, Common, Now).ClientImportFailed);
    }

    [Fact]
    public void Trigger_TunnelIntegratoAccesoMaNonSanoDa24Ore_SiPassaLoStesso()
    {
        Assert.False(VpnMigrationTrigger.ShouldTrigger(AllTrue() with { OldTunnelHealthy = false }, Now));
        Assert.False(VpnMigrationTrigger.ShouldTrigger(AllTrue() with { OldTunnelHealthy = false, OldTunnelUnhealthySinceUtc = Now.AddHours(-23) }, Now));
        Assert.True(VpnMigrationTrigger.ShouldTrigger(AllTrue() with { OldTunnelHealthy = false, OldTunnelUnhealthySinceUtc = Now.AddHours(-24) }, Now));

        var programData = Path.Combine(Common, "RdpManager");
        Directory.CreateDirectory(VpnPaths.Directory(programData));
        File.WriteAllText(VpnPaths.Conf(programData, VpnDefaults.TunnelName), "[Interface]");
        WriteOldTunnelStatus(Now.AddDays(-3)); // l'ultimo handshake di giorni fa non conta: si conta da quando lo si vede
        var mark = Path.Combine(_dir, "utente", "vpn-vecchio-non-sano.txt");
        var services = new FakeServices(oldTunnel: true, oldState: TunnelState.Acceso);
        var log = new List<string>();

        Assert.False(VpnMigrationTrigger.TryRun(services, programData, Common, Now, log.Add, unhealthyMarkPath: mark));
        Assert.True(File.Exists(mark));
        Assert.False(VpnMigrationTrigger.TryRun(services, programData, Common, Now.AddHours(23), log.Add, unhealthyMarkPath: mark));
        Assert.Empty(services.Calls);
        Assert.True(VpnMigrationTrigger.TryRun(services, programData, Common, Now.AddHours(24), log.Add, unhealthyMarkPath: mark));
        Assert.Contains("start RdpManagerVpn --migra", services.Calls);
        Assert.Contains(log, l => l.Contains("non parla col server da più di 24 ore"));
    }

    [Fact]
    public void Trigger_TunnelIntegratoSpentoOTornatoSano_IlConto24OreNonParteONonResta()
    {
        var programData = Path.Combine(Common, "RdpManager");
        Directory.CreateDirectory(VpnPaths.Directory(programData));
        File.WriteAllText(VpnPaths.Conf(programData, VpnDefaults.TunnelName), "[Interface]");
        var mark = Path.Combine(_dir, "utente", "vpn-vecchio-non-sano.txt");

        // spento dall'utente: non è «non sano», non si conta e non si passa
        var off = new FakeServices(oldTunnel: true, oldState: TunnelState.Spento);
        Assert.Null(VpnMigrationTrigger.Gather(off, programData, Common, Now, mark).OldTunnelUnhealthySinceUtc);
        Assert.False(File.Exists(mark));
        Assert.False(VpnMigrationTrigger.TryRun(off, programData, Common, Now.AddDays(3), _ => { }, unhealthyMarkPath: mark));

        // acceso e non sano: si conta da adesso; tornato sano il conto si cancella e riparte da capo
        var on = new FakeServices(oldTunnel: true, oldState: TunnelState.Acceso);
        Assert.Equal(Now, VpnMigrationTrigger.Gather(on, programData, Common, Now, mark).OldTunnelUnhealthySinceUtc);
        Assert.Equal(Now, VpnMigrationTrigger.Gather(on, programData, Common, Now.AddHours(5), mark).OldTunnelUnhealthySinceUtc);
        WriteOldTunnelStatus(Now.AddHours(10).AddMinutes(-1));
        Assert.Null(VpnMigrationTrigger.Gather(on, programData, Common, Now.AddHours(10), mark).OldTunnelUnhealthySinceUtc);
        Assert.False(File.Exists(mark));
        Assert.Equal(Now.AddHours(11), VpnMigrationTrigger.Gather(on, programData, Common, Now.AddHours(11), mark).OldTunnelUnhealthySinceUtc);
    }

    [Fact]
    public void ConfigurazioneDelTunnelIntegrato_SiControllaPrimaDelPassaggio()
    {
        var conf = Path.Combine(_dir, "RdpManager.conf");
        Assert.Contains("non si legge", VpnMigrator.OldConfigProblem(conf));
        File.WriteAllText(conf, VpnTestConf.Conf());
        Assert.Null(VpnMigrator.OldConfigProblem(conf));
        File.WriteAllText(conf, "[Interface]\nAddress = 10.66.0.2/32\n[Peer]\nEndpoint = vpn.example.com:51820\n");
        var problem = VpnMigrator.OldConfigProblem(conf);
        Assert.Contains("non è valida", problem);
        Assert.DoesNotContain("PrivateKey =", problem);
    }

    [Fact]
    public async Task Passaggio_ConfigurazioneNonValida_NonSiScaricaNiente_ESiRiprovaFra24Ore()
    {
        var downloader = new FakeDownloader([]);
        var runner = new FakeRunner((_, _) => 0);
        var migrator = new VpnMigrator(downloader, runner, Work, Common, _ => { })
        {
            MarkerPath = MarkerPath,
            InstalledClientExe = () => null,
            CheckOldConfig = () => "la configurazione del tunnel integrato non si legge: file mancante",
        };
        var result = await migrator.RunAsync();
        Assert.False(result.Success);
        Assert.Contains("non si legge", result.Message);
        Assert.Empty(downloader.Requested);
        Assert.Empty(runner.Runs);
        Assert.Equal(VpnMigrationMarker.Failed, VpnMigrationMarker.Read(MarkerPath)!.State);
    }

    [Fact]
    public void PassaggioFallitoETornatoIndietro_IlVecchioTunnelSiPuoRiaccendere_FinoAlNuovoTentativoRiuscito()
    {
        var data = MarshmelloVpnInstall.DataFolder(Common);
        Directory.CreateDirectory(data);
        var installed = new OnlyClientControl();

        // installata ma senza un tunnel suo (passaggio mai arrivato in fondo): il tunnel integrato resta, il passaggio si rifà
        Assert.False(MarshmelloVpnInstall.ManagesTunnel(installed, commonAppData: Common));
        File.WriteAllText(MarshmelloVpnInstall.ProfileFile(Common), "[Interface]"); // il suo profilo: gestisce lei
        Assert.True(MarshmelloVpnInstall.ManagesTunnel(installed, commonAppData: Common));
        File.Delete(MarshmelloVpnInstall.ProfileFile(Common));

        File.WriteAllText(MarshmelloVpnInstall.MigrationFailedFile(Common), "nessun handshake");
        Assert.True(MarshmelloVpnInstall.ImportFailedAndRolledBack(Common));
        Assert.False(MarshmelloVpnInstall.ManagesTunnel(installed, commonAppData: Common)); // al riavvio il vecchio tunnel riparte

        File.WriteAllText(MarshmelloVpnInstall.MigratedFile(Common), "ok"); // il tentativo del giorno dopo è riuscito
        Assert.True(MarshmelloVpnInstall.ManagesTunnel(installed, commonAppData: Common));
    }

    private sealed class OnlyClientControl : IVpnServiceControl
    {
        public TunnelState Query(string serviceName) => TunnelState.Spento;
        public bool Exists(string serviceName) => serviceName == MarshmelloVpnInstall.ServiceName;
        public void Start(string serviceName) { }
        public void Stop(string serviceName) { }
    }

    private sealed class ThrowingControl : IVpnServiceControl
    {
        public TunnelState Query(string serviceName) => throw new InvalidOperationException("scm");
        public bool Exists(string serviceName) => throw new InvalidOperationException("scm");
        public void Start(string serviceName) => throw new InvalidOperationException("scm");
        public void Stop(string serviceName) => throw new InvalidOperationException("scm");
    }
}
