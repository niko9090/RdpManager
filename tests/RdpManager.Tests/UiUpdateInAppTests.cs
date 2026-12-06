using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using RdpManager.Core;
using RdpManager.UI;

namespace RdpManager.Tests;

/// <summary>
/// Aggiornamento dentro il programma (dalla 1.23.0): la striscia in alto nella finestra principale (offerta con le tre
/// scelte, conferma con le sessioni aperte, passi con l'icona animata, «Fatto!» verde, errore rosso) e la finestra senza
/// bordi del programma di aggiornamento, con l'aspetto della finestra principale. Nessun installer vero: le misure sono
/// fisse (vanno anche con la sessione di Windows disconnessa e lo schermo finto di 640x480).
/// </summary>
[Collection("UI")]
[Trait("Category", "UI")]
public sealed class UiUpdateInAppTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "RdpManagerUiInApp-" + Guid.NewGuid().ToString("N"));
    private static readonly Version Next = new(9, 9, 9);

    public UiUpdateInAppTests() => Directory.CreateDirectory(_dir);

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
            finally { ThemeManager.SetTheme(AppTheme.Light); }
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

    private static Button Button(UpdateBar bar, string text) =>
        Assert.Single(bar.Controls.OfType<Button>(), b => b.Visible && b.Text == text);

    private static List<string> VisibleButtons(UpdateBar bar) =>
        bar.Controls.OfType<Button>().Where(b => b.Visible).OrderBy(b => b.Left).Select(b => b.Text).ToList();

    /// <summary>Una finestra di prova con la striscia in alto e un contenuto che riempie il resto, come la finestra principale.</summary>
    private static (Form Host, UpdateBar Bar) NewHost(int width)
    {
        var host = new Form { StartPosition = FormStartPosition.Manual, Location = new Point(0, 0), ClientSize = new Size(width, 300), ShowInTaskbar = false };
        var bar = new UpdateBar();
        host.Controls.Add(new Panel { Dock = DockStyle.Fill });
        host.Controls.Add(bar);
        bar.ApplyTheme(ThemeManager.Current);
        host.Show();
        Pump(100);
        return (host, bar);
    }

    // ---------- la striscia ----------

    [Fact]
    public void Strip_Offer_ShowsTheVersionTheNewsAndTheThreeChoices_EachOneChooses()
    {
        OnSta(() =>
        {
            var (host, bar) = NewHost(1200);
            using var _ = host;
            Assert.False(bar.Visible);
            var chosen = new List<UpdateChoice>();
            int news = 0;
            bar.Chosen += (_, c) => chosen.Add(c);
            bar.WhatsNewClicked += (_, _) => news++;

            bar.ShowOffer(Next, "In uso: 1.0.0");
            Pump(100);
            Assert.True(bar.Visible);
            Assert.Equal(UpdateBarState.Offer, bar.State);
            Assert.Equal("RdpManager 9.9.9 è pronto", bar.Message);
            Assert.True(bar.WhatsNewVisible);
            Assert.Equal(["Aggiorna ora", "Alla chiusura", "Più tardi"], VisibleButtons(bar));
            Assert.Equal(UpdateAnimationMode.Offer, bar.Animation.Mode);

            bar.ClickWhatsNewForTests();
            Button(bar, "Più tardi").PerformClick();
            Button(bar, "Alla chiusura").PerformClick();
            Button(bar, "Aggiorna ora").PerformClick();
            Assert.Equal([UpdateChoice.Later, UpdateChoice.OnExit, UpdateChoice.Now], chosen);
            Assert.Equal(1, news);
        });
    }

    [Fact]
    public void Strip_Confirm_AsksInsideTheStrip_YesOrCancel()
    {
        OnSta(() =>
        {
            var (host, bar) = NewHost(1200);
            using var _ = host;
            var answers = new List<bool>();
            bar.Confirmed += (_, yes) => answers.Add(yes);
            bar.ShowConfirm(UpdateTexts.ConfirmSessions(2));
            Pump(50);
            Assert.Equal(UpdateBarState.Confirm, bar.State);
            Assert.Contains("2 sessioni aperte verranno chiuse", bar.Message);
            Assert.False(bar.WhatsNewVisible);
            Assert.Equal(["Aggiorna ora", "Annulla"], VisibleButtons(bar));
            Button(bar, "Annulla").PerformClick();
            Button(bar, "Aggiorna ora").PerformClick();
            Assert.Equal([false, true], answers);
        });
    }

    [Fact]
    public void Strip_Working_HasNoButtons_AndTheIconIsAnimated()
    {
        OnSta(() =>
        {
            var (host, bar) = NewHost(1200);
            using var _ = host;
            bar.ShowWorking(UpdateTexts.AppStep(UpdateAppStep.Preparing, Next));
            Pump(150);
            Assert.Equal(UpdateBarState.Working, bar.State);
            Assert.Equal("Preparo l'aggiornamento…", bar.Message);
            Assert.Empty(VisibleButtons(bar));
            Assert.False(bar.WhatsNewVisible);
            Assert.Equal(UpdateAnimationMode.Working, bar.Animation.Mode);
            Assert.True(bar.Animation.Running);
            int frame = bar.Animation.Frame;
            Pump(200);
            Assert.True(bar.Animation.Frame > frame, "l'icona non si muove");

            bar.HideBar();
            Pump(50);
            Assert.False(bar.Visible);
            Assert.False(bar.Animation.Running); // nascosta: niente lavoro inutile
        });
    }

    [Fact]
    public void Strip_Done_IsGreen_WithNewsAndOk_AndClosesByItself()
    {
        OnSta(() =>
        {
            var (host, bar) = NewHost(1200);
            using var _ = host;
            int dismissed = 0;
            bar.Dismissed += (_, _) => dismissed++;
            bar.ShowDone(Next);
            Pump(50);
            Assert.Equal(UpdateBarState.Done, bar.State);
            Assert.Equal("Fatto! RdpManager è aggiornato alla 9.9.9.", bar.Message);
            Assert.True(bar.WhatsNewVisible);
            Assert.Equal(["OK"], VisibleButtons(bar));
            Assert.Equal(ThemeManager.Current.GoodBack.ToArgb(), bar.BackColor.ToArgb());
            Button(bar, "OK").PerformClick();
            Assert.False(bar.Visible);
            Assert.Equal(1, dismissed);

            bar.AutoHideMilliseconds = 300;
            bar.ShowDone(Next);
            Assert.True(PumpUntil(() => !bar.Visible, 3000), "la striscia verde non si è chiusa da sola");
            Assert.Equal(UpdateBarState.Hidden, bar.State);
            Assert.Equal(2, dismissed);
        });
    }

    [Fact]
    public void Strip_Failed_IsRed_ShowsTheWholeMessage_AndStaysUntilOk()
    {
        OnSta(() =>
        {
            var (host, bar) = NewHost(900);
            using var _ = host;
            int logs = 0;
            bar.LogsClicked += (_, _) => logs++;
            const string message = "L'aggiornamento a RdpManager 9.9.9 non è riuscito: l'installer è terminato con il codice 5.\n\n" +
                                   "È stata riaperta la versione precedente (1.0.0). Dettagli nel log: C:\\Utenti\\prova\\aggiornamento.log";
            bar.AutoHideMilliseconds = 200;
            bar.ShowFailed(message);
            Pump(500);
            Assert.True(bar.Visible); // l'errore non sparisce da solo
            Assert.Equal(UpdateBarState.Failed, bar.State);
            Assert.Contains("non è riuscito", bar.Message);
            Assert.Contains("Dettagli nel log", bar.Message);
            Assert.Equal(ThemeManager.Current.BadBack.ToArgb(), bar.BackColor.ToArgb());
            Assert.Equal(UpdateAnimationMode.Failed, bar.Animation.Mode);
            bar.ClickLogsForTests();
            Assert.Equal(1, logs);
            Assert.Equal(["OK"], VisibleButtons(bar));
            Button(bar, "OK").PerformClick();
            Assert.False(bar.Visible);
        });
    }

    public static IEnumerable<object[]> Layouts() =>
        from width in new[] { 784, 1000, 1600 }
        from dark in new[] { false, true }
        from state in new[] { "offerta", "motivo", "conferma", "passo", "fatto", "errore" }
        from scale in new[] { 1.0f, 1.5f }
        select new object[] { width, dark, state, scale };

    /// <summary>In ogni stato, nei due temi e dalla finestra più stretta (800 di larghezza minima) a una larga: niente sovrapposti, niente testi tagliati, testo leggibile.</summary>
    [Fact]
    public void Strip_Done_CountsOnlyOnceItIsSeen_NotWhileTheWindowIsHiddenOrLocked()
    {
        OnSta(() =>
        {
            var (host, bar) = NewHost(1000);
            using var _ = host;
            bar.AutoHideMilliseconds = 500;
            host.Hide(); // finestra bloccata o nell'area di notifica
            bar.ShowDone(Next);
            Pump(800);   // il tempo passa mentre non si vede
            Assert.Equal(UpdateBarState.Done, bar.State);
            host.Show(); // sbloccata: la striscia deve restare il tempo intero, non sparire subito
            Pump(250);
            Assert.Equal(UpdateBarState.Done, bar.State);
            Assert.True(PumpUntil(() => bar.State == UpdateBarState.Hidden, 3000));
        });
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void Strip_EveryState_FitsWithoutOverlapsOrClippedText_AndIsReadable(int width, bool dark, string state, float scale)
    {
        OnSta(() =>
        {
            ThemeManager.SetTheme(dark ? AppTheme.Dark : AppTheme.Light);
            var (host, bar) = NewHost(width);
            using var _ = host;
            using var big = new Font(host.Font.FontFamily, host.Font.Size * scale);
            if (scale > 1)
            {
                // Come a 150%: finestra, carattere e pulsanti una volta e mezza.
                host.ClientSize = new Size((int)(width * scale), (int)(host.ClientSize.Height * scale));
                host.Font = big;
                bar.SetTouchTarget(48);
            }
            switch (state)
            {
                case "offerta": bar.ShowOffer(Next, null); break;
                case "motivo": bar.ShowOffer(Next, null, UpdateTexts.NotClosedDialogOpen); break;
                case "conferma": bar.ShowConfirm(UpdateTexts.ConfirmSessions(12)); break;
                case "passo": bar.ShowWorking(UpdateTexts.AppStep(UpdateAppStep.Closing, Next)); break;
                case "fatto": bar.ShowDone(Next); break;
                default:
                    bar.ShowFailed("L'aggiornamento a RdpManager 9.9.9 non è riuscito: dopo l'installazione la versione è illeggibile invece di 9.9.9.\n\n" +
                                   "È stata riaperta la versione precedente (1.0.0). Dettagli nel log: C:\\Users\\utente\\AppData\\Local\\RdpManager\\logs\\aggiornamento.log");
                    break;
            }
            Pump(100);
            var problems = DialogLayoutTests.Problems(host, new Rectangle(-20000, -20000, 40000, 40000));
            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
            Assert.True(bar.Bottom <= host.ClientSize.Height / 2, $"striscia troppo alta: {bar.Height}");
            foreach (var c in bar.Controls.Cast<Control>().Where(c => c.Visible && c is Label))
            {
                var fore = c is LinkLabel link ? link.LinkColor : c.ForeColor;
                Assert.True(Contrast(fore, bar.BackColor) >= 4.5, $"{c.Text}: contrasto {Contrast(fore, bar.BackColor):0.0} su {bar.BackColor}");
            }
        });
    }

    private static double Contrast(Color a, Color b)
    {
        static double L(Color c)
        {
            static double Ch(int v) { double s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
            return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
        }
        double la = L(a), lb = L(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    // ---------- la finestra del programma di aggiornamento ----------

    private UpdateJob Job(bool relaunch = true, UpdateWindowLook? look = null) => new(
        4242, Path.Combine(_dir, "RdpManager-Setup-9.9.9.exe"), new string('a', 64), Path.Combine(_dir, "inst"), Path.Combine(_dir, "riserva"),
        Next, new Version(1, 0, 0), Path.Combine(_dir, "aggiornamento.log"), Path.Combine(_dir, "setup.log"), null, false, relaunch, look);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Installer_LooksLikeTheMainWindow_WhereItWas_WithTheThemeColors(bool dark)
    {
        OnSta(() =>
        {
            var look = new UpdateWindowLook(20, 30, 600, 420, dark);
            var palette = dark ? ThemeManager.Dark : ThemeManager.Light;
            using var window = new UpdateRunnerWindow(Job(look: look), look.Bounds, palette);
            window.Show();
            Pump(150);
            Assert.Equal(FormBorderStyle.None, window.FormBorderStyle); // niente finestrella di dialogo
            Assert.Equal(look.Bounds, window.Bounds);
            Assert.False(window.TopMost); // non resta sopra a tutto
            Assert.True(window.ShowInTaskbar);
            Assert.Equal("RdpManager", window.Text);
            Assert.Equal(palette.Control.ToArgb(), window.BackColor.ToArgb());
            Assert.Equal(palette.Text.ToArgb(), window.MessageLabel.ForeColor.ToArgb());
            Assert.Equal("Installo RdpManager 9.9.9…", window.Message);
            Assert.Equal(UpdateTexts.RunnerHint(relaunch: true), window.Hint);
            Assert.True(window.Animation.Running);

            window.SetStep(UpdateRunStep.Reopening);
            Assert.Equal("Riapro RdpManager…", window.Message);
            window.SetStep(UpdateRunStep.RollingBack);
            Assert.Contains("1.0.0", window.Message);
        });
    }

    [Fact]
    public void Installer_WithoutRelaunch_SaysItClosesByItself_AndShowsInstalledAtTheEnd()
    {
        OnSta(() =>
        {
            using var window = new UpdateRunnerWindow(Job(relaunch: false), new Rectangle(0, 0, 600, 400), ThemeManager.Light);
            window.Show();
            Pump(100);
            Assert.Equal(UpdateTexts.RunnerHint(relaunch: false), window.Hint);
            window.SetStep(UpdateRunStep.Installed);
            Assert.Equal("RdpManager 9.9.9 è installato.", window.Message);
            Assert.Equal(UpdateAnimationMode.Done, window.Animation.Mode);
        });
    }

    [Fact]
    public void Installer_CannotBeClosedByTheUserWhileItWorks()
    {
        OnSta(() =>
        {
            using var window = new UpdateRunnerWindow(Job(), new Rectangle(0, 0, 600, 400), ThemeManager.Light);
            window.Show();
            Pump(100);
            window.Close(); // come Alt+F4: chiudere a metà lascerebbe l'installazione senza nessuno che la segue
            Pump(100);
            Assert.False(window.IsDisposed);
            Assert.True(window.Visible);
            window.Finish();
            Pump(100);
            Assert.True(window.IsDisposed || !window.Visible);
        });
    }

    [Theory]
    [InlineData(420, 260, false, 1.0f)]  // la misura minima
    [InlineData(630, 470, true, 1.0f)]
    [InlineData(1400, 900, false, 1.0f)] // finestra principale normale (fuori dallo schermo finto: non importa)
    [InlineData(630, 390, false, 1.5f)]  // la misura minima a 150% (420x260 logici)
    [InlineData(2100, 1350, true, 1.5f)]
    public void Installer_FitsWithoutOverlapsOrClippedText(int width, int height, bool dark, float scale)
    {
        OnSta(() =>
        {
            var bounds = new Rectangle(0, 0, width, height);
            using var window = new UpdateRunnerWindow(Job(), bounds, dark ? ThemeManager.Dark : ThemeManager.Light);
            using var big = new Font(window.Font.FontFamily, window.Font.Size * scale);
            if (scale > 1)
                window.Font = big; // come a 150%: anche il testo grande segue il carattere della finestra
            window.SetStep(UpdateRunStep.RollingBack); // il testo più lungo
            window.Show();
            Pump(150);
            var problems = DialogLayoutTests.Problems(window, new Rectangle(-20000, -20000, 40000, 40000));
            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
            Assert.True(window.ClientRectangle.Contains(window.MessageLabel.Bounds));
            Assert.True(window.ClientRectangle.Contains(window.Animation.Bounds));
        });
    }

    /// <summary>Processo dell'app che di sicuro non ha finestre: la finestra del programma di aggiornamento compare subito.</summary>
    private const int GoneApp = 0x7FFFFFF0;

    private UpdateJob RunnerJob(bool relaunch) => Job(relaunch) with { AppProcessId = GoneApp };

    /// <summary>Ambiente finto del programma di aggiornamento (come nelle prove del nucleo), con un'attesa da trattenere.</summary>
    private sealed class RunnerEnv : IUpdateEnvironment
    {
        public ManualResetEventSlim? HoldAppExit;
        public Exception? InstallerFails;
        public readonly List<(string Exe, IReadOnlyList<string> Args)> Launched = [];
        private bool _installed;

        public bool WaitForExit(int processId, TimeSpan timeout)
        {
            HoldAppExit?.Wait(TimeSpan.FromSeconds(10));
            return true;
        }

        public bool FileExists(string path) => true;
        public bool VerifySha256(string path, string sha256) => true;

        public int? RunInstaller(string path, string arguments, TimeSpan timeout)
        {
            if (InstallerFails is not null)
                throw InstallerFails;
            _installed = true;
            return 0;
        }

        public Version? FileVersion(string exePath) => exePath.Contains("riserva") || !_installed ? new Version(1, 0, 0) : Next;
        public void Restore(string backup, string target) => _installed = false;
        public void Launch(string exePath, IReadOnlyList<string> arguments) => Launched.Add((exePath, arguments));
        public bool StopVpnService(Action<string> log) => true;
    }

    private UpdateRunnerWindow QuickWindow(UpdateJob job)
    {
        var window = new UpdateRunnerWindow(job, new Rectangle(0, 0, 640, 400), ThemeManager.Light)
        {
            ReopenWait = TimeSpan.FromMilliseconds(300),
            InstalledPause = TimeSpan.FromMilliseconds(300),
        };
        return window;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Updater_DrivenByTheRunner_ShowsItself_FollowsTheSteps_AndClosesAtTheEnd(bool relaunch)
    {
        using var shown = new ManualResetEventSlim();
        var env = new RunnerEnv { HoldAppExit = shown }; // l'app «si chiude» quando la finestra è comparsa, come davvero
        var log = new List<string>();
        UpdateRunResult? result = null;
        UpdateRunnerWindow? window = null;
        OnSta(() =>
        {
            var job = RunnerJob(relaunch);
            result = UpdateRunnerWindow.RunWithWindow(job, env, line => { lock (log) log.Add(line); }, () =>
            {
                window = QuickWindow(job);
                window.Shown += (_, _) => shown.Set();
                return window;
            });
        });
        Assert.NotNull(result);
        Assert.Equal(UpdateRunOutcome.Installed, result.Outcome);
        Assert.Equal(relaunch, result.Relaunched is not null);
        Assert.NotNull(window);
        Assert.True(window.WasShown);
        Assert.True(window.IsDisposed);
        Assert.Equal(relaunch ? UpdateRunStep.Reopening : UpdateRunStep.Installed, window.Step);
        if (relaunch)
            Assert.Contains(UpdateJob.SucceededArgument, Assert.Single(env.Launched).Args);
        else
            Assert.Empty(env.Launched);
        Assert.Contains(log, l => l.StartsWith("Esito: ", StringComparison.Ordinal));
    }

    [Fact]
    public void Updater_AWindowThatFailsWhileDrawing_IsDropped_AndTheUpdateGoesOn()
    {
        using var painted = new ManualResetEventSlim();
        var env = new RunnerEnv { HoldAppExit = painted };
        var log = new List<string>();
        UpdateRunResult? result = null;
        OnSta(() =>
        {
            var job = RunnerJob(relaunch: true);
            result = UpdateRunnerWindow.RunWithWindow(job, env, line => { lock (log) log.Add(line); }, () =>
            {
                var window = QuickWindow(job);
                window.PaintFaultForTests = () =>
                {
                    painted.Set(); // il programma di aggiornamento va avanti solo dopo l'errore della finestra
                    throw new InvalidOperationException("disegno rotto (prova)");
                };
                return window;
            });
        });
        Assert.NotNull(result);
        Assert.Equal(UpdateRunOutcome.Installed, result.Outcome);
        Assert.NotNull(result.Relaunched);
        Assert.Contains(UpdateJob.SucceededArgument, Assert.Single(env.Launched).Args);
        Assert.Contains(log, l => l.Contains("Finestra del programma di aggiornamento", StringComparison.Ordinal) && l.Contains("disegno rotto (prova)", StringComparison.Ordinal));
    }

    [Fact]
    public void Updater_WhenTheWindowCannotBeCreated_UpdatesWithoutIt()
    {
        var env = new RunnerEnv();
        var log = new List<string>();
        UpdateRunResult? result = null;
        OnSta(() => result = UpdateRunnerWindow.RunWithWindow(RunnerJob(relaunch: true), env, log.Add,
            () => throw new InvalidOperationException("niente finestra (prova)")));
        Assert.NotNull(result);
        Assert.Equal(UpdateRunOutcome.Installed, result.Outcome);
        Assert.NotNull(result.Relaunched);
        Assert.Contains(UpdateJob.SucceededArgument, Assert.Single(env.Launched).Args);
        Assert.Contains(log, l => l.Contains("niente finestra (prova)", StringComparison.Ordinal));
    }

    [Fact]
    public void Updater_WhenTheRunnerCrashes_ReopensTheAppWithTheMessage()
    {
        var env = new RunnerEnv { InstallerFails = new InvalidCastException("guasto imprevisto (prova)") };
        UpdateRunResult? result = new(UpdateRunOutcome.Installed, "", false, null);
        UpdateRunnerWindow? window = null;
        OnSta(() =>
        {
            var job = RunnerJob(relaunch: true);
            result = UpdateRunnerWindow.RunWithWindow(job, env, _ => { }, () => window = QuickWindow(job));
        });
        Assert.Null(result);
        var (exe, args) = Assert.Single(env.Launched);
        Assert.Equal(Path.Combine(_dir, "inst", UpdateJob.ExeName), exe);
        int i = args.ToList().IndexOf(UpdateJob.FailedArgument);
        Assert.True(i >= 0 && args[i + 1].Contains("guasto imprevisto (prova)", StringComparison.Ordinal));
        Assert.True(window!.IsDisposed);
    }

    // ---------- nella finestra principale ----------

    private ConnectionStore StoreWith(params RdpConnection[] connections)
    {
        var store = new ConnectionStore(Path.Combine(_dir, "connections.json"));
        store.Save(new ConnectionsDocument { Connections = connections.ToList() });
        return store;
    }

    private static RdpConnection Unreachable(string name) =>
        new() { Name = name, Host = "host-inesistente.invalid", Username = "utente" };

    private void UseFakeInstall(MainForm form)
    {
        var install = Path.Combine(_dir, "installata");
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(install, UpdateJob.ExeName), "MZ app finta");
        File.WriteAllText(Path.Combine(install, InstallLocation.UninstallerName), "MZ disinstallatore finto");
        form.InstallDirOverride = install;
        form.UpdateRunnerFolder = Path.Combine(_dir, "update-runner");
        form.VpnStopper = null;
        form.PortableOverride = false;
    }

    private void PrepareVerified(MainForm form)
    {
        var path = Path.Combine(_dir, "RdpManager-Setup-9.9.9.exe");
        File.WriteAllText(path, "MZ installer finto");
        var release = new ReleaseInfo("v9.9.9", Next, "https://github.com/niko9090/RdpManager/releases/tag/v9.9.9", null);
        Assert.True(form.Updates.Accept(release, new UpdateDownloadResult(UpdateDownloadStatus.Verified, path, "ok", Sha256Sums.ComputeHex(path))));
    }

    [Fact]
    public void MainWindow_TheOfferIsAStripUnderTheMenu_NotASeparateWindow()
    {
        OnSta(() =>
        {
            using var form = new MainForm(StoreWith(Unreachable("Uno"))) { StartPosition = FormStartPosition.Manual, Location = new Point(0, 0) };
            form.StartInstaller = _ => throw new InvalidOperationException("nelle prove non si avvia nessun installer");
            UseFakeInstall(form);
            form.Show();
            Pump(300);
            int windows = Application.OpenForms.Count;
            PrepareVerified(form);
            form.ShowUpdateOffer();
            Pump(200);
            var bar = form.UpdateStrip;
            Assert.Equal(UpdateBarState.Offer, bar.State);
            Assert.True(bar.Visible);
            Assert.Equal(windows, Application.OpenForms.Count); // nessuna finestra in più
            var menu = form.MainMenuStrip!;
            var root = form.Controls.OfType<Panel>().Single(p => p.Dock == DockStyle.Fill);
            Assert.True(menu.Bottom == bar.Top && bar.Bottom == root.Top, $"menu {menu.Bounds}, striscia {bar.Bounds}, contenuto {root.Bounds}");

            // Più tardi: la striscia sparisce e si ripropone dopo 24 ore.
            Button(bar, "Più tardi").PerformClick();
            Pump(100);
            Assert.False(bar.Visible);
            Assert.False(form.Updates.ShouldOffer(DateTime.UtcNow));
            Assert.True(form.Updates.ShouldOffer(DateTime.UtcNow.AddHours(25)));
            form.ExitApp();
            Pump(200);
        });
    }

    [Fact]
    public void MainWindow_UpdateNow_AsksInTheStrip_ShowsTheSteps_AndPassesTheWindowLookToTheUpdater()
    {
        var started = new List<ProcessStartInfo>();
        var messages = new List<string>();
        Rectangle bounds = default;
        OnSta(() =>
        {
            using var form = new MainForm(StoreWith(Unreachable("Uno"))) { StartPosition = FormStartPosition.Manual, Location = new Point(10, 20) };
            form.StartInstaller = started.Add;
            UseFakeInstall(form);
            form.Document.Settings.Theme = AppTheme.Dark;
            form.ApplyThemeForTests();
            form.Show();
            Pump(300);
            form.OpenSession(form.Document.Connections[0]);
            Pump(200);
            PrepareVerified(form);
            form.ShowUpdateOffer();
            var bar = form.UpdateStrip;
            bar.MessageChanged += (_, _) => messages.Add(bar.Message);

            // Con una sessione aperta la conferma è nella striscia; «Annulla» torna all'offerta.
            Button(bar, "Aggiorna ora").PerformClick();
            Pump(100);
            Assert.Equal(UpdateBarState.Confirm, bar.State);
            Assert.Equal(UpdateTexts.ConfirmSessions(1), bar.Message);
            Button(bar, "Annulla").PerformClick();
            Pump(100);
            Assert.Equal(UpdateBarState.Offer, bar.State);
            Assert.Empty(started);

            Button(bar, "Aggiorna ora").PerformClick();
            Pump(100);
            bounds = form.Bounds;
            Button(bar, "Aggiorna ora").PerformClick(); // conferma
            Assert.True(PumpUntil(() => form.IsDisposed, 15_000), "la finestra non si è chiusa per aggiornare");
        });
        Assert.Contains("Preparo l'aggiornamento…", messages);
        Assert.Contains(UpdateTexts.AppStep(UpdateAppStep.Closing, Next), messages);
        Assert.True(messages.IndexOf("Preparo l'aggiornamento…") < messages.IndexOf(UpdateTexts.AppStep(UpdateAppStep.Closing, Next)));
        var job = UpdateJob.TryParse(Assert.Single(started).ArgumentList.ToList());
        Assert.NotNull(job);
        Assert.True(job.Relaunch);
        Assert.NotNull(job.Look);
        Assert.True(job.Look.Dark);
        // La parte visibile della finestra (senza i bordi invisibili di Windows): dentro i limiti della finestra.
        Assert.True(bounds.Contains(job.Look.Bounds), $"{job.Look.Bounds} non sta in {bounds}");
        Assert.True(job.Look.Width >= bounds.Width - 20 && job.Look.Height >= bounds.Height - 20);
    }

    [Fact]
    public void MainWindow_ClosingSessionsIsShownWhileTheyDisconnect()
    {
        var started = new List<ProcessStartInfo>();
        var messages = new List<string>();
        OnSta(() =>
        {
            using var form = new MainForm(StoreWith(Unreachable("Uno"))) { StartPosition = FormStartPosition.Manual };
            form.StartInstaller = started.Add;
            UseFakeInstall(form);
            form.ConfirmOverride = _ => true;
            form.Show();
            Pump(300);
            form.OpenSession(form.Document.Connections[0]);
            Pump(200);
            var view = form.CurrentView!;
            view.SetStateForTests(SessionState.Connecting, "Connessione…"); // ancora aperta: la chiusura la aspetta
            PrepareVerified(form);
            form.ShowUpdateOffer();
            var bar = form.UpdateStrip;
            bar.MessageChanged += (_, _) => messages.Add(bar.Message);
            form.InstallNow();
            Assert.True(PumpUntil(() => messages.Contains("Chiudo le sessioni…") && form.ShutdownInProgress, 10_000));
            Assert.False(form.IsDisposed);
            view.SetStateForTests(SessionState.Disconnected, "Disconnessa");
            Assert.True(PumpUntil(() => form.IsDisposed, 10_000));
        });
        Assert.Equal(UpdateTexts.AppStep(UpdateAppStep.Closing, Next), messages[^1]);
        Assert.Single(started);
    }

    [Fact]
    public void MainWindow_ATamperedInstaller_IsReportedInTheRedStrip()
    {
        var started = new List<ProcessStartInfo>();
        OnSta(() =>
        {
            using var form = new MainForm(StoreWith(Unreachable("Uno"))) { StartPosition = FormStartPosition.Manual };
            form.StartInstaller = started.Add;
            UseFakeInstall(form);
            form.Show();
            Pump(300);
            PrepareVerified(form);
            File.AppendAllText(form.Updates.Ready!.InstallerPath, "manomesso");
            form.ShowUpdateOffer();
            Button(form.UpdateStrip, "Aggiorna ora").PerformClick();
            Assert.True(PumpUntil(() => form.UpdateStrip.State == UpdateBarState.Failed, 3000));
            Assert.Equal(UpdateTexts.TamperedInstaller, form.UpdateStrip.Message);
            Assert.False(form.IsDisposed);
            form.ExitApp();
            Pump(200);
        });
        Assert.Empty(started);
    }

    [Fact]
    public void MainWindow_AfterTheUpdate_TheGreenStripSaysDone()
    {
        OnSta(() =>
        {
            using var form = new MainForm(StoreWith(Unreachable("Uno"))) { StartPosition = FormStartPosition.Manual, JustUpdated = true };
            form.Show();
            Assert.True(PumpUntil(() => form.UpdateStrip.State == UpdateBarState.Done, 3000));
            Assert.True(form.UpdateStrip.Visible);
            Assert.Equal(UpdateTexts.JustUpdated(AppInfo.Version), form.UpdateStrip.Message);
            Button(form.UpdateStrip, "OK").PerformClick();
            Pump(100);
            Assert.False(form.UpdateStrip.Visible);
            form.ExitApp();
            Pump(200);
        });
    }

    [Fact]
    public void MainWindow_AnUpdateByAnOlderUpdater_IsRecognizedFromTheLastLaunchedVersion_Once()
    {
        // 1.22.x → 1.23.0: il programma di aggiornamento della 1.22 non passa --aggiornato. La versione dell'ultimo
        // avvio salvata nelle impostazioni basta: «Fatto!» una volta sola, poi la versione salvata è quella in uso.
        OnSta(() =>
        {
            var store = new ConnectionStore(Path.Combine(_dir, "connections.json"));
            var doc = new ConnectionsDocument { Connections = [Unreachable("Uno")] };
            doc.Settings.LastLaunchedVersion = "1.0.0";
            store.Save(doc);
            int done = 0;
            using (var form = new MainForm(store) { StartPosition = FormStartPosition.Manual, TrackLaunchedVersion = true, JustUpdated = true })
            {
                form.UpdateStrip.MessageChanged += (_, _) => { if (form.UpdateStrip.State == UpdateBarState.Done) done++; };
                form.Show();
                Assert.True(PumpUntil(() => form.UpdateStrip.State == UpdateBarState.Done, 3000));
                Pump(200);
                Assert.Equal(1, done); // anche con --aggiornato arrivato insieme: una striscia sola
                Assert.Equal(UpdateTexts.JustUpdated(AppInfo.Version), form.UpdateStrip.Message);
                form.ExitApp();
                Pump(200);
            }
            Assert.Equal(LaunchedVersion.Format(AppInfo.Version), new ConnectionStore(store.FilePath).Load().Settings.LastLaunchedVersion);

            // Avvio dopo: stessa versione, niente striscia.
            using (var again = new MainForm(new ConnectionStore(store.FilePath)) { StartPosition = FormStartPosition.Manual, TrackLaunchedVersion = true })
            {
                again.Show();
                Pump(400);
                Assert.Equal(UpdateBarState.Hidden, again.UpdateStrip.State);
                again.ExitApp();
                Pump(200);
            }
        });
    }

    [Fact]
    public void MainWindow_DataFromBeforeTheLastLaunchedVersion_MeansUpdated_ANewInstallSaysNothing()
    {
        OnSta(() =>
        {
            // Dati scritti da una versione di prima (senza la versione dell'ultimo avvio): era una versione più vecchia.
            using (var form = new MainForm(StoreWith(Unreachable("Uno"))) { StartPosition = FormStartPosition.Manual, TrackLaunchedVersion = true })
            {
                form.Show();
                Assert.True(PumpUntil(() => form.UpdateStrip.State == UpdateBarState.Done, 3000));
                form.ExitApp();
                Pump(200);
            }

            // Installazione nuova: nessun file dei dati, nessuna striscia (e nessun file creato solo per la versione).
            var fresh = Path.Combine(_dir, "nuovo", "connections.json");
            using (var form = new MainForm(new ConnectionStore(fresh)) { StartPosition = FormStartPosition.Manual, TrackLaunchedVersion = true })
            {
                form.Show();
                Pump(400);
                Assert.Equal(UpdateBarState.Hidden, form.UpdateStrip.State);
                Assert.Equal(LaunchedVersion.Format(AppInfo.Version), form.Document.Settings.LastLaunchedVersion);
                form.ExitApp();
                Pump(200);
            }
        });
    }

    /// <summary>
    /// «Aggiorna ora» con la copia di riserva trattenuta finché la prova non la lascia andare (il servizio della VPN «si
    /// ferma» con calma): intanto si può fare di tutto nella finestra.
    /// </summary>
    private MainForm StartPreparing(List<ProcessStartInfo> started, ManualResetEventSlim gate, Action<MainForm>? before = null)
    {
        var form = new MainForm(StoreWith(Unreachable("Uno"))) { StartPosition = FormStartPosition.Manual, ClosingPauseMilliseconds = 0 };
        form.StartInstaller = started.Add;
        UseFakeInstall(form);
        form.VpnStopper = _ => gate.Wait(TimeSpan.FromSeconds(10));
        before?.Invoke(form);
        form.Show();
        Pump(300);
        PrepareVerified(form);
        form.ShowUpdateOffer();
        form.InstallNow();
        Assert.True(PumpUntil(() => form.UpdateStrip.Message == UpdateTexts.AppStep(UpdateAppStep.Preparing, Next), 3000));
        return form;
    }

    [Fact]
    public void MainWindow_ADialogOpenedWhilePreparing_KeepsTheWindow_BackToTheOfferWithTheReason()
    {
        var started = new List<ProcessStartInfo>();
        OnSta(() =>
        {
            using var gate = new ManualResetEventSlim();
            using var form = StartPreparing(started, gate);
            form.Enabled = false; // un dialogo modale aperto nel frattempo (impostazioni, modifica di una connessione)
            gate.Set();
            Assert.True(PumpUntil(() => form.UpdateStrip.State == UpdateBarState.Offer, 10_000));
            Pump(300);
            Assert.False(form.IsDisposed);
            Assert.False(form.ShutdownInProgress);
            Assert.Contains(UpdateTexts.NotClosedDialogOpen, form.UpdateStrip.Message);
            Assert.Contains(UpdateTexts.Offer(Next), form.UpdateStrip.Message);
            form.Enabled = true;
            form.ExitApp();
            Pump(200);
        });
        Assert.Empty(started);
    }

    [Fact]
    public void MainWindow_LockedWhilePreparing_StaysLocked_AndTheOfferIsThereAfterTheUnlock()
    {
        var started = new List<ProcessStartInfo>();
        OnSta(() =>
        {
            using var gate = new ManualResetEventSlim();
            using var form = StartPreparing(started, gate);
            form.Document.Settings.LockPin = PinLock.Create("2580", 10_000);
            form.LockApp();
            gate.Set();
            Assert.True(PumpUntil(() => form.UpdateStrip.State == UpdateBarState.Offer, 10_000));
            Pump(300);
            Assert.False(form.IsDisposed);
            Assert.True(form.IsLocked);
            Assert.False(form.Visible); // la finestra non ricompare sotto la schermata del PIN
            Assert.Contains(UpdateTexts.NotClosedLocked, form.UpdateStrip.Message);
            form.LockScreen!.PinBox.Text = "2580";
            form.LockScreen.TryUnlock();
            Assert.True(PumpUntil(() => !form.IsLocked && form.UpdateStrip.Visible, 3000));
            form.ExitApp();
            Pump(200);
        });
        Assert.Empty(started);
    }

    [Fact]
    public void MainWindow_InstallerChangedWhilePreparing_IsReportedInTheRedStrip_AndNothingStarts()
    {
        var started = new List<ProcessStartInfo>();
        OnSta(() =>
        {
            using var gate = new ManualResetEventSlim();
            using var form = StartPreparing(started, gate);
            File.AppendAllText(form.Updates.Ready!.InstallerPath, "manomesso");
            gate.Set();
            Assert.True(PumpUntil(() => form.UpdateStrip.State == UpdateBarState.Failed, 10_000));
            Pump(300);
            Assert.False(form.IsDisposed);
            Assert.Equal(UpdateTexts.TamperedInstaller, form.UpdateStrip.Message);
            form.ExitApp();
            Pump(200);
        });
        Assert.Empty(started);
    }

    [Fact]
    public void MainWindow_AnotherVersionReadyWhilePreparing_IsOffered_InsteadOfInstallingTheOldOne()
    {
        var started = new List<ProcessStartInfo>();
        OnSta(() =>
        {
            using var gate = new ManualResetEventSlim();
            using var form = StartPreparing(started, gate);
            var newer = new Version(9, 9, 10);
            var path = Path.Combine(_dir, "RdpManager-Setup-9.9.10.exe");
            File.WriteAllText(path, "MZ installer più nuovo");
            Assert.True(form.Updates.Accept(new ReleaseInfo("v9.9.10", newer, "https://github.com/niko9090/RdpManager/releases/tag/v9.9.10", null),
                new UpdateDownloadResult(UpdateDownloadStatus.Verified, path, "ok", Sha256Sums.ComputeHex(path))));
            gate.Set();
            Assert.True(PumpUntil(() => form.UpdateStrip.State == UpdateBarState.Offer, 10_000));
            Pump(300);
            Assert.False(form.IsDisposed);
            Assert.Contains(UpdateTexts.Offer(newer), form.UpdateStrip.Message);
            Assert.Contains(UpdateTexts.NotClosedOtherVersion, form.UpdateStrip.Message);
            form.ExitApp();
            Pump(200);
        });
        Assert.Empty(started);
    }

    [Fact]
    public void MainWindow_ASessionOpenedWhilePreparing_IsAskedAgainInTheStrip_ThenTheUpdateGoesOn()
    {
        var started = new List<ProcessStartInfo>();
        OnSta(() =>
        {
            using var gate = new ManualResetEventSlim();
            using var form = StartPreparing(started, gate);
            form.OpenSession(form.Document.Connections[0]); // all'inizio non c'erano sessioni
            Pump(200);
            gate.Set();
            Assert.True(PumpUntil(() => form.UpdateStrip.State == UpdateBarState.Confirm, 10_000));
            Pump(300);
            Assert.False(form.IsDisposed);
            Assert.Equal(UpdateTexts.ConfirmSessions(1), form.UpdateStrip.Message);
            Assert.Empty(started);
            Button(form.UpdateStrip, "Aggiorna ora").PerformClick(); // sì: si chiude e si aggiorna (copia già pronta)
            Assert.True(PumpUntil(() => form.IsDisposed, 15_000), "la finestra non si è chiusa per aggiornare");
        });
        Assert.Single(started);
    }

    [Fact]
    public void MainWindow_ClosingWhilePreparing_MeansUpdateAndClose()
    {
        var started = new List<ProcessStartInfo>();
        OnSta(() =>
        {
            using var gate = new ManualResetEventSlim();
            using var form = StartPreparing(started, gate);
            form.Close(); // la X (o «Esci») mentre si prepara: si aspetta la copia, poi si chiude per aggiornare
            Pump(300);
            Assert.False(form.IsDisposed);
            Assert.Equal(UpdateTexts.AppStep(UpdateAppStep.Preparing, Next), form.UpdateStrip.Message);
            Assert.Equal(UpdateTexts.ClosesWhenReady, form.NoticeText);
            gate.Set();
            Assert.True(PumpUntil(() => form.IsDisposed, 15_000), "la finestra non si è chiusa per aggiornare");
        });
        Assert.Single(started);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // con «Alla chiusura» scelto prima: nemmeno così parte una seconda copia o il programma di aggiornamento
    public void MainWindow_ClosingTwiceWhilePreparing_LeavesAtOnce_WithoutUpdating(bool installOnExit)
    {
        var started = new List<ProcessStartInfo>();
        int stops = 0;
        Task? copy = null;
        using var gate = new ManualResetEventSlim();
        OnSta(() =>
        {
            using var form = StartPreparing(started, gate, f =>
            {
                f.VpnStopper = _ => { Interlocked.Increment(ref stops); return gate.Wait(TimeSpan.FromSeconds(10)); };
                if (installOnExit)
                    f.Updates.Choose(UpdateChoice.OnExit, DateTime.UtcNow);
            });
            form.Close(); // la prima volta: aggiorna e chiudi, si aspetta la copia
            Pump(200);
            Assert.False(form.IsDisposed);
            // La seconda: la copia può non finire mai (disco lento, antivirus), quindi si esce subito senza aggiornare.
            form.Close();
            Assert.True(PumpUntil(() => form.IsDisposed, 5000), "la seconda chiusura non ha chiuso RdpManager");
            copy = form.BackupCopyForTests;
        });
        gate.Set();
        copy?.Wait(TimeSpan.FromSeconds(10)); // la copia lasciata indietro finisce prima che la prova cancelli la sua cartella
        Assert.Empty(started);
        Assert.Equal(1, stops);
    }

    [Fact]
    public void MainWindow_ABackupThatTakesTooLong_IsGivenUp_BackToTheOffer_AndThatSameCopyIsAwaitedNextTime()
    {
        var started = new List<ProcessStartInfo>();
        int stops = 0;
        using var gate = new ManualResetEventSlim();
        OnSta(() =>
        {
            using var form = StartPreparing(started, gate, f =>
            {
                f.BackupTimeLimit = TimeSpan.FromMilliseconds(400);
                f.VpnStopper = _ => { Interlocked.Increment(ref stops); return gate.Wait(TimeSpan.FromSeconds(10)); };
            });
            Assert.True(PumpUntil(() => form.UpdateStrip.State == UpdateBarState.Offer, 5000), "la preparazione non si è fermata");
            Assert.Contains(UpdateTexts.BackupTooSlow, form.UpdateStrip.Message);
            Assert.Contains(UpdateTexts.Offer(Next), form.UpdateStrip.Message);
            Assert.False(form.IsDisposed);
            // Di nuovo «Aggiorna ora» con la copia di prima ancora in corso: si aspetta quella, non ne parte un'altra.
            form.BackupTimeLimit = TimeSpan.FromSeconds(10);
            Button(form.UpdateStrip, "Aggiorna ora").PerformClick();
            Assert.True(PumpUntil(() => form.UpdateStrip.Message == UpdateTexts.AppStep(UpdateAppStep.Preparing, Next), 3000));
            gate.Set();
            Assert.True(PumpUntil(() => form.IsDisposed, 15_000), "la finestra non si è chiusa per aggiornare");
        });
        Assert.Single(started);
        Assert.Equal(1, stops);
    }

    [Theory]
    [InlineData("intatta", 1)]
    [InlineData("sparita", 2)] // svuotata, per esempio da un'altra istanza con «--dati»
    [InlineData("a metà", 2)]  // rifatta a metà: manca un file
    public void MainWindow_ABackupPreparedBefore_IsReusedOnlyIfItIsStillWhole(string backupState, int expectedCopies)
    {
        var started = new List<ProcessStartInfo>();
        int stops = 0;
        using var gate = new ManualResetEventSlim();
        OnSta(() =>
        {
            using var form = StartPreparing(started, gate,
                f => f.VpnStopper = _ => { Interlocked.Increment(ref stops); return gate.Wait(TimeSpan.FromSeconds(10)); });
            form.Enabled = false; // un dialogo aperto: la copia è pronta, ma non si chiude
            gate.Set();
            Assert.True(PumpUntil(() => form.UpdateStrip.State == UpdateBarState.Offer, 10_000));
            var backup = form.BackupDirForTests!;
            if (backupState == "sparita")
                Directory.Delete(backup, recursive: true);
            else if (backupState == "a metà")
                File.Delete(Path.Combine(backup, InstallLocation.UninstallerName));
            form.Enabled = true;
            Button(form.UpdateStrip, "Aggiorna ora").PerformClick();
            Assert.True(PumpUntil(() => form.IsDisposed, 15_000), "la finestra non si è chiusa per aggiornare");
        });
        Assert.Equal(expectedCopies, stops);
        var psi = Assert.Single(started);
        Assert.True(File.Exists(psi.FileName), psi.FileName);
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(psi.FileName)!, InstallLocation.UninstallerName)));
    }

    [Fact]
    public void MainWindow_DoneAfterTheUpdate_StaysItsWholeTimeAfterThePinUnlock()
    {
        OnSta(() =>
        {
            var store = new ConnectionStore(Path.Combine(_dir, "connections.json"));
            var doc = new ConnectionsDocument { Connections = [Unreachable("Uno")] };
            doc.Settings.LockPin = PinLock.Create("2580", 10_000);
            store.Save(doc);
            using var form = new MainForm(store) { StartPosition = FormStartPosition.Manual, JustUpdated = true };
            form.UpdateStrip.AutoHideMilliseconds = 600;
            form.Show();
            Assert.True(PumpUntil(() => form.LockScreen is { Visible: true }, 3000));
            Pump(900); // bloccata più a lungo del tempo della striscia
            form.LockScreen!.PinBox.Text = "2580";
            form.LockScreen.TryUnlock();
            Assert.True(PumpUntil(() => !form.IsLocked && form.Visible, 3000));
            Pump(250);
            Assert.Equal(UpdateBarState.Done, form.UpdateStrip.State); // non sparisce appena sbloccata
            Assert.True(form.UpdateStrip.Visible);
            Assert.True(PumpUntil(() => form.UpdateStrip.State == UpdateBarState.Hidden, 3000));
            form.ExitApp();
            Pump(200);
        });
    }

    [Fact]
    public void MainWindow_BackToAnOlderVersion_SaysNothing_AndRemembersTheVersionInUse()
    {
        OnSta(() =>
        {
            var store = new ConnectionStore(Path.Combine(_dir, "connections.json"));
            var doc = new ConnectionsDocument { Connections = [Unreachable("Uno")] };
            doc.Settings.LastLaunchedVersion = "99.0.0";
            store.Save(doc);
            using (var form = new MainForm(store) { StartPosition = FormStartPosition.Manual, TrackLaunchedVersion = true })
            {
                form.Show();
                Pump(400);
                Assert.Equal(UpdateBarState.Hidden, form.UpdateStrip.State);
                form.ExitApp();
                Pump(200);
            }
            Assert.Equal(LaunchedVersion.Format(AppInfo.Version), new ConnectionStore(store.FilePath).Load().Settings.LastLaunchedVersion);
        });
    }

    [Fact]
    public void MainWindow_AFailedUpdate_IsInTheRedStrip_NotInAMessageBox()
    {
        OnSta(() =>
        {
            using var form = new MainForm(StoreWith(Unreachable("Uno"))) { StartPosition = FormStartPosition.Manual };
            form.UpdateFailureMessage = "L'aggiornamento a RdpManager 9.9.9 non è riuscito: prova.\n\nÈ stata riaperta la versione precedente (1.0.0). Dettagli nel log: C:\\log.txt";
            form.Show();
            Assert.True(PumpUntil(() => form.UpdateStrip.State == UpdateBarState.Failed, 3000));
            Pump(300); // un MessageBox qui bloccherebbe la prova
            Assert.Contains("non è riuscito: prova.", form.UpdateStrip.Message);
            Assert.Contains("Dettagli nel log", form.UpdateStrip.Message);
            Assert.Null(form.UpdateFailureMessage);
            form.ExitApp();
            Pump(200);
        });
    }

    [Fact]
    public void MainWindow_InTheTray_TheBalloonTellsAndTheStripIsThereAtOpening()
    {
        var doc = new ConnectionsDocument { Connections = [Unreachable("Uno")] };
        doc.Settings.CloseToTray = true;
        doc.Settings.GlobalHotkey = "";
        OnSta(() =>
        {
            var store = new ConnectionStore(Path.Combine(_dir, "connections.json"));
            store.Save(doc);
            using var form = new MainForm(store, systemIntegration: true) { StartPosition = FormStartPosition.Manual };
            UseFakeInstall(form);
            form.Show();
            Pump(300);
            form.Close(); // nell'area di notifica
            Pump(200);
            Assert.False(form.Visible);
            PrepareVerified(form);
            form.ShowUpdateOffer();
            Pump(100);
            Assert.Equal(UpdateTexts.Offer(Next), form.LastBalloonTitle);
            Assert.Equal(UpdateBarState.Offer, form.UpdateStrip.State);
            Assert.Same(form, Assert.Single(Application.OpenForms.Cast<Form>())); // solo la finestra principale (nascosta)
            form.RestoreFromTray();
            Pump(200);
            Assert.True(form.UpdateStrip.Visible);
            form.ExitApp();
            Pump(200);
        });
    }

    [Fact]
    public void MainWindow_FullScreen_HidesTheStrip_LeavingShowsItAgain()
    {
        OnSta(() =>
        {
            using var form = new MainForm(StoreWith(Unreachable("Uno"))) { StartPosition = FormStartPosition.Manual };
            UseFakeInstall(form);
            form.Show();
            Pump(300);
            PrepareVerified(form);
            form.ShowUpdateOffer();
            Pump(100);
            Assert.True(form.UpdateStrip.Visible);
            form.ToggleFullScreen();
            Pump(200);
            Assert.False(form.UpdateStrip.Visible); // a schermo intero non sposta le sessioni
            form.ToggleFullScreen();
            Pump(200);
            Assert.True(form.UpdateStrip.Visible);
            Assert.Equal(UpdateBarState.Offer, form.UpdateStrip.State);
            form.ExitApp();
            Pump(200);
        });
    }
}
