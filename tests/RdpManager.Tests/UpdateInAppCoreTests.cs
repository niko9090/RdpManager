using System.Drawing;
using RdpManager.Core;

namespace RdpManager.Tests;

/// <summary>
/// Prove dell'aggiornamento dentro il programma (la parte senza interfaccia): aspetto della finestra principale passato
/// al programma di aggiornamento (argomento facoltativo e compatibile), passi del programma di aggiornamento per la sua
/// finestra, argomento dell'esito buono, testi della striscia e posizione della finestra di installazione.
/// </summary>
public sealed class UpdateInAppCoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "RdpManagerInApp-" + Guid.NewGuid().ToString("N"));

    public UpdateInAppCoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private UpdateJob Job(bool relaunch = true, UpdateWindowLook? look = null, string? data = null) => new(
        4242, Path.Combine(_dir, "updates", "RdpManager-Setup-1.23.0.exe"), new string('a', 64),
        Path.Combine(_dir, "Programs", "RdpManager"), Path.Combine(_dir, "update-runner", "riserva"),
        new Version(1, 23, 0), new Version(1, 22, 1), Path.Combine(_dir, "aggiornamento.log"), Path.Combine(_dir, "setup.log"),
        data, false, relaunch, look);

    private sealed class FakeEnv : IUpdateEnvironment
    {
        public bool AppExits = true;
        public int? InstallerExit = 0;
        public readonly List<(string Exe, IReadOnlyList<string> Args)> Launched = [];
        private bool _installed;

        public bool WaitForExit(int processId, TimeSpan timeout) => AppExits;
        public bool FileExists(string path) => true;
        public bool VerifySha256(string path, string sha256) => true;
        public int? RunInstaller(string path, string arguments, TimeSpan timeout) { _installed = true; return InstallerExit; }
        public Version? FileVersion(string exePath) => exePath.Contains("riserva") || !_installed ? new Version(1, 22, 1) : new Version(1, 23, 0);
        public void Restore(string backup, string target) => _installed = false;
        public void Launch(string exePath, IReadOnlyList<string> arguments) => Launched.Add((exePath, arguments));
        public bool StopVpnService(Action<string> log) => true;
    }

    // ---------- aspetto della finestra (argomento facoltativo di UpdateJob) ----------

    [Fact]
    public void WindowLook_IsWrittenWithInvariantNumbers_AndReadBack()
    {
        var dark = new UpdateWindowLook(-1920, 10, 1400, 900, Dark: true);
        Assert.Equal("-1920,10,1400,900,scuro", dark.ToArgument());
        Assert.Equal(dark, UpdateWindowLook.TryParse(dark.ToArgument()));
        var light = new UpdateWindowLook(0, 0, 800, 500, Dark: false);
        Assert.Equal("0,0,800,500,chiaro", light.ToArgument());
        Assert.Equal(light, UpdateWindowLook.TryParse(" 0, 0 ,800,500,CHIARO "));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1,2,3")]
    [InlineData("a,b,c,d,scuro")]
    [InlineData("0,0,0,900,chiaro")]       // larghezza zero
    [InlineData("0,0,1400,-5,chiaro")]     // altezza negativa
    [InlineData("0,0,1400,900,blu")]       // tema sconosciuto
    [InlineData("0,0,99999,900,scuro")]    // misura assurda
    [InlineData("0,0,1400,900,scuro,x")]   // un pezzo di troppo
    [InlineData("1.5,0,1400,900,scuro")]
    public void WindowLook_InvalidValues_AreIgnored(string? text) => Assert.Null(UpdateWindowLook.TryParse(text));

    [Fact]
    public void Job_WithLook_PassesItToTheUpdater()
    {
        var job = Job(look: new UpdateWindowLook(100, 50, 1400, 900, Dark: true));
        var args = job.ToArguments();
        int i = args.ToList().IndexOf(UpdateWindowLook.Argument);
        Assert.True(i > 0);
        Assert.Equal("100,50,1400,900,scuro", args[i + 1]);
        Assert.Equal(job, UpdateJob.TryParse(args));
    }

    [Fact]
    public void Job_WithoutLook_HasTheSameArgumentsAsBefore_AndTheUpdaterUsesTheDefaults()
    {
        var job = Job();
        var args = job.ToArguments();
        Assert.DoesNotContain(UpdateWindowLook.Argument, args);
        var parsed = UpdateJob.TryParse(args);
        Assert.NotNull(parsed);
        Assert.Null(parsed.Look); // centro dello schermo e tema chiaro
    }

    [Fact]
    public void Job_WithAnInvalidLook_StillRuns_WithTheDefaults()
    {
        // L'aspetto è solo estetica: un valore rovinato non deve mai fermare l'aggiornamento.
        var args = Job().ToArguments().ToList();
        args.AddRange([UpdateWindowLook.Argument, "rovinato"]);
        var parsed = UpdateJob.TryParse(args);
        Assert.NotNull(parsed);
        Assert.Null(parsed.Look);
        Assert.Equal(new Version(1, 23, 0), parsed.ExpectedVersion);
    }

    // ---------- passi del programma di aggiornamento (per la sua finestra) ----------

    private static List<UpdateRunStep> Steps(UpdateJob job, FakeEnv env)
    {
        var steps = new List<UpdateRunStep>();
        UpdateRunner.Run(job, env, _ => { }, steps.Add);
        return steps;
    }

    [Fact]
    public void Runner_Success_ReportsWaitingInstallingReopening()
    {
        Assert.Equal([UpdateRunStep.WaitingForApp, UpdateRunStep.Installing, UpdateRunStep.Reopening], Steps(Job(), new FakeEnv()));
    }

    [Fact]
    public void Runner_Failure_ReportsTheRollbackBeforeReopening()
    {
        Assert.Equal([UpdateRunStep.WaitingForApp, UpdateRunStep.Installing, UpdateRunStep.RollingBack, UpdateRunStep.Reopening],
            Steps(Job(), new FakeEnv { InstallerExit = 2 }));
    }

    [Fact]
    public void Runner_WithoutRelaunch_ReportsInstalled_AndAppStillOpenReportsOnlyTheWait()
    {
        Assert.Equal([UpdateRunStep.WaitingForApp, UpdateRunStep.Installing, UpdateRunStep.Installed], Steps(Job(relaunch: false), new FakeEnv()));
        Assert.Equal([UpdateRunStep.WaitingForApp], Steps(Job(), new FakeEnv { AppExits = false }));
    }

    [Fact]
    public void Runner_AWindowThatFails_DoesNotStopTheUpdate()
    {
        var env = new FakeEnv();
        var log = new List<string>();
        var r = UpdateRunner.Run(Job(), env, log.Add, _ => throw new ObjectDisposedException("finestra"));
        Assert.True(r.Succeeded);
        Assert.Single(env.Launched);
    }

    // ---------- esito buono: l'app riaperta sa di essere appena stata aggiornata ----------

    [Fact]
    public void Runner_Success_ReopensTheAppSayingItWasJustUpdated_FailureDoesNot()
    {
        var ok = new FakeEnv();
        UpdateRunner.Run(Job(data: @"C:\dati\c.json"), ok, _ => { });
        var (_, args) = Assert.Single(ok.Launched);
        Assert.Equal(["--dati", @"C:\dati\c.json", UpdateJob.SucceededArgument], args);
        Assert.True(UpdateJob.IsJustUpdated(args.ToArray()));
        Assert.Null(UpdateJob.FailureMessage(args.ToArray()));

        var ko = new FakeEnv { InstallerExit = 2 };
        UpdateRunner.Run(Job(), ko, _ => { });
        var (_, failed) = Assert.Single(ko.Launched);
        Assert.DoesNotContain(UpdateJob.SucceededArgument, failed);
        Assert.False(UpdateJob.IsJustUpdated(failed.ToArray()));
        Assert.Contains("non è riuscito", UpdateJob.FailureMessage(failed.ToArray()));
    }

    [Fact]
    public void JustUpdatedAndFailure_AreReadOnlyAsTheirOwnArguments()
    {
        Assert.False(UpdateJob.IsJustUpdated([]));
        Assert.True(UpdateJob.IsJustUpdated(["--dati", "x.json", "--AGGIORNATO"]));
        Assert.False(UpdateJob.IsJustUpdated(["--dati", "--aggiornato"])); // è il nome del file dati, non il segnale
        Assert.Null(UpdateJob.FailureMessage([UpdateJob.FailedArgument])); // senza messaggio
        Assert.Equal("perché", UpdateJob.FailureMessage([UpdateJob.FailedArgument, "perché"]));
    }

    // ---------- testi ----------

    [Fact]
    public void Texts_OfTheStripAndOfTheInstaller()
    {
        var v = new Version(1, 23, 0);
        Assert.Equal("RdpManager 1.23.0 è pronto", UpdateTexts.Offer(v));
        Assert.Equal("Cosa c'è di nuovo", UpdateTexts.WhatsNew);
        Assert.Equal("Preparo l'aggiornamento…", UpdateTexts.AppStep(UpdateAppStep.Preparing, v));
        Assert.Equal("Chiudo le sessioni…", UpdateTexts.AppStep(UpdateAppStep.ClosingSessions, v));
        Assert.Equal("Chiudo e installo RdpManager 1.23.0: si riapre da solo.", UpdateTexts.AppStep(UpdateAppStep.Closing, v));
        Assert.Equal("Installo RdpManager 1.23.0…", UpdateTexts.RunnerStep(UpdateRunStep.WaitingForApp, v, new Version(1, 22, 1)));
        Assert.Equal("Installo RdpManager 1.23.0…", UpdateTexts.RunnerStep(UpdateRunStep.Installing, v, new Version(1, 22, 1)));
        Assert.Equal("Riapro RdpManager…", UpdateTexts.RunnerStep(UpdateRunStep.Reopening, v, new Version(1, 22, 1)));
        Assert.Contains("1.22.1", UpdateTexts.RunnerStep(UpdateRunStep.RollingBack, v, new Version(1, 22, 1)));
        Assert.Equal("RdpManager 1.23.0 è installato.", UpdateTexts.RunnerStep(UpdateRunStep.Installed, v, new Version(1, 22, 1)));
        Assert.Equal("Fatto! RdpManager è aggiornato alla 1.23.0.", UpdateTexts.JustUpdated(v));
        Assert.Equal("https://github.com/niko9090/RdpManager/releases/tag/v1.23.0", UpdateTexts.ReleasePage(v));
    }

    [Theory]
    [InlineData(1, "La sessione aperta verrà chiusa e, dopo l'aggiornamento, riaperta. Aggiornare ora RdpManager?")]
    [InlineData(2, "Le 2 sessioni aperte verranno chiuse e, dopo l'aggiornamento, riaperte. Aggiornare ora RdpManager?")]
    public void Texts_SessionsQuestion_SingularAndPlural(int open, string expected) =>
        Assert.Equal(expected, UpdateTexts.ConfirmSessions(open));

    // ---------- posizione della finestra di installazione ----------

    private static readonly Rectangle Primary = new(0, 0, 1920, 1040);
    private static readonly Rectangle Second = new(1920, 0, 1280, 984);

    [Fact]
    public void Placement_WithoutLook_IsCenteredOnThePrimaryScreen()
    {
        var r = UpdateWindowPlacement.Resolve(null, [Primary, Second], Primary);
        Assert.Equal(UpdateWindowPlacement.DefaultSize, r.Size);
        Assert.Equal(new Point((1920 - r.Width) / 2, (1040 - r.Height) / 2), r.Location);
    }

    [Fact]
    public void Placement_WithLook_IsExactlyWhereTheMainWindowWas_AlsoOnTheSecondScreen()
    {
        Assert.Equal(new Rectangle(100, 50, 1400, 900), UpdateWindowPlacement.Resolve(new UpdateWindowLook(100, 50, 1400, 900, false), [Primary, Second], Primary));
        Assert.Equal(new Rectangle(2000, 20, 1100, 700), UpdateWindowPlacement.Resolve(new UpdateWindowLook(2000, 20, 1100, 700, true), [Primary, Second], Primary));
    }

    [Fact]
    public void Placement_OnAScreenThatIsGone_FallsBackToTheCenter()
    {
        var r = UpdateWindowPlacement.Resolve(new UpdateWindowLook(5000, 3000, 1400, 900, true), [Primary], Primary);
        Assert.Equal(UpdateWindowPlacement.DefaultSize, r.Size);
        Assert.True(Primary.Contains(r));
    }

    [Fact]
    public void Placement_TooSmall_GrowsAroundItsCenter_InsideTheScreen()
    {
        var r = UpdateWindowPlacement.Resolve(new UpdateWindowLook(0, 0, 100, 80, false), [Primary], Primary);
        Assert.True(r.Width >= UpdateWindowPlacement.MinimumSize.Width && r.Height >= UpdateWindowPlacement.MinimumSize.Height);
        Assert.True(Primary.Contains(r));
    }

    [Fact]
    public void Placement_MostlyOffTheScreen_MovesInside_AndShrinksToTheScreen()
    {
        // Più di metà fuori a destra (ma se ne vede abbastanza per non tornare al centro): si sposta dentro, stessa misura.
        Assert.Equal(new Rectangle(520, 100, 1400, 900), UpdateWindowPlacement.Resolve(new UpdateWindowLook(1200, 100, 1400, 900, false), [Primary], Primary));
        // Più grande dello schermo e in buona parte fuori: grande quanto lo schermo, tutta dentro.
        Assert.Equal(Primary, UpdateWindowPlacement.Resolve(new UpdateWindowLook(-600, -100, 3000, 1300, false), [Primary], Primary));
        // Appena un po' fuori (meno del 40%): resta dov'era, la finestra principale era lì.
        Assert.Equal(new Rectangle(700, 100, 1400, 900), UpdateWindowPlacement.Resolve(new UpdateWindowLook(700, 100, 1400, 900, false), [Primary], Primary));
    }

    [Fact]
    public void Texts_WhyTheUpdateDidNotClose()
    {
        foreach (var text in new[] { UpdateTexts.NotClosedDialogOpen, UpdateTexts.NotClosedLocked, UpdateTexts.NotClosedOtherVersion, UpdateTexts.BackupTooSlow })
            Assert.Contains("«Aggiorna ora»", text);
        Assert.Contains("chiudi di nuovo", UpdateTexts.ClosesWhenReady); // la seconda chiusura esce senza aggiornare
        Assert.Contains("non è più disponibile", UpdateTexts.UpdateGone);
        Assert.Contains("prova", UpdateTexts.Unexpected("prova"));
    }

    // «Ultima versione avviata»: la striscia «Fatto!» anche dopo un aggiornamento fatto da un programma di aggiornamento
    // più vecchio (che non passa --aggiornato, per esempio 1.22.x → 1.23.0) o con l'installer lanciato a mano.

    [Theory]
    [InlineData("1.22.1", "1.23.0", true)]   // aggiornata
    [InlineData("1.23.0", "1.23.0", false)]  // stessa versione: avvio normale
    [InlineData("1.23.1", "1.23.0", false)]  // tornata indietro: niente «aggiornato»
    [InlineData("1.9.9", "1.10.0", true)]    // confronto fra versioni, non fra testi
    [InlineData("1.23.0.0", "1.23.0", false)] // la quarta cifra non conta
    [InlineData("non-è-una-versione", "1.23.0", false)]
    public void LaunchedVersion_WithAStoredVersion_IsJustUpdatedOnlyIfItWasOlder(string stored, string running, bool expected)
    {
        Assert.Equal(expected, LaunchedVersion.WasJustUpdated(stored, dataFromBefore: true, Version.Parse(running)));
        Assert.Equal(expected, LaunchedVersion.WasJustUpdated(stored, dataFromBefore: false, Version.Parse(running)));
    }

    [Fact]
    public void LaunchedVersion_WithoutAStoredVersion_DataWrittenByAnOlderVersionMeansUpdated_ANewInstallDoesNot()
    {
        // I dati di prima della 1.23.0 non hanno la versione: se il file c'era, l'ha scritto una versione più vecchia.
        Assert.True(LaunchedVersion.WasJustUpdated(null, dataFromBefore: true, new Version(1, 23, 0)));
        Assert.True(LaunchedVersion.WasJustUpdated("  ", dataFromBefore: true, new Version(1, 23, 0)));
        // Installazione nuova (nessun file dei dati): niente striscia.
        Assert.False(LaunchedVersion.WasJustUpdated(null, dataFromBefore: false, new Version(1, 23, 0)));
    }

    [Fact]
    public void LaunchedVersion_IsWrittenWithThreeNumbers()
    {
        Assert.Equal("1.23.0", LaunchedVersion.Format(new Version(1, 23, 0, 0)));
        Assert.Equal("2.0.1", LaunchedVersion.Format(new Version(2, 0, 1)));
    }

    [Fact]
    public void LaunchedVersion_IsSavedWithTheSettings_ButNotExported()
    {
        var store = new ConnectionStore(Path.Combine(_dir, "connections.json"));
        var doc = new ConnectionsDocument();
        doc.Settings.LastLaunchedVersion = "1.23.0";
        store.Save(doc);
        Assert.Equal("1.23.0", store.Load().Settings.LastLaunchedVersion);
        // Vale per questo PC: non va negli .rdpm, e importando le impostazioni da un altro PC non cambia.
        Assert.Null(doc.Settings.ForExport().LastLaunchedVersion);
        var other = new AppSettings { LastLaunchedVersion = "9.9.9" };
        doc.Settings.ApplyPortable(other);
        Assert.Equal("1.23.0", doc.Settings.LastLaunchedVersion);
    }
}
