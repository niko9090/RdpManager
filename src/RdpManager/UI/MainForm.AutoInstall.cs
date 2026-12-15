using RdpManager.Core;

namespace RdpManager.UI;

// Aggiornamento automatico senza domande (dalla 1.25). La versione scaricata e verificata con SHA256SUMS si installa da
// sola, senza la striscia con le scelte e senza UAC (l'installazione è per l'utente, in %LOCALAPPDATA%\Programs):
// - nessuna sessione aperta da un minuto, nessun'altra finestra, finestra non in uso: RdpManager si chiude, il programma
//   di aggiornamento installa e lo riapre com'era (visibile, o nascosto nell'area di notifica);
// - con sessioni aperte non si chiude mai niente: si installa quando si chiude l'ultima, o alla chiusura del programma;
// - dopo resta solo la striscia verde «Fatto!»; se non riesce, una riga nel registro e un altro tentativo dopo 24 ore.
// Dal menu (Aiuto › Controlla aggiornamenti) resta la striscia con «Aggiorna ora», «Alla chiusura» e «Più tardi».
public sealed partial class MainForm
{
    private readonly System.Windows.Forms.Timer _autoInstallTimer = new() { Interval = 10_000 };
    private DateTime _quietSinceUtc = DateTime.UtcNow;
    /// <summary>La copia di riserva per l'aggiornamento automatico è in corso.</summary>
    private bool _autoInstallBusy;
    /// <summary>La chiusura in corso è dell'aggiornamento automatico (subito o alla chiusura).</summary>
    private bool _quietUpdate;
    /// <summary>La finestra era nascosta (area di notifica, ridotta o bloccata): si riapre così.</summary>
    private bool _reopenHidden;
    /// <summary>Alla chiusura vera si installa l'aggiornamento automatico che aspettava la fine delle sessioni.</summary>
    private bool _automaticAtExit;
    private Version? _announcedVersion;
    private bool _startHidden;

    /// <summary>
    /// I tentativi dell'aggiornamento automatico, uno al giorno: nel file locale per la finestra vera (che controlla gli
    /// aggiornamenti all'avvio), solo in memoria per quelle delle prove.
    /// </summary>
    internal AutoInstallAttempts AutoInstallAttempts { get; set; } = new(null);

    /// <summary>Quanto deve restare senza sessioni (le prove lo accorciano).</summary>
    internal TimeSpan AutoInstallQuietTime { get; set; } = AutoInstallPolicy.QuietTime;

    /// <summary>Per le prove: la finestra in primo piano è di RdpManager (null = come è davvero).</summary>
    internal Func<bool>? WindowInFrontOverride { get; set; }

    /// <summary>Per le prove: la VPN integrata è accesa e chiudere la spegnerebbe (null = come è davvero).</summary>
    internal Func<bool>? IntegratedVpnOnOverride { get; set; }

    /// <summary>Per le prove: quanti altri RdpManager girano dalla cartella installata (null = come è davvero).</summary>
    internal Func<int>? OtherInstancesOverride { get; set; }

    /// <summary>Il controllo periodico dell'aggiornamento automatico (per le prove).</summary>
    internal System.Windows.Forms.Timer AutoInstallTimer => _autoInstallTimer;

    /// <summary>
    /// «--nascosta» (dall'aggiornamento automatico): la finestra si apre senza farsi vedere, nell'area di notifica (o ridotta
    /// se l'icona non c'è). Va impostata prima di mostrarla.
    /// </summary>
    internal bool StartHidden
    {
        get => _startHidden;
        set
        {
            _startHidden = value;
            if (value)
                Opacity = 0; // niente lampo della finestra prima di nasconderla
        }
    }

    /// <summary>
    /// L'installazione automatica è della finestra che controlla da sola gli aggiornamenti (quella vera, anche con «--dati»);
    /// le finestre delle prove la accendono quando serve.
    /// </summary>
    internal bool AutoInstallEnabled { get; set; }

    /// <summary>Aggiornamenti automatici e versione installata (la portatile non si aggiorna da sola).</summary>
    private bool AutomaticUpdates => AutoInstallEnabled && _doc.Settings.UpdateMode == UpdateMode.AutomaticWithConfirmation && !IsPortable;

    /// <summary>«Alla chiusura» scelto nella striscia, o l'aggiornamento automatico deciso alla chiusura.</summary>
    private bool InstallAtExitWanted => _updates.InstallOnExit || _automaticAtExit;

    private void InitAutoInstall(bool checkOnStartup)
    {
        _autoInstallTimer.Tick += async (_, _) => await CheckAutomaticInstallAsync();
        FormClosed += (_, _) => _autoInstallTimer.Stop();
        Shown += (_, _) => BeginInvoke(HideAtStart);
        if (!checkOnStartup)
            return;
        AutoInstallEnabled = true;
        AutoInstallAttempts = new AutoInstallAttempts(AutoInstallAttempts.DefaultPath);
        // Riuscito: il file non serve più («Fatto!» lo mostra già la versione dell'ultimo avvio, vedi ShowJustUpdated).
        AutoInstallAttempts.ConsumeSucceeded(AppInfo.Version);
        _autoInstallTimer.Start();
    }

    private void HideAtStart()
    {
        if (!_startHidden)
            return;
        _startHidden = false;
        // Bloccata: ci ha già pensato l'avvio con il PIN (nascosta, e la schermata del PIN solo dall'icona).
        if (!_locked)
        {
            if (_tray is not null)
                Hide();
            else
                WindowState = FormWindowState.Minimized;
        }
        Opacity = 1;
        AppLog.Default?.Info("Riaperta nascosta dopo l'aggiornamento automatico");
    }

    /// <summary>Una volta per versione: nella barra di stato e nel registro, che si installerà da sola.</summary>
    private void AnnounceAutomaticInstall(PendingUpdate ready)
    {
        var version = ready.Release.Version;
        _updateLabel.Text = UpdateTexts.AutomaticReady(version);
        _updateLabel.Visible = true;
        if (_announcedVersion == version)
            return;
        _announcedVersion = version;
        AppLog.Default?.Info($"Aggiornamento {ready.Release.Tag} pronto: si installa da solo quando non ci sono sessioni aperte, o alla chiusura");
    }

    /// <summary>
    /// Perché adesso non si installa (<see cref="AutoInstallWait.None"/>: si può). Ricorda anche da quando non ci sono
    /// sessioni, finestre o lavori in corso: per questo il controllo gira ogni 10 secondi anche senza aggiornamenti pronti.
    /// I controlli che costano (VPN integrata, altri RdpManager) si fanno solo alla fine, se tutto il resto va.
    /// </summary>
    internal AutoInstallWait AutomaticInstallWait() => AutomaticInstallWait(starting: false);

    private AutoInstallWait AutomaticInstallWait(bool starting)
    {
        var now = DateTime.UtcNow;
        int sessions = AllViews.Count();
        bool otherWindow = OtherWindowOpen();
        bool busy = IsDisposed || _shutdownInProgress || _installerStarted || _updateFlowBusy || (_autoInstallBusy && !starting)
                    || _updateBar.State is UpdateBarState.Confirm or UpdateBarState.Working
                    || _transfers is { AnyActive: true }; // file che vanno o vengono: la chiusura li metterebbe in attesa
        if (sessions > 0 || otherWindow || busy)
            _quietSinceUtc = now;
        if (!AutomaticUpdates || _updates.Ready is null)
            return AutoInstallWait.NothingReady;
        bool inFront = WindowInFrontOverride?.Invoke() ?? NativeMethods.IsOwnProcessForeground();
        var idle = inFront ? IdleOverride?.Invoke() ?? NativeMethods.IdleTime() : TimeSpan.MaxValue;
        var wait = AutoInstallPolicy.Check(new AutoInstallState(
            AutoInstallAttempts.CanTry(AppInfo.Version, now), _updates.IsPostponed(now), busy, sessions, otherWindow,
            now - _quietSinceUtc, inFront, idle), AutoInstallQuietTime);
        if (wait != AutoInstallWait.None)
            return wait;
        if (IntegratedVpnOn())
            return AutoInstallWait.VpnOn;
        if (OtherInstances() > 0)
            return AutoInstallWait.OtherInstance;
        return AutoInstallWait.None;
    }

    /// <summary>Un'altra finestra di RdpManager aperta (impostazioni, plancia, panoramica, un dialogo o un messaggio).</summary>
    private bool OtherWindowOpen()
    {
        if (IsHandleCreated && !NativeMethods.IsWindowEnabled(Handle))
            return true; // un dialogo modale o un messaggio
        foreach (Form f in Application.OpenForms)
            if (!ReferenceEquals(f, this) && f.Visible && f is not LockForm && !_detached.Any(d => ReferenceEquals(d, f)))
                return true;
        return false;
    }

    /// <summary>La VPN integrata è accesa e chiudere RdpManager la spegnerebbe (con marshmelloVPN installata no).</summary>
    private bool IntegratedVpnOn()
    {
        if (IntegratedVpnOnOverride is { } over)
            return over();
        return VpnOnExit?.WouldStopVpn() ?? false;
    }

    /// <summary>Altri RdpManager aperti dalla cartella installata (non il servizio della VPN): l'installer li chiuderebbe.</summary>
    private int OtherInstances()
    {
        if (OtherInstancesOverride is { } over)
            return over();
        try
        {
            return FolderProcesses.CountInteractive(InstallDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return 1; // nel dubbio si aspetta: alla chiusura si riprova
        }
    }

    /// <summary>Alla chiusura vera, con l'aggiornamento automatico che aspettava: si installa adesso (senza riaprire).</summary>
    private bool AutomaticInstallAtExit()
    {
        if (!AutomaticUpdates || _updates.Ready is null)
            return false;
        var now = DateTime.UtcNow;
        if (!AutoInstallAttempts.CanTry(AppInfo.Version, now) || _updates.IsPostponed(now))
            return false;
        if (OtherInstances() > 0)
        {
            AppLog.Default?.Info("Aggiornamento automatico non installato alla chiusura: c'è un altro RdpManager aperto");
            return false;
        }
        AppLog.Default?.Info($"Aggiornamento automatico a {_updates.Ready.Release.Version.ToString(3)}: lo installo alla chiusura, senza riaprire");
        return true;
    }

    /// <summary>Ogni 10 secondi: se c'è un aggiornamento pronto e tutto è tranquillo, lo installa.</summary>
    internal async Task CheckAutomaticInstallAsync()
    {
        if (AutomaticInstallWait() == AutoInstallWait.None)
            await StartAutomaticInstallAsync();
    }

    /// <summary>
    /// Copia di riserva in sottofondo (qualche secondo), poi di nuovo il controllo (nel frattempo si può aprire una
    /// sessione: allora si aspetta, e la copia serve la volta dopo), poi il programma di aggiornamento e la chiusura.
    /// Il programma di aggiornamento parte prima di chiudere: se non parte, RdpManager resta aperto.
    /// </summary>
    private async Task StartAutomaticInstallAsync()
    {
        if (_updates.Ready is not { } ready || _autoInstallBusy)
            return;
        var target = ready.Release.Version;
        _autoInstallBusy = true;
        ResumeOnThisThread();
        try
        {
            if (_updates.VerifiedInstallerToRun() is null)
            {
                AppLog.Default?.Warning($"Aggiornamento automatico a {target.ToString(3)}: {UpdateTexts.TamperedInstaller}");
                return;
            }
            if (!RunnerStillReady())
            {
                var (error, tooSlow) = await PrepareUpdateRunnerAsync();
                if (IsDisposed || _shutdownInProgress)
                    return;
                if (tooSlow || error is not null)
                {
                    FailAutomaticInstall(target, tooSlow
                        ? "la copia di riserva della versione in uso non è finita in tempo."
                        : $"la copia di riserva della versione in uso non è riuscita ({error}).");
                    return;
                }
            }
            if (!ReferenceEquals(_updates.Ready, ready) || AutomaticInstallWait(starting: true) != AutoInstallWait.None)
                return;
            _reopenHidden = !Visible || WindowState == FormWindowState.Minimized || _locked;
            _quietUpdate = _installNowRequested = _closingForUpdate = true;
            AppLog.Default?.Info($"Aggiornamento automatico a {target.ToString(3)}: nessuna sessione aperta, chiudo, installo e riapro" +
                                 (_reopenHidden ? " nascosta" : ""));
            StartVerifiedInstaller(relaunch: true);
            if (!_installerStarted)
            {
                _quietUpdate = _installNowRequested = _closingForUpdate = _reopenHidden = false;
                return;
            }
            _exitRequested = true;
            Close();
            if (!IsDisposed && !_shutdownInProgress)
            {
                // Chiusura annullata: il programma di aggiornamento aspetta fino a 90 secondi e poi lascia perdere.
                AppLog.Default?.Warning("Aggiornamento automatico: la chiusura è stata annullata, RdpManager resta aperto");
                _exitRequested = false;
                _quietUpdate = _installNowRequested = _closingForUpdate = _reopenHidden = false;
            }
        }
        catch (Exception ex)
        {
            if (!_shutdownInProgress)
                _quietUpdate = _installNowRequested = _closingForUpdate = _reopenHidden = false;
            FailAutomaticInstall(target, $"errore imprevisto ({ex.Message}).");
        }
        finally
        {
            _autoInstallBusy = false;
        }
    }

    /// <summary>Un tentativo non riuscito prima di chiudere: si ricorda (il prossimo fra 24 ore) e una riga nel registro.</summary>
    private void FailAutomaticInstall(Version target, string reason)
    {
        AutoInstallAttempts.Record(target, DateTime.UtcNow);
        AppLog.Default?.Warning($"Aggiornamento automatico a {target.ToString(3)} non riuscito: {reason} Resta la versione {AppInfo.VersionText}; riprovo fra 24 ore.");
    }
}
