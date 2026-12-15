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
    /// <summary>Chiusa una volta durante «Preparo l'aggiornamento…»: la seconda chiusura esce subito, senza aggiornare.</summary>
    private bool _closeAskedWhilePreparing;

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
                _ = ContinueInstallNowAsync(AllViews.Count()); // le sessioni che si vedono adesso sono quelle confermate
            else
                ShowUpdateOffer(userAsked: true);
        };
        _updateBar.WhatsNewClicked += (_, _) => OpenUrl(_updateBar.State != UpdateBarState.Done && _updates.Ready is { } r
            ? r.Release.PageUrl
            : UpdateTexts.ReleasePage(AppInfo.Version));
        _updateBar.LogsClicked += (_, _) => OpenLogFolder();
        // Chiusa la striscia verde o rossa, un aggiornamento pronto (e non rimandato) si propone subito; in automatico no:
        // lo installa da solo quando non ci sono sessioni aperte.
        _updateBar.Dismissed += (_, _) =>
        {
            if (!AutomaticUpdates && _updates.ShouldOffer(DateTime.UtcNow))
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
        _updateBar.ShowOffer(ready.Release.Version, OfferDetails(ready));
        if (!Visible && !wasOffered && _tray is not null)
        {
            LastBalloonTitle = UpdateTexts.Offer(ready.Release.Version);
            _balloonOpensWindow = true;
            _balloonFolder = null;
            _tray.ShowBalloonTip(6000, LastBalloonTitle, "Apri RdpManager per installarlo: l'avviso è in alto nella finestra.", ToolTipIcon.Info);
        }
    }

    private static string OfferDetails(PendingUpdate ready) =>
        $"Scaricato e verificato (SHA256 {ready.Sha256[..Math.Min(12, ready.Sha256.Length)]}… uguale a {Sha256Sums.FileName} della release). In uso: {AppInfo.VersionText}.";

    private void OnBalloonClicked()
    {
        if (_balloonFolder is { } received)
        {
            _balloonFolder = null; // fumetto «Ricevuto…»: si apre la cartella del file
            OpenReceivedFile(received);
            return;
        }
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

    /// <summary>Per le prove: il testo dell'avviso in basso.</summary>
    internal string NoticeText => _notice.Text ?? "";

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
        if (open > 0 && !ConfirmSessions(open))
            return;
        _ = ContinueInstallNowAsync(open);
    }

    /// <summary>
    /// La conferma con le sessioni aperte (verranno chiuse e riaperte). Con la striscia la risposta arriva dopo (evento
    /// Confirmed): qui falso. Con <see cref="ConfirmOverride"/> (prove) la risposta è subito: falso = si torna all'offerta.
    /// </summary>
    private bool ConfirmSessions(int open)
    {
        var question = UpdateTexts.ConfirmSessions(open);
        if (ConfirmOverride is null)
        {
            _updateBar.ShowConfirm(question);
            return false;
        }
        if (ConfirmOverride(question))
            return true;
        BackToOffer(null);
        return false;
    }

    /// <param name="confirmedSessions">Sessioni aperte quando l'utente ha detto sì (0 se non ce n'erano).</param>
    private async Task ContinueInstallNowAsync(int confirmedSessions)
    {
        if (_updates.Ready is not { } ready || _updateFlowBusy || IsDisposed)
            return;
        if (_updates.VerifiedInstallerToRun() is null)
        {
            _updateBar.ShowFailed(UpdateTexts.TamperedInstaller);
            return;
        }
        _updateFlowBusy = true;
        _closeAskedWhilePreparing = false;
        ResumeOnThisThread();
        try
        {
            if (!RunnerStillReady())
            {
                ShowUpdateStep(UpdateAppStep.Preparing);
                var (error, tooSlow) = await PrepareUpdateRunnerAsync();
                if (IsDisposed || _shutdownInProgress)
                    return;
                if (tooSlow)
                {
                    BackToOffer(UpdateTexts.BackupTooSlow); // la copia continua: alla prossima «Aggiorna ora» si aspetta quella
                    return;
                }
                if (error is not null)
                {
                    _updateBar.ShowFailed(UpdateTexts.BackupFailed(error));
                    return;
                }
            }
            // La copia è durata qualche secondo e la finestra intanto era usabile: si guarda di nuovo prima di chiudere.
            if (!StillOkToClose(ready, confirmedSessions))
                return;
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
                if (!StillOkToClose(ready, confirmedSessions))
                {
                    _installNowRequested = _closingForUpdate = false;
                    return;
                }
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
        catch (Exception ex)
        {
            // Qualunque imprevisto: la striscia non resta su un passo senza pulsanti, e il log dice cosa è successo.
            AppLog.Default?.Error("Aggiornamento non avviato per un errore imprevisto", ex);
            if (!_shutdownInProgress)
                _installNowRequested = _closingForUpdate = false;
            if (!IsDisposed)
                _updateBar.ShowFailed(UpdateTexts.Unexpected(ex.Message));
        }
        finally
        {
            _updateFlowBusy = false;
            _closeAskedWhilePreparing = false;
        }
    }

    /// <summary>
    /// Le attese di «Aggiorna ora» (copia di riserva, pausa) devono riprendere sul thread della finestra, perché poi toccano
    /// la striscia e chiudono. Con Application.Run il contesto di Windows Forms c'è già; dopo un ciclo di messaggi annidato
    /// senza un ciclo esterno (DoEvents, come nelle prove) Windows Forms rimette quello di base, che riprenderebbe su un thread
    /// qualsiasi: lo si rimette. Va chiamato sul thread della finestra.
    /// </summary>
    private static void ResumeOnThisThread()
    {
        if (SynchronizationContext.Current is not WindowsFormsSynchronizationContext)
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
    }

    /// <summary>
    /// Vero se si può ancora chiudere per installare <paramref name="ready"/>. Altrimenti la finestra resta e la striscia lo
    /// dice: versione sparita o installer cambiato (rossa), un'altra versione pronta, app bloccata o un dialogo aperto
    /// (offerta con il motivo), sessioni aperte in più di quelle confermate (di nuovo la conferma).
    /// </summary>
    private bool StillOkToClose(PendingUpdate ready, int confirmedSessions)
    {
        if (_updates.Ready is null)
        {
            _updateBar.HideBar();
            ShowNotice(UpdateTexts.UpdateGone);
            return false;
        }
        if (!ReferenceEquals(_updates.Ready, ready))
        {
            BackToOffer(UpdateTexts.NotClosedOtherVersion);
            return false;
        }
        if (_updates.VerifiedInstallerToRun() is null)
        {
            _updateBar.ShowFailed(UpdateTexts.TamperedInstaller);
            return false;
        }
        if (_locked)
        {
            BackToOffer(UpdateTexts.NotClosedLocked);
            return false;
        }
        if (!Enabled)
        {
            BackToOffer(UpdateTexts.NotClosedDialogOpen);
            return false;
        }
        int open = AllViews.Count();
        if (open > confirmedSessions)
        {
            // Sessioni aperte durante la preparazione: si chiede di nuovo, come all'inizio (la copia è già pronta).
            if (ConfirmSessions(open))
                BeginInvoke(() => _ = ContinueInstallNowAsync(open));
            return false;
        }
        return true;
    }

    /// <summary>
    /// Di nuovo l'offerta, con il motivo per cui non si è chiuso (null = nessun motivo da dire). Anche da bloccata o mentre
    /// l'aggiornamento è in corso: la striscia si trova dopo lo sblocco.
    /// </summary>
    private void BackToOffer(string? why)
    {
        if (_updates.Ready is { } ready)
            _updateBar.ShowOffer(ready.Release.Version, OfferDetails(ready), why);
        if (why is not null)
            AppLog.Default?.Info("Aggiornamento: finestra non chiusa. " + why);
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
    internal UpdateWindowLook? CurrentWindowLook()
    {
        try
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
        catch (Exception ex)
        {
            // Solo estetica: senza, la finestra del programma di aggiornamento va al centro con il tema chiaro.
            AppLog.Default?.Warning("Aspetto della finestra per il programma di aggiornamento non letto: " + ex.Message);
            return null;
        }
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
