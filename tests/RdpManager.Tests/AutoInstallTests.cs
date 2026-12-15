using RdpManager.Core;
using RdpManager.UI;

namespace RdpManager.Tests;

/// <summary>
/// Aggiornamento automatico senza domande (dalla 1.25), la parte senza finestre: un tentativo al giorno, quando si può
/// installare, gli argomenti del programma di aggiornamento e i suoi esiti «silenziosi» (una riga nel registro, nessun
/// messaggio, alla chiusura non si riapre nulla). Nessun installer vero: cartelle temporanee e operazioni finte.
/// </summary>
public sealed class AutoInstallTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "RdpManagerAutoInstall-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Now = new(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Version Running = new(1, 24, 0), Next = new(1, 25, 0);

    public AutoInstallTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private string AttemptsFile => Path.Combine(_dir, "dati", "aggiornamento-automatico.json");

    // ---------- un tentativo al giorno ----------

    [Fact]
    public void Attempts_OnePerDay_SavedInTheLocalFile()
    {
        var attempts = new AutoInstallAttempts(AttemptsFile);
        Assert.Null(attempts.Last);
        Assert.True(attempts.CanTry(Running, Now));

        attempts.Record(Next, Now);
        Assert.True(File.Exists(AttemptsFile));
        Assert.False(attempts.CanTry(Running, Now.AddHours(1)));
        Assert.False(attempts.CanTry(Running, Now.AddHours(23.9)));
        Assert.True(attempts.CanTry(Running, Now.AddHours(24)));

        // Un'altra apertura del programma (dopo un aggiornamento non riuscito) legge lo stesso file.
        var again = new AutoInstallAttempts(AttemptsFile);
        Assert.Equal("1.25.0", again.Last!.Version);
        Assert.Equal(Now, again.Last.Utc);
        Assert.False(again.CanTry(Running, Now.AddHours(2)));
        // Anche una versione ancora più nuova aspetta il giorno dopo.
        Assert.False(again.CanTry(Running, Now.AddHours(3)));
    }

    [Fact]
    public void Attempts_AfterASuccessfulUpdate_TheNextOneCanStartAtOnce()
    {
        var attempts = new AutoInstallAttempts(AttemptsFile);
        attempts.Record(Next, Now);
        Assert.True(attempts.CanTry(Next, Now.AddMinutes(5)));          // riuscito: in uso c'è la versione provata
        Assert.True(attempts.CanTry(new Version(1, 26, 0), Now));       // o una più nuova
    }

    [Fact]
    public void Attempts_ClockBackRottenFileOrNoFile_DoNotBlockForever()
    {
        var attempts = new AutoInstallAttempts(AttemptsFile);
        attempts.Record(Next, Now);
        Assert.True(attempts.CanTry(Running, Now.AddHours(-3))); // l'orologio è tornato indietro

        File.WriteAllText(AttemptsFile, "{ rovinato");
        Assert.True(new AutoInstallAttempts(AttemptsFile).CanTry(Running, Now));

        // Senza file (le finestre delle prove) il tentativo si ricorda in memoria.
        var memory = new AutoInstallAttempts(null);
        memory.Record(Next, Now);
        Assert.False(memory.CanTry(Running, Now.AddHours(1)));
        Assert.Null(memory.FilePath);
    }

    [Fact]
    public void Attempts_WhenTheFileCannotBeWritten_AreRememberedInMemory()
    {
        // Al posto del file c'è una cartella: la scrittura non riesce, ma il tentativo conta lo stesso.
        Directory.CreateDirectory(AttemptsFile);
        var attempts = new AutoInstallAttempts(AttemptsFile);
        attempts.Record(Next, Now);
        Assert.False(attempts.CanTry(Running, Now.AddHours(1)));
    }

    [Fact]
    public void Attempts_SucceededIsSaidOnce_ThenForgotten()
    {
        var attempts = new AutoInstallAttempts(AttemptsFile);
        attempts.Record(Next, Now);
        Assert.False(attempts.ConsumeSucceeded(Running));   // non ancora installata: niente «Fatto!»
        var reopened = new AutoInstallAttempts(AttemptsFile);
        Assert.True(reopened.ConsumeSucceeded(Next));
        Assert.False(File.Exists(AttemptsFile));
        Assert.False(reopened.ConsumeSucceeded(Next));
    }

    // ---------- quando si installa ----------

    private static AutoInstallState Calm() => new(CanTry: true, Postponed: false, Busy: false, OpenSessions: 0,
        OtherWindowOpen: false, QuietFor: TimeSpan.FromMinutes(5), WindowInFront: false, UserIdle: TimeSpan.Zero);

    [Fact]
    public void Policy_InstallsOnlyWhenNothingIsOpenAndNobodyUsesTheWindow()
    {
        var q = AutoInstallPolicy.QuietTime;
        Assert.Equal(AutoInstallWait.None, AutoInstallPolicy.Check(Calm(), q));
        Assert.Equal(AutoInstallWait.SessionsOpen, AutoInstallPolicy.Check(Calm() with { OpenSessions = 1 }, q));
        Assert.Equal(AutoInstallWait.TriedToday, AutoInstallPolicy.Check(Calm() with { CanTry = false }, q));
        Assert.Equal(AutoInstallWait.Postponed, AutoInstallPolicy.Check(Calm() with { Postponed = true }, q));
        Assert.Equal(AutoInstallWait.Busy, AutoInstallPolicy.Check(Calm() with { Busy = true }, q));
        Assert.Equal(AutoInstallWait.OtherWindowOpen, AutoInstallPolicy.Check(Calm() with { OtherWindowOpen = true }, q));
        // Un minuto senza sessioni (sessioni riaperte all'avvio, riconnessione, passaggio da un PC all'altro).
        Assert.Equal(AutoInstallWait.NotQuietYet, AutoInstallPolicy.Check(Calm() with { QuietFor = TimeSpan.FromSeconds(30) }, q));
        // Finestra davanti: solo se l'utente è fermo da 2 minuti.
        Assert.Equal(AutoInstallWait.WindowInUse, AutoInstallPolicy.Check(Calm() with { WindowInFront = true, UserIdle = TimeSpan.FromSeconds(10) }, q));
        Assert.Equal(AutoInstallWait.None, AutoInstallPolicy.Check(Calm() with { WindowInFront = true, UserIdle = TimeSpan.FromMinutes(3) }, q));
    }

    [Fact]
    public void Planner_LaterAndOnExit_PostponeTheAutomaticInstall()
    {
        var planner = new AutoUpdatePlanner();
        Assert.False(planner.IsPostponed(Now));
        var path = Path.Combine(_dir, "RdpManager-Setup-1.25.0.exe");
        File.WriteAllText(path, "MZ finto");
        var release = new ReleaseInfo("v1.25.0", Next, "https://example.com/r", null);
        Assert.True(planner.Accept(release, new UpdateDownloadResult(UpdateDownloadStatus.Verified, path, "ok", Sha256Sums.ComputeHex(path))));
        Assert.False(planner.IsPostponed(Now));
        planner.Choose(UpdateChoice.Later, Now);
        Assert.True(planner.IsPostponed(Now.AddHours(1)));
        Assert.False(planner.IsPostponed(Now.AddHours(25)));
        planner.Choose(UpdateChoice.OnExit, Now);
        Assert.True(planner.IsPostponed(Now.AddHours(25)));
    }

    // ---------- argomenti ----------

    private UpdateJob Job(bool relaunch = true, bool quiet = true, bool hidden = false, UpdateWindowLook? look = null, string? data = null) => new(
        4242, Path.Combine(_dir, "updates", "RdpManager-Setup-1.25.0.exe"), new string('a', 64),
        Path.Combine(_dir, "Programs", "RdpManager"), Path.Combine(_dir, "update-runner", "riserva"),
        Next, Running, Path.Combine(_dir, "logs", "aggiornamento.log"), Path.Combine(_dir, "logs", "setup.log"),
        data, false, relaunch, look, quiet, hidden);

    [Fact]
    public void Job_QuietAndHidden_GoThroughTheArguments()
    {
        var job = Job(relaunch: true, quiet: true, hidden: true, data: Path.Combine(_dir, "altro.json"));
        var back = UpdateJob.TryParse(job.ToArguments());
        Assert.NotNull(back);
        Assert.True(back.Quiet);
        Assert.True(back.ReopenHidden);
        Assert.True(back.Relaunch);
        Assert.Equal(job.DataFile, back.DataFile);

        var loud = UpdateJob.TryParse(Job(quiet: false).ToArguments())!;
        Assert.False(loud.Quiet);
        Assert.False(loud.ReopenHidden);

        // L'app riaperta: stesso file dati e «--nascosta».
        Assert.Equal(["--dati", job.DataFile!, UpdateJob.HiddenArgument], job.AppArguments());
        Assert.True(UpdateJob.IsHidden([UpdateJob.HiddenArgument, UpdateJob.SucceededArgument]));
        Assert.False(UpdateJob.IsHidden([UpdateJob.SucceededArgument]));
        // Il valore di «--dati» non è il segnale, anche se si chiama così.
        Assert.False(UpdateJob.IsHidden(["--dati", UpdateJob.HiddenArgument]));
    }

    [Fact]
    public void Runner_ShowsItsWindowOnlyInPlaceOfAVisibleWindowThatReopens()
    {
        var look = new UpdateWindowLook(10, 20, 800, 600, false);
        Assert.True(UpdateRunnerWindow.ShowsWindow(Job(quiet: false)));                       // «Aggiorna ora» e «Alla chiusura»: come prima
        Assert.True(UpdateRunnerWindow.ShowsWindow(Job(quiet: true, look: look)));            // automatico, finestra visibile
        Assert.False(UpdateRunnerWindow.ShowsWindow(Job(quiet: true, hidden: true)));         // automatico, nell'area di notifica
        Assert.False(UpdateRunnerWindow.ShowsWindow(Job(relaunch: false, quiet: true, look: look))); // automatico alla chiusura
    }

    // ---------- esiti del programma di aggiornamento ----------

    private sealed class FakeEnv : IUpdateEnvironment
    {
        public int? InstallerExit = 0;
        public bool RestoreThrows;
        public readonly List<(string Exe, IReadOnlyList<string> Args)> Launched = [];
        public readonly List<string> AppLog = [];
        private bool _installed;

        public bool WaitForExit(int processId, TimeSpan timeout) => true;
        public bool FileExists(string path) => true;
        public bool VerifySha256(string path, string sha256) => true;
        public int? RunInstaller(string path, string arguments, TimeSpan timeout)
        {
            _installed = true;
            return InstallerExit;
        }
        public Version? FileVersion(string exePath) => exePath.Contains("riserva") ? Running : _installed ? Next : Running;
        public void Restore(string backup, string target)
        {
            if (RestoreThrows)
                throw new IOException("file in uso");
            _installed = false;
        }
        public void Launch(string exePath, IReadOnlyList<string> arguments) => Launched.Add((exePath, arguments));
        public bool StopVpnService(Action<string> log) => true;
        public void WriteAppLog(string directory, string line) => AppLog.Add(line);
    }

    [Fact]
    public void Runner_Quiet_Success_ReopensHidden_WithDone()
    {
        var env = new FakeEnv();
        var result = UpdateRunner.Run(Job(hidden: true), env, _ => { });
        Assert.True(result.Succeeded);
        var (exe, args) = Assert.Single(env.Launched);
        Assert.Equal(Path.Combine(_dir, "Programs", "RdpManager", UpdateJob.ExeName), exe);
        Assert.Equal([UpdateJob.HiddenArgument, UpdateJob.SucceededArgument], args);
        Assert.Empty(env.AppLog);
    }

    [Fact]
    public void Runner_Quiet_Failure_PutsBackTheOldVersion_OneLineInTheLog_AndNoMessage()
    {
        var env = new FakeEnv { InstallerExit = 5 };
        var result = UpdateRunner.Run(Job(hidden: true), env, _ => { });
        Assert.Equal(UpdateRunOutcome.InstallerFailed, result.Outcome);
        Assert.True(result.RolledBack);
        var (exe, args) = Assert.Single(env.Launched);
        Assert.Equal(Path.Combine(_dir, "Programs", "RdpManager", UpdateJob.ExeName), exe);
        Assert.Equal([UpdateJob.HiddenArgument], args);                 // niente striscia rossa
        var line = Assert.Single(env.AppLog);
        Assert.StartsWith("Aggiornamento automatico a 1.25.0 non riuscito: l'installer è terminato con il codice 5", line);
        Assert.Contains("Resta la versione 1.24.0; riprovo fra 24 ore.", line);
    }

    [Fact]
    public void Runner_Quiet_AtExit_Failure_DoesNotReopen()
    {
        var env = new FakeEnv { InstallerExit = 5 };
        var result = UpdateRunner.Run(Job(relaunch: false), env, _ => { });
        Assert.True(result.RolledBack);
        Assert.Null(result.Relaunched);
        Assert.Empty(env.Launched);
        Assert.Single(env.AppLog);
    }

    [Fact]
    public void Runner_Quiet_WhenTheRestoreFails_TheBackupOpensWithTheMessage_AsAlways()
    {
        var env = new FakeEnv { InstallerExit = 5, RestoreThrows = true };
        UpdateRunner.Run(Job(relaunch: false), env, _ => { });
        var (exe, args) = Assert.Single(env.Launched);
        Assert.Equal(Path.Combine(_dir, "update-runner", "riserva", UpdateJob.ExeName), exe);
        Assert.Contains(UpdateJob.FailedArgument, args);
        Assert.Empty(env.AppLog);
    }

    [Fact]
    public void Runner_NotQuiet_FailureStillShowsTheRedStrip()
    {
        var env = new FakeEnv { InstallerExit = 5 };
        UpdateRunner.Run(Job(quiet: false), env, _ => { });
        Assert.Contains(UpdateJob.FailedArgument, Assert.Single(env.Launched).Args);
        Assert.Empty(env.AppLog);
    }

    [Fact]
    public void Runner_Quiet_AfterACrash_OneLineAndNoMessage()
    {
        var env = new FakeEnv();
        UpdateRunnerWindow.TryReopenAfterCrash(Job(hidden: true), "guasto di prova", env, _ => { });
        var (_, args) = Assert.Single(env.Launched);
        Assert.Equal([UpdateJob.HiddenArgument], args);
        Assert.Contains("guasto di prova", Assert.Single(env.AppLog));

        var atExit = new FakeEnv();
        UpdateRunnerWindow.TryReopenAfterCrash(Job(relaunch: false), "guasto di prova", atExit, _ => { });
        Assert.Empty(atExit.Launched);
        Assert.Single(atExit.AppLog);
    }

    [Fact]
    public void Runner_TheLogLineGoesToTheAppLogFolder()
    {
        // L'ambiente vero scrive in rdpmanager.log accanto ad aggiornamento.log.
        IUpdateEnvironment env = new SystemUpdateEnvironment();
        var logs = Path.Combine(_dir, "logs");
        env.WriteAppLog(logs, "Aggiornamento automatico a 1.25.0 non riuscito: prova.");
        var text = File.ReadAllText(Path.Combine(logs, AppLog.FileName));
        Assert.Contains("[AVVISO]", text);
        Assert.Contains("non riuscito: prova.", text);
    }
}
