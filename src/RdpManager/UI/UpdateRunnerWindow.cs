using System.Diagnostics;
using System.Runtime.InteropServices;
using RdpManager.Core;

namespace RdpManager.UI;

/// <summary>
/// La finestra del programma di aggiornamento (dalla 1.23.0, al posto della finestrella di dialogo con la barra): senza
/// bordi, con l'aspetto della finestra di RdpManager appena chiusa (stessa posizione e misura, colori del tema, logo che
/// lavora, «Installo RdpManager X…», poi «Riapro RdpManager…»), così sembra lo stesso programma che continua. Compare solo
/// quando la finestra principale è sparita, non resta mai sopra a tutto e si chiude quando RdpManager si è riaperto.
/// Il lavoro vero è in <see cref="UpdateRunner"/>, su un altro thread: la finestra è solo un abbellimento. Se non si crea,
/// o se lancia un'eccezione mentre disegna o si anima, si scrive nel log, la finestra sparisce e l'aggiornamento va avanti
/// lo stesso fino in fondo (vedi <see cref="RunWithWindow"/>).
/// </summary>
internal sealed class UpdateRunnerWindow : Form
{
    private readonly UpdateJob _job;
    private readonly ThemePalette _palette;
    private readonly Rectangle _bounds;
    private readonly UpdateAnimation _animation = new();
    private readonly Label _title = new() { AutoSize = false, UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft, Text = "RdpManager" };
    private readonly Label _message = new() { AutoSize = false, UseMnemonic = false, TextAlign = ContentAlignment.TopCenter };
    private readonly Label _hint = new() { AutoSize = false, UseMnemonic = false, TextAlign = ContentAlignment.TopCenter };
    private readonly System.Windows.Forms.Timer _watch = new() { Interval = 100 };
    private readonly System.Windows.Forms.Timer _finish = new();
    private HashSet<int> _instancesBeforeReopen = [];
    private bool _allowClose, _arranging;

    public UpdateRunnerWindow(UpdateJob job, Rectangle bounds, ThemePalette palette)
    {
        _job = job;
        _palette = palette;
        _bounds = bounds;
        AutoScaleMode = AutoScaleMode.None; // la misura arriva già in pixel veri: niente ridimensionamenti al caricamento
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = bounds;
        ShowInTaskbar = true;
        TopMost = false;
        MaximizeBox = false;
        Text = "RdpManager";
        Icon = AppIcon.Instance;
        Font = SystemFonts.MessageBoxFont ?? Font;
        DoubleBuffered = true;
        BackColor = palette.Control;
        ForeColor = palette.Text;
        _title.BackColor = palette.Window;
        _title.ForeColor = palette.Text;
        using (var lead = UiMetrics.Lead(Font))
            _message.Font = new Font(lead, FontStyle.Bold);
        _message.BackColor = _hint.BackColor = palette.Control;
        _message.ForeColor = palette.Text;
        _hint.ForeColor = palette.GrayText;
        _animation.BackColor = palette.Control;
        _animation.AccentColor = palette.Accent;
        _hint.Text = UpdateTexts.RunnerHint(job.Relaunch);
        Controls.AddRange([_title, _animation, _message, _hint]);
        SetStep(UpdateRunStep.WaitingForApp);
        _watch.Tick += (_, _) => ShowWhenTheAppIsGone();
    }

    public UpdateRunStep Step { get; private set; }

    public string Message => _message.Text;

    public string Hint => _hint.Text;

    internal Label MessageLabel => _message;

    internal UpdateAnimation Animation => _animation;

    /// <summary>Quanto si aspetta al massimo la finestra di RdpManager riaperto prima di chiudersi.</summary>
    internal TimeSpan ReopenWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Quanto resta «RdpManager X è installato.» senza riapertura («Alla chiusura»).</summary>
    internal TimeSpan InstalledPause { get; set; } = TimeSpan.FromSeconds(2.5);

    /// <summary>Vero dopo che la finestra è comparsa almeno una volta.</summary>
    internal bool WasShown { get; private set; }

    /// <summary>Per le prove: chiamata all'inizio di ogni disegno (per simulare una finestra che si rompe).</summary>
    internal Action? PaintFaultForTests { get; set; }

    public void SetStep(UpdateRunStep step)
    {
        Step = step;
        _message.Text = UpdateTexts.RunnerStep(step, _job.ExpectedVersion, _job.PreviousVersion);
        _animation.Mode = step == UpdateRunStep.Installed ? UpdateAnimationMode.Done : UpdateAnimationMode.Working;
        PerformLayout();
    }

    /// <summary>Fine del lavoro: ora la finestra si può chiudere (prima no, nemmeno con Alt+F4).</summary>
    public void Finish()
    {
        _allowClose = true;
        _watch.Stop();
        _finish.Stop();
        Close();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            const int CS_DROPSHADOW = 0x20000; // l'ombra delle finestre vere, anche senza bordi
            var cp = base.CreateParams;
            cp.ClassStyle |= CS_DROPSHADOW;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Angoli arrotondati come le finestre di Windows 11 (sulle versioni precedenti non fa nulla).
        int round = DWMWCP_ROUND;
        try { DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int)); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        Bounds = _bounds; // esattamente dove era la finestra principale, anche se Windows ha provato a spostarla
    }

    protected override void OnShown(EventArgs e)
    {
        WasShown = true;
        base.OnShown(e);
    }

    /// <summary>
    /// Con «Alla chiusura» l'utente ha già lasciato RdpManager e sta facendo altro: la finestra compare senza prendersi il
    /// fuoco. Con «Aggiorna ora» prende il posto della finestra appena chiusa, e il fuoco con lei.
    /// </summary>
    protected override bool ShowWithoutActivation => !_job.Relaunch || _job.Quiet; // l'aggiornamento automatico non prende mai il fuoco

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        // Il testo grande segue il carattere della finestra (cambio di dpi, carattere più grande).
        var old = _message.Font;
        using (var lead = UiMetrics.Lead(Font))
            _message.Font = new Font(lead, FontStyle.Bold);
        old.Dispose();
        PerformLayout();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Chiuderla a metà farebbe uscire il programma di aggiornamento con l'installazione in corso.
        if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
            e.Cancel = true;
        base.OnFormClosing(e);
    }

    private int TitleHeight => LogicalToDeviceUnits(32);

    /// <summary>
    /// Chi esegue la finestra (RunWithWindow): un'eccezione nei messaggi della finestra arriva qui. Con il modo
    /// «CatchException» ci penserebbe anche Application.ThreadException, ma se il modo non si è potuto impostare
    /// un'eccezione in WM_PAINT non risale fino al ciclo dei messaggi (passa da una chiamata di Windows) e fa cadere il processo.
    /// </summary>
    internal Action<Exception>? Faulted { get; set; }

    protected override void WndProc(ref Message m)
    {
        if (Faulted is not { } faulted)
        {
            WndProcCore(ref m);
            return;
        }
        try
        {
            WndProcCore(ref m);
        }
        catch (Exception ex)
        {
            faulted(ex);
        }
    }

    private void WndProcCore(ref Message m)
    {
        base.WndProc(ref m);
        // La fascia del titolo si trascina come quella di una finestra vera.
        const int WM_NCHITTEST = 0x84, HTCLIENT = 1, HTCAPTION = 2;
        if (m.Msg == WM_NCHITTEST && (int)m.Result == HTCLIENT)
        {
            var p = PointToClient(new Point(unchecked((short)(long)m.LParam), unchecked((short)((long)m.LParam >> 16))));
            if (p.Y < TitleHeight)
                m.Result = HTCAPTION;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        PaintFaultForTests?.Invoke();
        base.OnPaint(e);
        var g = e.Graphics;
        using (var band = new SolidBrush(_palette.Window))
            g.FillRectangle(band, 0, 0, ClientSize.Width, TitleHeight);
        int icon = LogicalToDeviceUnits(16);
        using (var small = new Icon(AppIcon.Instance, new Size(icon, icon)))
            g.DrawIcon(small, new Rectangle(LogicalToDeviceUnits(10), (TitleHeight - icon) / 2, icon, icon));
        using var border = new Pen(_palette.Border);
        g.DrawLine(border, 0, TitleHeight, ClientSize.Width, TitleHeight);
        g.DrawRectangle(border, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (_arranging)
            return;
        _arranging = true;
        try
        {
            Arrange();
        }
        finally
        {
            _arranging = false;
        }
    }

    /// <summary>Titolo in alto; logo, testo grande e riga piccola al centro dello spazio sotto, il testo a capo se serve.</summary>
    private void Arrange()
    {
        var flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl;
        int w = ClientSize.Width, h = ClientSize.Height;
        int left = LogicalToDeviceUnits(10) + LogicalToDeviceUnits(16) + LogicalToDeviceUnits(8);
        _title.Bounds = new Rectangle(left, 1, Math.Max(1, w - left - 2), TitleHeight - 2);
        int margin = LogicalToDeviceUnits(24), gap = LogicalToDeviceUnits(12);
        int textWidth = Math.Max(LogicalToDeviceUnits(120), w - 2 * margin);
        int messageHeight = TextRenderer.MeasureText(_message.Text, _message.Font, new Size(textWidth, int.MaxValue / 2), flags).Height + LogicalToDeviceUnits(2);
        int hintHeight = TextRenderer.MeasureText(_hint.Text, _hint.Font, new Size(textWidth, int.MaxValue / 2), flags).Height + LogicalToDeviceUnits(2);
        int area = h - TitleHeight;
        int side = Math.Clamp(area - messageHeight - hintHeight - 2 * gap - 2 * margin, LogicalToDeviceUnits(40), LogicalToDeviceUnits(88));
        int block = side + gap + messageHeight + gap / 2 + hintHeight;
        int top = TitleHeight + Math.Max(LogicalToDeviceUnits(8), (area - block) / 2);
        _animation.Bounds = new Rectangle((w - side) / 2, top, side, side);
        _message.Bounds = new Rectangle((w - textWidth) / 2, _animation.Bottom + gap, textWidth, messageHeight);
        _hint.Bounds = new Rectangle((w - textWidth) / 2, _message.Bottom + gap / 2, textWidth, hintHeight);
    }

    /// <summary>
    /// Compare quando la finestra principale non c'è più (o l'app è già chiusa): prima coprirebbe la striscia con
    /// «Chiudo le sessioni…». Prende il fuoco solo come una finestra normale e non resta sopra alle altre.
    /// </summary>
    private void ShowWhenTheAppIsGone()
    {
        if (Visible || IsDisposed)
        {
            _watch.Stop();
            return;
        }
        if (Step != UpdateRunStep.WaitingForApp || !AppWindows.HasVisibleWindow(_job.AppProcessId))
        {
            _watch.Stop();
            Show();
        }
    }

    /// <summary>Il passo arriva dal thread del programma di aggiornamento (un errore qui lo intercetta <see cref="UpdateRunner"/>).</summary>
    private void PostStep(UpdateRunStep step)
    {
        if (!IsDisposed && IsHandleCreated)
            BeginInvoke(() => SetStep(step));
    }

    /// <summary>Inizio: si aspetta che l'app sparisca per comparire.</summary>
    private void Start()
    {
        // Le altre finestre di RdpManager già aperte adesso non contano: si aspetta quella dell'app riaperta.
        _instancesBeforeReopen = AppWindows.OtherInstances(_job.AppProcessId);
        _watch.Start();
    }

    /// <summary>
    /// Dal thread del lavoro, a lavoro finito. Solo BeginInvoke protetto (niente await che riprende dopo la fine del ciclo
    /// dei messaggi): se la finestra non c'è più non succede nulla.
    /// </summary>
    private void PostDone(UpdateRunResult? result)
    {
        try
        {
            if (!IsDisposed && IsHandleCreated)
                BeginInvoke(() => OnDone(result));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // finestra già chiusa: niente da mostrare
        }
    }

    /// <summary>
    /// Lavoro finito: resta finché non c'è la finestra di RdpManager riaperto (al massimo <see cref="ReopenWait"/>, nessun
    /// vuoto fra le due) o il tempo di leggere «è installato», poi si chiude.
    /// </summary>
    private void OnDone(UpdateRunResult? result)
    {
        _watch.Stop();
        TimeSpan wait;
        if (Visible && result is { Relaunched: not null })
            wait = ReopenWait;
        else if (Visible && result is { Outcome: UpdateRunOutcome.Installed })
            wait = InstalledPause;
        else
        {
            Finish();
            return;
        }
        var until = DateTime.UtcNow + wait;
        bool waitForApp = result.Relaunched is not null;
        _finish.Interval = waitForApp ? 200 : Math.Max(1, (int)wait.TotalMilliseconds);
        _finish.Tick += (_, _) =>
        {
            if (DateTime.UtcNow >= until || !waitForApp
                || AppWindows.OtherInstances(_job.AppProcessId).Except(_instancesBeforeReopen).Any())
                Finish();
        };
        _finish.Start();
    }

    /// <summary>Esegue il programma di aggiornamento con la sua finestra; non chiede nulla all'utente.</summary>
    public static void RunUpdate(string[] args)
    {
        var job = UpdateJob.TryParse(args);
        var fallbackLog = Path.Combine(AppLog.DefaultDirectory, "aggiornamento.log");
        if (job is null)
        {
            SystemUpdateEnvironment.AppendLog(fallbackLog, "Programma di aggiornamento avviato con argomenti non validi: non faccio nulla");
            return;
        }
        void Log(string line) => SystemUpdateEnvironment.AppendLog(job.LogPath, line);
        // Un errore della finestra non deve mai aprire la finestra di errore di .NET (il suo «Esci» chiuderebbe il processo
        // a metà installazione): va nel log, la finestra sparisce e l'aggiornamento continua (vedi RunWithWindow).
        try
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        }
        catch (InvalidOperationException ex)
        {
            Log("Modo delle eccezioni non impostato: " + ex.Message);
        }
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log("Errore non gestito nel programma di aggiornamento: " + e.ExceptionObject);
        var env = new SystemUpdateEnvironment { VpnStopper = RdpManager.Vpn.VpnServiceStopper.StopSystemService, FolderProcesses = FolderProcesses.Find };
        if (!ShowsWindow(job))
        {
            Log("Aggiornamento automatico: nessuna finestra");
            RunSafely(job, env, Log, null);
            return;
        }
        RunWithWindow(job, env, Log, () => CreateWindow(job));
    }

    /// <summary>
    /// Con l'aggiornamento automatico la finestra compare solo se la finestra principale era visibile e RdpManager si riapre:
    /// alla chiusura, o con la finestra nell'area di notifica, si installa senza farsi vedere.
    /// </summary>
    internal static bool ShowsWindow(UpdateJob job) => !job.Quiet || (job.Relaunch && job.Look is not null);

    /// <summary>La finestra al posto e con il tema della finestra principale (senza l'aspetto: centro dello schermo, tema chiaro).</summary>
    private static UpdateRunnerWindow CreateWindow(UpdateJob job)
    {
        ThemeManager.SetTheme(job.Look?.Dark == true ? AppTheme.Dark : AppTheme.Light);
        var screens = Screen.AllScreens.Select(s => s.Bounds).ToList();
        var primary = Screen.PrimaryScreen?.WorkingArea ?? (screens.Count > 0 ? screens[0] : new Rectangle(0, 0, 1024, 768));
        return new UpdateRunnerWindow(job, UpdateWindowPlacement.Resolve(job.Look, screens, primary), ThemeManager.Current);
    }

    /// <summary>
    /// Il programma di aggiornamento con la finestra come abbellimento. Il lavoro parte su un altro thread qualunque cosa
    /// succeda alla finestra:
    /// <list type="bullet">
    /// <item>se la finestra non si crea, si aggiorna senza finestra (come una volta senza la finestrella);</item>
    /// <item>se la finestra lancia un'eccezione (disegno, animazione, timer, passi), si scrive nel log e la finestra sparisce;</item>
    /// <item>si esce solo a lavoro finito: mai con l'installazione, il ripristino o la riapertura a metà.</item>
    /// </list>
    /// </summary>
    /// <returns>L'esito del programma di aggiornamento (null se si è interrotto per un errore imprevisto).</returns>
    internal static UpdateRunResult? RunWithWindow(UpdateJob job, IUpdateEnvironment env, Action<string> log, Func<UpdateRunnerWindow> createWindow)
    {
        UpdateRunnerWindow? window = null;
        try
        {
            window = createWindow();
            _ = window.Handle; // i passi arrivano da un altro thread con BeginInvoke: la finestra deve esistere (ancora nascosta)
        }
        catch (Exception ex)
        {
            log("Finestra del programma di aggiornamento non creata, aggiorno senza: " + ex);
            Drop(window, log);
            window = null;
        }
        if (window is null)
            return RunSafely(job, env, log, null);

        var shown = window;
        shown.BeginInvoke(shown.Start); // prima del lavoro: la fine del lavoro arriva sempre dopo l'inizio
        var work = Task.Run(() =>
        {
            var result = RunSafely(job, env, log, shown.PostStep);
            shown.PostDone(result);
            return result;
        });
        using (var context = new ApplicationContext())
        {
            bool failed = false;
            void WindowFailed(Exception ex)
            {
                log("Finestra del programma di aggiornamento: " + ex);
                if (failed)
                    return;
                failed = true;
                try { shown.Hide(); } catch (Exception hide) { log("Finestra non nascosta: " + hide.Message); }
                context.ExitThread();
            }
            void OnWindowError(object? sender, ThreadExceptionEventArgs e) => WindowFailed(e.Exception);
            shown.Faulted = WindowFailed;
            Application.ThreadException += OnWindowError;
            try
            {
                shown.FormClosed += (_, _) => context.ExitThread();
                Application.Run(context);
            }
            catch (Exception ex)
            {
                // Con le eccezioni che escono dal ciclo dei messaggi (prove, o modo non impostato): stessa cosa.
                log("Finestra del programma di aggiornamento: " + ex);
            }
            finally
            {
                Application.ThreadException -= OnWindowError;
                shown.Faulted = null;
                Drop(shown, log);
            }
        }
        return work.GetAwaiter().GetResult(); // senza finestra, si aspetta la fine del lavoro
    }

    private static void Drop(UpdateRunnerWindow? window, Action<string> log)
    {
        if (window is null || window.IsDisposed)
            return;
        try
        {
            window._allowClose = true;
            window._watch.Stop();
            window._finish.Stop();
            window.Dispose();
        }
        catch (Exception ex)
        {
            log("Finestra del programma di aggiornamento non chiusa: " + ex.Message);
        }
    }

    /// <summary>Il lavoro vero; un errore imprevisto non esce da qui: si prova a riaprire l'app (o la copia di riserva) con il messaggio.</summary>
    private static UpdateRunResult? RunSafely(UpdateJob job, IUpdateEnvironment env, Action<string> log, Action<UpdateRunStep>? step)
    {
        try
        {
            var result = UpdateRunner.Run(job, env, log, step);
            log("Esito: " + result.Outcome);
            return result;
        }
        catch (Exception ex)
        {
            log("Errore imprevisto del programma di aggiornamento: " + ex);
            try { step?.Invoke(UpdateRunStep.Reopening); } catch (Exception) { /* solo la finestra */ }
            TryReopenAfterCrash(job, ex.Message, env, log);
            return null;
        }
    }

    internal static void TryReopenAfterCrash(UpdateJob job, string reason, IUpdateEnvironment env, Action<string> log)
    {
        var message = $"L'aggiornamento a RdpManager {job.ExpectedVersion.ToString(3)} si è interrotto: {reason}\n\nDettagli nel log: {job.LogPath}";
        var args = job.AppArguments();
        if (job.Quiet)
        {
            // Aggiornamento automatico: una riga nel registro, nessun messaggio; alla chiusura non si riapre nulla.
            env.WriteAppLog(Path.GetDirectoryName(job.LogPath)!, job.QuietFailureLine($"si è interrotto ({reason})."));
            if (!job.Relaunch)
                return;
        }
        else
            args.AddRange([UpdateJob.FailedArgument, message]);
        foreach (var dir in new[] { job.InstallDir, job.BackupDir })
        {
            var exe = Path.Combine(dir, UpdateJob.ExeName);
            try
            {
                if (env.FileVersion(exe) is null)
                    continue;
                env.Launch(exe, args);
                return;
            }
            catch (Exception ex)
            {
                log("Riapertura non riuscita: " + ex.Message);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _watch.Dispose();
            _finish.Dispose();
            _message.Font.Dispose();
        }
        base.Dispose(disposing);
    }

    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}

/// <summary>Finestre di primo livello visibili per processo (per sapere quando l'app è sparita e quando si è riaperta).</summary>
internal static class AppWindows
{
    /// <summary>Vero se il processo ha ancora una finestra di primo livello visibile (anche ridotta a icona).</summary>
    public static bool HasVisibleWindow(int processId) => VisibleWindowOwners().Contains(processId);

    /// <summary>I processi «RdpManager» (escluso questo e quello indicato) che hanno una finestra visibile.</summary>
    public static HashSet<int> OtherInstances(int except)
    {
        int self = Environment.ProcessId;
        var result = new HashSet<int>();
        foreach (var pid in VisibleWindowOwners())
        {
            if (pid == self || pid == except)
                continue;
            try
            {
                using var p = Process.GetProcessById(pid);
                if (string.Equals(p.ProcessName, Path.GetFileNameWithoutExtension(UpdateJob.ExeName), StringComparison.OrdinalIgnoreCase))
                    result.Add(pid);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // processo già uscito o di un altro utente: non è il nostro
            }
        }
        return result;
    }

    private static HashSet<int> VisibleWindowOwners()
    {
        var owners = new HashSet<int>();
        EnumWindows((h, _) =>
        {
            if (IsWindowVisible(h) && GetWindow(h, GW_OWNER) == IntPtr.Zero)
            {
                GetWindowThreadProcessId(h, out int pid);
                owners.Add(pid);
            }
            return true;
        }, IntPtr.Zero);
        return owners;
    }

    private const uint GW_OWNER = 4;
    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
}
