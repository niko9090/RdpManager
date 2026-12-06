using System.Diagnostics;
using System.Runtime.InteropServices;
using RdpManager.Core;

namespace RdpManager.UI;

/// <summary>
/// La finestra del programma di aggiornamento (dalla 1.23.0, al posto della finestrella di dialogo con la barra): senza
/// bordi, con l'aspetto della finestra di RdpManager appena chiusa (stessa posizione e misura, colori del tema, logo che
/// lavora, «Installo RdpManager X…», poi «Riapro RdpManager…»), così sembra lo stesso programma che continua. Compare solo
/// quando la finestra principale è sparita, non resta mai sopra a tutto e si chiude quando RdpManager si è riaperto.
/// Il lavoro vero è in <see cref="UpdateRunner"/>.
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

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Chiuderla a metà farebbe uscire il programma di aggiornamento con l'installazione in corso.
        if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
            e.Cancel = true;
        base.OnFormClosing(e);
    }

    private int TitleHeight => LogicalToDeviceUnits(32);

    protected override void WndProc(ref Message m)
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

    /// <summary>Il passo arriva dal thread del programma di aggiornamento.</summary>
    private void PostStep(UpdateRunStep step)
    {
        if (!IsDisposed && IsHandleCreated)
            BeginInvoke(() => SetStep(step));
    }

    private async Task RunAsync(Action<string> log)
    {
        // Le altre finestre di RdpManager già aperte adesso non contano: si aspetta quella dell'app riaperta.
        _instancesBeforeReopen = AppWindows.OtherInstances(_job.AppProcessId);
        _watch.Start();
        UpdateRunResult? result = null;
        try
        {
            var env = new SystemUpdateEnvironment { VpnStopper = RdpManager.Vpn.VpnServiceStopper.StopSystemService, FolderProcesses = FolderProcesses.Find };
            result = await Task.Run(() => UpdateRunner.Run(_job, env, log, PostStep));
            log("Esito: " + result.Outcome);
        }
        catch (Exception ex)
        {
            // Imprevisto: si prova almeno a riaprire l'app installata (o la copia di riserva) con il messaggio.
            log("Errore imprevisto del programma di aggiornamento: " + ex);
            SetStep(UpdateRunStep.Reopening);
            TryReopenAfterCrash(_job, ex.Message);
        }
        _watch.Stop();
        if (Visible && result is { Relaunched: not null })
            await WaitForReopenedWindowAsync(TimeSpan.FromSeconds(10));
        else if (Visible && result is { Outcome: UpdateRunOutcome.Installed })
            await Task.Delay(TimeSpan.FromSeconds(2.5)); // «è installato»: il tempo di leggerlo
        Finish();
    }

    /// <summary>Resta finché la finestra di RdpManager riaperto non c'è (al massimo <paramref name="max"/>): nessun vuoto fra le due.</summary>
    private async Task WaitForReopenedWindowAsync(TimeSpan max)
    {
        var until = DateTime.UtcNow + max;
        while (DateTime.UtcNow < until && !IsDisposed)
        {
            if (AppWindows.OtherInstances(_job.AppProcessId).Except(_instancesBeforeReopen).Any())
                return;
            await Task.Delay(200);
        }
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
        // Senza l'aspetto della finestra principale (aggiornamento da una versione che non lo passa): centro dello schermo, tema chiaro.
        ThemeManager.SetTheme(job.Look?.Dark == true ? AppTheme.Dark : AppTheme.Light);
        var screens = Screen.AllScreens.Select(s => s.Bounds).ToList();
        var primary = Screen.PrimaryScreen?.WorkingArea ?? (screens.Count > 0 ? screens[0] : new Rectangle(0, 0, 1024, 768));
        using var window = new UpdateRunnerWindow(job, UpdateWindowPlacement.Resolve(job.Look, screens, primary), ThemeManager.Current);
        using var context = new ApplicationContext();
        window.FormClosed += (_, _) => context.ExitThread();
        _ = window.Handle; // i passi arrivano da un altro thread con BeginInvoke: la finestra deve esistere (ancora nascosta)
        window.BeginInvoke(async () => await window.RunAsync(Log));
        Application.Run(context);
    }

    private static void TryReopenAfterCrash(UpdateJob job, string reason)
    {
        var message = $"L'aggiornamento a RdpManager {job.ExpectedVersion.ToString(3)} si è interrotto: {reason}\n\nDettagli nel log: {job.LogPath}";
        var args = new List<string>();
        if (job.DataFile is not null)
            args.AddRange(["--dati", job.DataFile]);
        args.AddRange([UpdateJob.FailedArgument, message]);
        var env = new SystemUpdateEnvironment();
        foreach (var dir in new[] { job.InstallDir, job.BackupDir })
        {
            var exe = Path.Combine(dir, UpdateJob.ExeName);
            if (env.FileVersion(exe) is null)
                continue;
            try
            {
                env.Launch(exe, args);
                return;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                SystemUpdateEnvironment.AppendLog(job.LogPath, "Riapertura non riuscita: " + ex.Message);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _watch.Dispose();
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
