using System.Runtime.InteropServices;
using RdpManager.Core;

namespace RdpManager.UI;

// Aggiornamento dentro la finestra principale (dalla 1.23.0): la striscia in alto al posto della finestra separata
// (offerta con le tre scelte, conferma con le sessioni aperte, passi con l'icona animata), poi «Fatto!» o l'errore dopo
// la riapertura. Le scelte e i loro effetti (UpdateChoice, AutoUpdatePlanner.Choose) sono quelli di prima.
public sealed partial class MainForm
{
    private readonly UpdateBar _updateBar = new();
    private bool _updateFlowBusy, _balloonOpensWindow;

    /// <summary>La striscia dell'aggiornamento (per le prove).</summary>
    internal UpdateBar UpdateStrip => _updateBar;

    /// <summary>Riaperta dal programma di aggiornamento dopo un aggiornamento riuscito (argomento «--aggiornato»).</summary>
    internal bool JustUpdated { get; set; }

    /// <summary>
    /// Vero nell'app vera (Program): all'apertura si confronta la versione in uso con quella dell'ultimo avvio salvata nelle
    /// impostazioni, e se era più vecchia compare «Fatto!» anche senza «--aggiornato». Le prove lo accendono solo quando serve.
    /// </summary>
    internal bool TrackLaunchedVersion { get; set; }

    /// <summary>Il file dei dati c'era già ed è stato letto (scritto da un avvio precedente).</summary>
    private bool _dataFromBefore;

    /// <summary>Per le prove: il titolo dell'ultimo fumetto dell'aggiornamento nell'area di notifica.</summary>
    internal string? LastBalloonTitle { get; private set; }

    /// <summary>Quanto resta «Chiudo e installo RdpManager X: si riapre da solo» prima che la finestra si chiuda (il tempo di leggerlo).</summary>
    internal int ClosingPauseMilliseconds { get; set; } = 900;

    private void InitUpdateBar()
    {
        _updateBar.Chosen += (_, choice) => OnUpdateChoice(choice);
        _updateBar.Confirmed += (_, yes) =>
        {
            if (yes)
                _ = ContinueInstallNowAsync();
            else
                ShowUpdateOffer(userAsked: true);
        };
        _updateBar.WhatsNewClicked += (_, _) => OpenUrl(_updateBar.State != UpdateBarState.Done && _updates.Ready is { } r
            ? r.Release.PageUrl
            : UpdateTexts.ReleasePage(AppInfo.Version));
        _updateBar.LogsClicked += (_, _) => OpenLogFolder();
        // Chiusa la striscia verde o rossa, un aggiornamento pronto (e non rimandato) si propone subito.
        _updateBar.Dismissed += (_, _) =>
        {
            if (_updates.ShouldOffer(DateTime.UtcNow))
                ShowUpdateOffer();
        };
        Shown += (_, _) => ShowJustUpdated();
        _updateBar.VisibleChanged += (_, _) => { if (_updateBar.Visible) KeepUpdateBarUnderMenu(); };
    }

    /// <summary>
    /// La striscia va subito sotto il menu (nell'ordine dei controlli: appena prima del menu). Finché è nascosta non ha una
    /// finestra di Windows, e quando WinForms riallinea l'ordine del menu a quello delle finestre la salta e la ritrova
    /// dopo il menu (sopra, in cima alla finestra): qui la si rimette a posto quando compare.
    /// </summary>
    private void KeepUpdateBarUnderMenu()
    {
        int menu = Controls.GetChildIndex(_menu, throwException: false), bar = Controls.GetChildIndex(_updateBar, throwException: false);
        if (menu < 0 || bar < 0 || bar == menu - 1)
            return;
        Controls.SetChildIndex(_updateBar, bar < menu ? menu - 1 : menu);
    }

    private void ShowJustUpdated()
    {
        bool updated = NoteLaunchedVersion() | JustUpdated; // tutte e due: la versione si salva comunque, la striscia è una sola
        JustUpdated = false;
        if (!updated)
            return;
        AppLog.Default?.Info($"Riaperto dal programma di aggiornamento: RdpManager {AppInfo.VersionText}");
        _updateBar.ShowDone(AppInfo.Version);
    }

    /// <summary>
    /// Confronta la versione in uso con quella dell'ultimo avvio e salva quella in uso (solo nel file che c'era già: una
    /// installazione nuova non crea il file per questo, la versione si salva con il primo salvataggio). Vero se era più vecchia.
    /// </summary>
    private bool NoteLaunchedVersion()
    {
        if (!TrackLaunchedVersion)
            return false;
        var settings = _doc.Settings;
        bool updated = LaunchedVersion.WasJustUpdated(settings.LastLaunchedVersion, _dataFromBefore, AppInfo.Version);
        var current = LaunchedVersion.Format(AppInfo.Version);
        if (settings.LastLaunchedVersion == current)
            return updated;
        settings.LastLaunchedVersion = current;
        if (_dataFromBefore)
        {
            try
            {
                _store.Save(_doc);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Default?.Warning("Versione dell'ultimo avvio non salvata: " + ex.Message);
            }
        }
        return updated;
    }

    /// <summary>
    /// La striscia con la versione pronta e le tre scelte. Da bloccata niente avvisi (si ripropone dopo lo sblocco, dal timer
    /// orario o dal menu); mentre l'aggiornamento è già partito non si torna indietro; la striscia verde o rossa resta finché
    /// non la si chiude, a meno che l'utente non chieda l'aggiornamento (menu o barra di stato). Con la finestra
    /// nell'area di notifica lo dice il fumetto e la striscia è lì quando la si riapre.
    /// </summary>
    internal void ShowUpdateOffer(bool userAsked = false)
    {
        if (_updates.Ready is not { } ready || IsDisposed || _locked)
            return;
        if (_updateFlowBusy || _shutdownInProgress)
            return;
        if (!userAsked && _updateBar.State is UpdateBarState.Done or UpdateBarState.Failed)
            return;
        bool wasOffered = _updateBar.State == UpdateBarState.Offer;
        _updateBar.ShowOffer(ready.Release.Version,
            $"Scaricato e verificato (SHA256 {ready.Sha256[..Math.Min(12, ready.Sha256.Length)]}… uguale a {Sha256Sums.FileName} della release). In uso: {AppInfo.VersionText}.");
        if (!Visible && !wasOffered && _tray is not null)
        {
            LastBalloonTitle = UpdateTexts.Offer(ready.Release.Version);
            _balloonOpensWindow = true;
            _tray.ShowBalloonTip(6000, LastBalloonTitle, "Apri RdpManager per installarlo: l'avviso è in alto nella finestra.", ToolTipIcon.Info);
        }
    }

    private void OnBalloonClicked()
    {
        if (!_balloonOpensWindow)
            return;
        _balloonOpensWindow = false;
        RestoreFromTray();
    }

    private void OnUpdateChoice(UpdateChoice choice)
    {
        if (_updates.Ready is not { } ready)
            return;
        _updates.Choose(choice, DateTime.UtcNow);
        AppLog.Default?.Info($"Aggiornamento {ready.Release.Tag}: scelta {choice}");
        switch (choice)
        {
            case UpdateChoice.Later:
                _updateBar.HideBar();
                ShowNotice($"Aggiornamento a {ready.Release.Version.ToString(3)} rimandato: te lo ripropongo tra 24 ore o al prossimo avvio.");
                break;
            case UpdateChoice.OnExit:
                _updateBar.HideBar();
                ShowNotice($"RdpManager {ready.Release.Version.ToString(3)} si installerà quando chiudi l'app.");
                break;
            case UpdateChoice.Now:
                BeginInvoke(InstallNow);
                break;
        }
    }

    /// <summary>Per le prove: risposta alla conferma di «Aggiorna ora» con sessioni aperte (null = la chiede la striscia).</summary>
    internal Func<string, bool>? ConfirmOverride { get; set; }

    /// <summary>
    /// «Aggiorna ora»: con sessioni aperte la striscia chiede conferma (verranno chiuse e riaperte); poi, sempre nella
    /// striscia, «Preparo l'aggiornamento…» (copia della versione in uso, che fa anche da programma di aggiornamento e da
    /// riserva), «Chiudo le sessioni…» e «Chiudo e installo RdpManager X: si riapre da solo». Il programma di
    /// aggiornamento installa, verifica e riapre RdpManager con le sessioni.
    /// </summary>
    internal void InstallNow()
    {
        if (_updates.Ready is null || _updateFlowBusy || IsDisposed)
            return;
        int open = AllViews.Count();
        if (open > 0)
        {
            var question = UpdateTexts.ConfirmSessions(open);
            if (ConfirmOverride is null)
            {
                _updateBar.ShowConfirm(question); // la risposta arriva da Confirmed
                return;
            }
            if (!ConfirmOverride(question))
            {
                ShowUpdateOffer(userAsked: true);
                return;
            }
        }
        _ = ContinueInstallNowAsync();
    }

    private async Task ContinueInstallNowAsync()
    {
        if (_updates.Ready is not { } ready || _updateFlowBusy || IsDisposed)
            return;
        if (_updates.VerifiedInstallerToRun() is null)
        {
            _updateBar.ShowFailed(UpdateTexts.TamperedInstaller);
            return;
        }
        _updateFlowBusy = true;
        try
        {
            ShowUpdateStep(UpdateAppStep.Preparing);
            var error = await PrepareUpdateRunnerAsync();
            if (IsDisposed || _shutdownInProgress)
                return;
            if (error is not null)
            {
                _updateBar.ShowFailed(UpdateTexts.BackupFailed(error));
                return;
            }
            // Da qui chiudere la finestra (anche con la X) vuol dire aggiornare: lo si è appena chiesto.
            _installNowRequested = _closingForUpdate = true;
            bool sessionsOpen = AllViews.Any(v => v.State is SessionState.Connected or SessionState.Connecting);
            ShowUpdateStep(sessionsOpen ? UpdateAppStep.ClosingSessions : UpdateAppStep.Closing);
            if (!sessionsOpen && ClosingPauseMilliseconds > 0)
            {
                _updateBar.Refresh();
                await Task.Delay(ClosingPauseMilliseconds);
                if (IsDisposed || _shutdownInProgress)
                    return;
            }
            ExitApp();
            if (!IsDisposed && Visible && !_shutdownInProgress)
            {
                _installNowRequested = _closingForUpdate = false; // uscita annullata: non si installa
                _updateFlowBusy = false;
                ShowUpdateOffer(userAsked: true);
                ShowNotice("Aggiornamento annullato.");
            }
        }
        finally
        {
            _updateFlowBusy = false;
        }
    }

    /// <summary>Un passo dell'aggiornamento nella striscia (anche durante la chiusura, mentre le sessioni si disconnettono).</summary>
    private void ShowUpdateStep(UpdateAppStep step)
    {
        if (_updates.Ready is { } ready && !IsDisposed)
            _updateBar.ShowWorking(UpdateTexts.AppStep(step, ready.Release.Version));
    }

    /// <summary>
    /// Posizione, misura e tema della finestra per il programma di aggiornamento: la parte visibile (senza i bordi invisibili
    /// che Windows aggiunge intorno alle finestre ridimensionabili), l'area di lavoro se è ingrandita, lo schermo a schermo intero.
    /// </summary>
    internal UpdateWindowLook CurrentWindowLook()
    {
        Rectangle r;
        if (_fullScreen)
            r = Bounds;
        else if (WindowState == FormWindowState.Maximized)
            r = Screen.FromControl(this).WorkingArea;
        else if (WindowState == FormWindowState.Minimized)
            r = RestoreBounds;
        else
            r = VisibleFrame() ?? Bounds;
        return new UpdateWindowLook(r.X, r.Y, Math.Max(1, r.Width), Math.Max(1, r.Height), ThemeManager.Current.IsDark);
    }

    private Rectangle? VisibleFrame()
    {
        if (!IsHandleCreated)
            return null;
        try
        {
            return DwmGetWindowAttribute(Handle, DWMWA_EXTENDED_FRAME_BOUNDS, out var rect, Marshal.SizeOf<RECT>()) == 0 && rect.Right > rect.Left && rect.Bottom > rect.Top
                ? Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom)
                : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT value, int size);
}
