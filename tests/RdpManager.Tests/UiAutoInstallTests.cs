using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using RdpManager.Core;
using RdpManager.UI;

namespace RdpManager.Tests;

/// <summary>
/// Aggiornamento automatico senza domande nella finestra principale (dalla 1.25): senza sessioni si chiude, installa e si
/// riapre com'era; con sessioni aperte non chiude mai niente e installa quando si chiude l'ultima o alla chiusura; niente
/// striscia di domande; un tentativo al giorno. Nessun installer vero: l'avvio del programma di aggiornamento è finto.
/// </summary>
[Collection("UI")]
[Trait("Category", "UI")]
public sealed class UiAutoInstallTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "RdpManagerUiAuto-" + Guid.NewGuid().ToString("N"));
    private static readonly Version Next = new(9, 9, 9);

    public UiAutoInstallTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        AppLog.Default = null;
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private static void OnSta(Action body)
    {
        Exception? failure = null;
        var t = StaTestRunner.Create(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ex; }
        });
        StaTestRunner.Run(t);
        if (failure is not null)
            ExceptionDispatchInfo.Throw(failure);
    }

    private static void Pump(int ms) => PumpUntil(() => false, ms);

    private static bool PumpUntil(Func<bool> condition, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > ms)
                return false;
            Application.DoEvents();
            Thread.Sleep(15);
        }
        return true;
    }

    private ConnectionStore StoreWith(ConnectionsDocument doc)
    {
        var store = new ConnectionStore(Path.Combine(_dir, "connections.json"));
        store.Save(doc);
        return store;
    }

    private static RdpConnection Unreachable(string name) =>
        new() { Name = name, Host = "host-inesistente.invalid", Username = "utente" };

    private string AttemptsFile => Path.Combine(_dir, "aggiornamento-automatico.json");

    /// <summary>Una finestra «installata», con l'aggiornamento automatico acceso e tutto tranquillo (nessuno la usa).</summary>
    private MainForm NewForm(List<ProcessStartInfo> started, bool systemIntegration = false, bool show = true)
    {
        var doc = new ConnectionsDocument { Connections = [Unreachable("Uno")] };
        doc.Settings.GlobalHotkey = "";
        doc.Settings.CloseToTray = true;
        var form = new MainForm(StoreWith(doc), systemIntegration: systemIntegration) { StartPosition = FormStartPosition.Manual, Location = new Point(10, 20) };
        var install = Path.Combine(_dir, "installata");
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(install, UpdateJob.ExeName), "MZ app finta");
        File.WriteAllText(Path.Combine(install, InstallLocation.UninstallerName), "MZ disinstallatore finto");
        form.InstallDirOverride = install;
        form.UpdateRunnerFolder = Path.Combine(_dir, "update-runner");
        form.VpnStopper = null;
        form.PortableOverride = false;
        form.StartInstaller = started.Add;
        form.AutoInstallEnabled = true;
        form.AutoInstallAttempts = new AutoInstallAttempts(AttemptsFile);
        form.AutoInstallQuietTime = TimeSpan.Zero;
        form.WindowInFrontOverride = () => false;
        form.IdleOverride = () => TimeSpan.FromHours(1);
        form.IntegratedVpnOnOverride = () => false;
        form.OtherInstancesOverride = () => 0;
        if (show)
        {
            form.Show();
            Pump(300);
        }
        return form;
    }

    private void PrepareVerified(MainForm form)
    {
        var path = Path.Combine(_dir, "RdpManager-Setup-9.9.9.exe");
        File.WriteAllText(path, "MZ installer finto");
        var release = new ReleaseInfo("v9.9.9", Next, "https://example.com/releases/tag/v9.9.9", null);
        Assert.True(form.Updates.Accept(release, new UpdateDownloadResult(UpdateDownloadStatus.Verified, path, "ok", Sha256Sums.ComputeHex(path))));
    }

    private static UpdateJob JobOf(ProcessStartInfo psi) => UpdateJob.TryParse(psi.ArgumentList.ToList())!;

    [Fact]
    public void NoSessions_ItInstallsByItself_AndReopens_WithoutAnyQuestion()
    {
        var started = new List<ProcessStartInfo>();
        var stripMessages = new List<string>();
        OnSta(() =>
        {
            using var form = NewForm(started);
            form.UpdateStrip.MessageChanged += (_, _) => stripMessages.Add(form.UpdateStrip.Message);
            int windows = Application.OpenForms.Count;
            PrepareVerified(form);
            Assert.Equal(AutoInstallWait.None, form.AutomaticInstallWait());
            _ = form.CheckAutomaticInstallAsync();
            Assert.True(PumpUntil(() => form.IsDisposed, 15_000), "la finestra non si è chiusa per aggiornare");
            Assert.True(Application.OpenForms.Count <= windows);
        });
        Assert.Empty(stripMessages); // nessuna striscia: né domande né passi
        var job = JobOf(Assert.Single(started));
        Assert.True(job.Quiet);
        Assert.True(job.Relaunch);
        Assert.False(job.ReopenHidden);
        Assert.NotNull(job.Look); // la finestra del programma di aggiornamento al posto di quella visibile
        Assert.Equal(Next, job.ExpectedVersion);
        // Il tentativo conta: il prossimo, se questo non riesce, fra 24 ore.
        Assert.False(new AutoInstallAttempts(AttemptsFile).CanTry(AppInfo.Version, DateTime.UtcNow));
    }

    [Fact]
    public void WithAnOpenSession_ItNeverClosesIt_AndInstallsWhenTheLastOneIsClosed()
    {
        var started = new List<ProcessStartInfo>();
        OnSta(() =>
        {
            using var form = NewForm(started);
            form.OpenSession(form.Document.Connections[0]);
            Pump(200);
            PrepareVerified(form);
            Assert.Equal(AutoInstallWait.SessionsOpen, form.AutomaticInstallWait());
            // Anche scollegata, una scheda aperta conta: non si chiude niente.
            form.CurrentView!.SetStateForTests(SessionState.Disconnected, "Disconnessa");
            Assert.Equal(AutoInstallWait.SessionsOpen, form.AutomaticInstallWait());
            _ = form.CheckAutomaticInstallAsync();
            Pump(300);
            Assert.False(form.IsDisposed);
            Assert.Empty(started);

            form.CloseSession(form.CurrentView!);
            Pump(100);
            // Appena chiusa l'ultima si aspetta un minuto (una sessione riaperta subito dopo non si perde).
            form.AutoInstallQuietTime = TimeSpan.FromMinutes(1);
            Assert.Equal(AutoInstallWait.NotQuietYet, form.AutomaticInstallWait());
            form.AutoInstallQuietTime = TimeSpan.Zero;
            _ = form.CheckAutomaticInstallAsync();
            Assert.True(PumpUntil(() => form.IsDisposed, 15_000));
        });
        Assert.True(JobOf(Assert.Single(started)).Relaunch);
    }

    [Fact]
    public void WithSessionsOpen_ClosingTheProgram_InstallsWithoutReopening()
    {
        var started = new List<ProcessStartInfo>();
        OnSta(() =>
        {
            using var form = NewForm(started);
            form.OpenSession(form.Document.Connections[0]);
            Pump(200);
            form.CurrentView!.SetStateForTests(SessionState.Disconnected, "Disconnessa");
            PrepareVerified(form);
            form.ExitApp();
            Assert.True(PumpUntil(() => form.IsDisposed, 15_000));
        });
        var job = JobOf(Assert.Single(started));
        Assert.True(job.Quiet);
        Assert.False(job.Relaunch);
        Assert.Null(job.Look); // nessuna finestra: l'utente ha chiuso il programma
    }

    [Fact]
    public void TriedToday_NothingStarts_NeitherNowNorAtExit()
    {
        var started = new List<ProcessStartInfo>();
        OnSta(() =>
        {
            using var form = NewForm(started);
            PrepareVerified(form);
            form.AutoInstallAttempts.Record(Next, DateTime.UtcNow.AddHours(-2));
            Assert.Equal(AutoInstallWait.TriedToday, form.AutomaticInstallWait());
            form.ExitApp();
            Assert.True(PumpUntil(() => form.IsDisposed, 15_000));
        });
        Assert.Empty(started);
    }

    [Fact]
    public void WindowsShuttingDown_DoesNotStartTheInstallation()
    {
        var started = new List<ProcessStartInfo>();
        OnSta(() =>
        {
            using var form = NewForm(started);
            form.ShutdownTimeout = TimeSpan.FromSeconds(30);
            form.OpenSession(form.Document.Connections[0]);
            Pump(200);
            PrepareVerified(form);
            form.RaiseClosingForTests(new FormClosingEventArgs(CloseReason.WindowsShutDown, cancel: false));
            Assert.Empty(started);
            form.EndSessionForTests(ending: false); // un'altra app ferma l'arresto: tutto come prima
            form.AutoInstallEnabled = false;
            form.ExitApp();
            Pump(300);
        });
        Assert.Empty(started);
    }

    [Fact]
    public void HiddenInTheTray_ItReopensHidden_WithoutTheUpdaterWindow()
    {
        var started = new List<ProcessStartInfo>();
        OnSta(() =>
        {
            using var form = NewForm(started);
            form.Hide(); // come nell'area di notifica
            Pump(100);
            PrepareVerified(form);
            _ = form.CheckAutomaticInstallAsync();
            Assert.True(PumpUntil(() => form.IsDisposed, 15_000));
        });
        var job = JobOf(Assert.Single(started));
        Assert.True(job.ReopenHidden);
        Assert.Null(job.Look);
        Assert.False(UpdateRunnerWindow.ShowsWindow(job));
        Assert.Equal(UpdateJob.HiddenArgument, job.AppArguments()[^1]); // dopo «--dati» del file delle prove
    }

    [Fact]
    public void ItWaits_ForOtherWindows_TheVpn_OtherInstances_TheUserAtTheWindow_AndLater()
    {
        var started = new List<ProcessStartInfo>();
        OnSta(() =>
        {
            using var form = NewForm(started);
            Assert.Equal(AutoInstallWait.NothingReady, form.AutomaticInstallWait());
            PrepareVerified(form);
            Assert.Equal(AutoInstallWait.None, form.AutomaticInstallWait());

            using (var other = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(0, 0) })
            {
                other.Show(); // impostazioni, plancia, panoramica…
                Pump(50);
                Assert.Equal(AutoInstallWait.OtherWindowOpen, form.AutomaticInstallWait());
            }
            Pump(50);
            Assert.Equal(AutoInstallWait.None, form.AutomaticInstallWait());

            form.IntegratedVpnOnOverride = () => true;
            Assert.Equal(AutoInstallWait.VpnOn, form.AutomaticInstallWait());
            form.IntegratedVpnOnOverride = () => false;

            form.OtherInstancesOverride = () => 1;
            Assert.Equal(AutoInstallWait.OtherInstance, form.AutomaticInstallWait());
            form.OtherInstancesOverride = () => 0;

            form.WindowInFrontOverride = () => true;
            form.IdleOverride = () => TimeSpan.FromSeconds(10);
            Assert.Equal(AutoInstallWait.WindowInUse, form.AutomaticInstallWait());
            form.IdleOverride = () => TimeSpan.FromMinutes(3); // davanti, ma l'utente non c'è
            Assert.Equal(AutoInstallWait.None, form.AutomaticInstallWait());

            form.Updates.Choose(UpdateChoice.Later, DateTime.UtcNow); // «Più tardi» dalla striscia (Aiuto › Controlla aggiornamenti)
            Assert.Equal(AutoInstallWait.Postponed, form.AutomaticInstallWait());
            form.Updates.Choose(UpdateChoice.Now, DateTime.UtcNow);

            form.Document.Settings.UpdateMode = UpdateMode.NotifyOnly;
            Assert.Equal(AutoInstallWait.NothingReady, form.AutomaticInstallWait());
            form.Document.Settings.UpdateMode = UpdateMode.AutomaticWithConfirmation;
            form.PortableOverride = true;
            Assert.Equal(AutoInstallWait.NothingReady, form.AutomaticInstallWait());

            form.AutoInstallEnabled = false;
            form.ExitApp();
            Pump(300);
        });
        Assert.Empty(started);
    }

    [Fact]
    public void AnUpdaterThatDoesNotStart_KeepsRdpManagerOpen_WithOneLineInTheLog()
    {
        AppLog.Default = new AppLog(Path.Combine(_dir, "logs"));
        OnSta(() =>
        {
            using var form = NewForm([]);
            form.StartInstaller = _ => throw new InvalidOperationException("bloccato dall'antivirus (prova)");
            PrepareVerified(form);
            _ = form.CheckAutomaticInstallAsync();
            Assert.True(PumpUntil(() => form.AutomaticInstallWait() == AutoInstallWait.TriedToday, 15_000));
            Pump(200);
            Assert.False(form.IsDisposed);
            Assert.True(form.Visible); // e nessun messaggio: un MessageBox avrebbe fermato la prova
            form.AutoInstallEnabled = false;
            form.ExitApp();
            Pump(300);
        });
        var log = File.ReadAllLines(Path.Combine(_dir, "logs", AppLog.FileName));
        var line = Assert.Single(log, l => l.Contains("non riuscito", StringComparison.Ordinal));
        Assert.Contains("Aggiornamento automatico a 9.9.9 non riuscito: il programma di aggiornamento non è partito (bloccato dall'antivirus (prova)).", line);
        Assert.Contains("riprovo fra 24 ore", line);
    }

    [Fact]
    public void ReopenedHidden_ItGoesToTheTray_WithoutShowingItself_AndTheDoneStripWaitsThere()
    {
        OnSta(() =>
        {
            using var form = NewForm([], systemIntegration: true, show: false);
            form.StartHidden = true;
            form.JustUpdated = true;
            form.Show();
            Assert.True(PumpUntil(() => !form.Visible, 3000), "la finestra è rimasta visibile");
            Assert.NotNull(form.TrayIcon);
            Assert.Equal(1.0, form.Opacity);
            Assert.Equal(UpdateBarState.Done, form.UpdateStrip.State);
            form.RestoreFromTray();
            Pump(200);
            Assert.True(form.Visible);
            Assert.Equal(FormWindowState.Normal, form.WindowState);
            Assert.True(form.UpdateStrip.Visible);
            form.AutoInstallEnabled = false;
            form.ExitApp();
            Pump(300);
        });
    }

    [Fact]
    public void ReopenedHidden_WithoutTheTrayIcon_ItIsMinimized()
    {
        OnSta(() =>
        {
            using var form = NewForm([], show: false);
            form.StartHidden = true;
            form.Show();
            Assert.True(PumpUntil(() => form.WindowState == FormWindowState.Minimized, 3000));
            Assert.Equal(1.0, form.Opacity);
            form.AutoInstallEnabled = false;
            form.ExitApp();
            Pump(300);
        });
    }

    [Fact]
    public void Automatic_AfterDone_TheOfferStripDoesNotComeBack()
    {
        OnSta(() =>
        {
            using var form = NewForm([], show: false);
            form.JustUpdated = true;
            form.Show();
            Assert.True(PumpUntil(() => form.UpdateStrip.State == UpdateBarState.Done, 3000));
            PrepareVerified(form);
            form.UpdateStrip.Controls.OfType<Button>().Single(b => b.Visible && b.Text == "OK").PerformClick();
            Pump(100);
            Assert.False(form.UpdateStrip.Visible);
            Assert.NotEqual(UpdateBarState.Offer, form.UpdateStrip.State);
            form.AutoInstallEnabled = false;
            form.ExitApp();
            Pump(300);
        });
    }
}
