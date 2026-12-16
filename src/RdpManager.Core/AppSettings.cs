namespace RdpManager.Core;

/// <summary>Tema dei colori dell'interfaccia.</summary>
public enum AppTheme
{
    /// <summary>Segue l'impostazione di Windows «Modalità app» (chiaro o scuro).</summary>
    System,
    Light,
    Dark,
}

/// <summary>Come si aggiorna l'app.</summary>
public enum UpdateMode
{
    /// <summary>
    /// Automatici: controllo all'avvio e ogni 24 ore, scaricamento e verifica in sottofondo. Dalla 1.25 l'installazione
    /// parte da sola, senza domande, quando non ci sono sessioni aperte o alla chiusura (vedi <see cref="AutoInstallPolicy"/>);
    /// prima chiedeva conferma, da cui il nome, che resta per le impostazioni già salvate.
    /// </summary>
    AutomaticWithConfirmation,
    /// <summary>Solo un avviso nella barra di stato; si aggiorna dal menu Aiuto.</summary>
    NotifyOnly,
    /// <summary>Nessun controllo automatico (resta «Aiuto → Controlla aggiornamenti»).</summary>
    Off,
}

/// <summary>Ordine delle connessioni nell'elenco.</summary>
public enum ConnectionOrder
{
    /// <summary>Per nome.</summary>
    Alphabetical,
    /// <summary>Quello scelto trascinando le connessioni (ordine del file).</summary>
    Manual,
}

/// <summary>Barra laterale della finestra (fuori dallo schermo intero, dove vale <see cref="FullScreenBarSettings"/>).</summary>
public enum SidebarMode
{
    /// <summary>Barra laterale sempre visibile accanto alle sessioni.</summary>
    Pinned,
    /// <summary>Barra laterale nascosta, compare avvicinando il mouse al bordo sinistro.</summary>
    AutoHide,
}

/// <summary>Limiti della barra laterale della finestra, ridimensionabile trascinandone il bordo (dalla 1.5.1).</summary>
public static class WindowSidebar
{
    public const int DefaultWidth = 280;
    public const int MinWidth = 180;
    public const int MaxWidth = 600;

    /// <summary>Spazio che resta sempre alle sessioni accanto alla barra.</summary>
    public const int MinSessionWidth = 300;

    /// <summary>
    /// Larghezza da usare in una finestra larga <paramref name="available"/>: quella salvata entro i limiti, ridotta se
    /// non lascerebbe <see cref="MinSessionWidth"/> alle sessioni (ma mai sotto <see cref="MinWidth"/>).
    /// </summary>
    public static int Fit(int width, int available)
    {
        int max = Math.Clamp(available - MinSessionWidth, MinWidth, MaxWidth);
        return Math.Clamp(width, MinWidth, max);
    }
}

/// <summary>Impostazioni dell'app, salvate in connections.json insieme alle connessioni.</summary>
public sealed class AppSettings
{
    /// <summary>Nome di dispositivo del monitor scelto (Screen.DeviceName, es. "\.\DISPLAY2"); null = principale.</summary>
    public string? PreferredMonitor { get; set; }

    public SidebarMode SidebarMode { get; set; } = SidebarMode.Pinned;

    /// <summary>Come il dito agisce dentro la sessione remota: tocco al PC remoto o dito che fa da mouse (dalla 1.9.1).</summary>
    public SessionTouchMode SessionTouch { get; set; } = SessionTouchMode.Remote;

    /// <summary>Alla chiusura si ricordano le sessioni aperte e all'avvio si riaprono.</summary>
    public bool ReopenSessionsOnStartup { get; set; }

    /// <summary>Id delle connessioni aperte all'ultima chiusura, nell'ordine delle schede.</summary>
    public List<Guid> OpenSessions { get; set; } = [];

    /// <summary>
    /// Scorciatoie personalizzate: nome di <see cref="ShortcutAction"/> → combinazione ("Ctrl+Alt+Destra").
    /// Le azioni assenti usano i valori predefiniti; vedi GetShortcuts (estensione in RdpManager).
    /// </summary>
    public Dictionary<string, string> Shortcuts { get; set; } = [];

    /// <summary>
    /// Solo per leggere i dati della 1.19.9: nomi dati ai PC nella Plancia, salvati su questo PC. Dalla 1.19.10 il nome è
    /// quello della connessione nella cartella marshmelloVPN (sincronizzato); questi si spostano lì e si svuotano
    /// (<see cref="VpnFolder.MigrateLegacyNames"/>).
    /// </summary>
    public Dictionary<string, string> VpnNames { get; set; } = [];

    // --- Dalla 1.2 ---

    public AppTheme Theme { get; set; } = AppTheme.System;

    /// <summary>Icona nell'area di notifica con il menu delle connessioni.</summary>
    public bool ShowTrayIcon { get; set; } = true;

    /// <summary>Chiudendo la finestra l'app resta nell'area di notifica invece di uscire.</summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>
    /// Solo Linux: «Avvia all'accesso», nascosto nell'area di notifica, se la connessione automatica della VPN è attiva o il
    /// ruolo è «Gestore marshmelloVPN». Vale per questo PC: non si copia con le impostazioni portabili.
    /// </summary>
    public bool StartAtLogin { get; set; } = true;

    /// <summary>
    /// Scorciatoia globale (RegisterHotKey) che richiama l'app da qualunque programma; stringa vuota = disattivata.
    /// Serve Ctrl o Alt (vedi <see cref="HotkeyRules"/>).
    /// </summary>
    public string GlobalHotkey { get; set; } = HotkeyRules.DefaultText;

    /// <summary>Si annotano inizio, fine, durata e motivo di ogni sessione (history.json).</summary>
    public bool HistoryEnabled { get; set; } = true;

    /// <summary>Divisione della vista affiancata: frazione della larghezza per la sessione di sinistra.</summary>
    public double SplitRatio { get; set; } = SplitLayout.DefaultRatio;

    // --- Dalla 1.3 ---

    /// <summary>Aggiornamenti automatici con conferma (predefinito), solo avviso o spenti.</summary>
    public UpdateMode UpdateMode { get; set; } = UpdateMode.AutomaticWithConfirmation;

    /// <summary>Log dettagliato: anche i messaggi di diagnosi, con gli host (mai password).</summary>
    public bool VerboseLog { get; set; }

    public ConnectionOrder ConnectionOrder { get; set; } = ConnectionOrder.Alphabetical;

    /// <summary>
    /// Impostato prima di un aggiornamento con «Aggiorna ora»: al prossimo avvio si riaprono le sessioni di
    /// <see cref="OpenSessions"/> anche se la riapertura all'avvio è spenta, poi torna falso.
    /// </summary>
    public bool ReopenOnceAfterUpdate { get; set; }

    // --- Dalla 1.4 ---

    /// <summary>Impronta PBKDF2 del PIN di blocco (mai il PIN); null = blocco con PIN spento.</summary>
    public PinHash? LockPin { get; set; }

    /// <summary>Blocco dopo questi minuti di inattività (0 = solo a mano); vale solo con il PIN impostato.</summary>
    public int LockAfterMinutes { get; set; } = 10;

    // --- Dalla 1.5 ---

    /// <summary>
    /// Barra a schermo intero (posizione, modalità, misure, sezioni). Assente nei file 1.1-1.4: <see cref="Normalize"/>
    /// la ricava dalla barra laterale di allora (<see cref="FullScreenBarSettings.FromLegacy"/>).
    /// </summary>
    public FullScreenBarSettings? FullScreenBar { get; set; }

    // --- Dalla 1.5.1 ---

    /// <summary>
    /// Larghezza della barra laterale della finestra, scelta trascinandone il bordo. Assente nei file 1.0-1.5:
    /// vale <see cref="WindowSidebar.DefaultWidth"/>, la larghezza fissa di prima.
    /// </summary>
    public int SidebarWidth { get; set; } = WindowSidebar.DefaultWidth;

    // --- Dalla 1.9.1 ---

    /// <summary>
    /// Modalità tocco della finestra principale (righe, schede, menu e pulsanti più grandi, scorrimento col dito):
    /// automatica se c'è uno schermo touch. Vale per questo PC, non si esporta.
    /// </summary>
    public TouchMode TouchMode { get; set; } = TouchMode.Auto;

    /// <summary>
    /// Cosa fa ogni gesto a più dita (nome del gesto → nome dell'azione, oppure «Off»). Assente nei file di prima:
    /// valgono i predefiniti. Vale per questo PC, non si esporta.
    /// </summary>
    public Dictionary<string, string>? TouchGestures { get; set; }

    /// <summary>
    /// Versione di RdpManager all'ultimo avvio su questo PC (dalla 1.23.0, «1.23.0»): se all'avvio è più vecchia di quella
    /// in uso, l'app è appena stata aggiornata e lo dice la striscia verde (<see cref="LaunchedVersion"/>). Assente nei file
    /// di prima. Vale per questo file dei dati e non si esporta: con «--dati» su una cartella condivisa da più PC con
    /// versioni diverse, «Fatto!» comparirebbe a turno (come per il monitor scelto e la modalità tocco).
    /// </summary>
    public string? LastLaunchedVersion { get; set; }

    // --- Dalla 1.25 ---

    /// <summary>
    /// Quanti pezzi di un file si mandano o si scaricano alla volta negli scambi fra i PC (da 1 a
    /// <see cref="VpnTransferManager.MaxParallel"/>; assente nei file di prima: <see cref="VpnTransferManager.DefaultParallel"/>).
    /// </summary>
    public int FileTransferParts { get; set; } = VpnTransferManager.DefaultParallel;

    // --- Dopo la 1.25 ---

    /// <summary>
    /// La cartella dove vanno da soli, senza domande, i file che arrivano dagli altri PC (null = quella dei download,
    /// <see cref="VpnFileModel.DownloadsFolder"/>). Vale per questo PC e non si esporta: un percorso di un PC non ha senso
    /// su un altro.
    /// </summary>
    public string? ReceivedFilesFolder { get; set; }

    /// <summary>La mappa dei gesti a più dita (predefiniti se non è mai stata cambiata).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public TouchGestureMap GestureMap
    {
        get => TouchGestureMap.FromSettings(TouchGestures);
        set => TouchGestures = value.ToSettings();
    }

    /// <summary>La barra a schermo intero, creata dalle impostazioni di prima se manca.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public FullScreenBarSettings Bar => FullScreenBar ??= FullScreenBarSettings.FromLegacy(SidebarMode);

    /// <summary>Vero se il blocco con PIN è attivo.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool LockEnabled => LockPin is { IsValid: true };


    /// <summary>
    /// Copia da esportare in un .rdpm: senza ciò che vale solo per questo PC (monitor scelto, sessioni da riaprire).
    /// </summary>
    public AppSettings ForExport()
    {
        var copy = Clone();
        copy.PreferredMonitor = null;
        copy.OpenSessions = [];
        copy.ReopenOnceAfterUpdate = false;
        copy.LockPin = null; // il PIN non esce mai dal PC
        copy.TouchMode = TouchMode.Auto; // dipende dallo schermo di questo PC
        copy.TouchGestures = null;
        copy.LastLaunchedVersion = null; // vale per questo PC
        copy.ReceivedFilesFolder = null; // un percorso di questo PC
        copy.FullScreenBar = Bar.Clone();
        return copy;
    }

    /// <summary>Prende le impostazioni portabili di <paramref name="other"/>; monitor e sessioni da riaprire restano.</summary>
    public void ApplyPortable(AppSettings other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var monitor = PreferredMonitor;
        var open = OpenSessions;
        var src = other.Clone();
        src.Normalize();
        SidebarMode = src.SidebarMode;
        ReopenSessionsOnStartup = src.ReopenSessionsOnStartup;
        Shortcuts = src.Shortcuts;
        Theme = src.Theme;
        ShowTrayIcon = src.ShowTrayIcon;
        CloseToTray = src.CloseToTray;
        GlobalHotkey = src.GlobalHotkey;
        HistoryEnabled = src.HistoryEnabled;
        SplitRatio = src.SplitRatio;
        UpdateMode = src.UpdateMode;
        VerboseLog = src.VerboseLog;
        ConnectionOrder = src.ConnectionOrder;
        LockAfterMinutes = src.LockAfterMinutes;
        SidebarWidth = src.SidebarWidth;
        FileTransferParts = src.FileTransferParts;
        FullScreenBar = src.Bar.Clone();
        PreferredMonitor = monitor;
        OpenSessions = open;
    }

    /// <summary>
    /// Sessioni da riaprire all'avvio: quelle salvate se la riapertura è attiva o se c'è appena stato un
    /// aggiornamento (in quel caso il segnale si consuma). Lista vuota = nessuna.
    /// </summary>
    public IReadOnlyList<Guid> TakeSessionsToReopen()
    {
        bool once = ReopenOnceAfterUpdate;
        ReopenOnceAfterUpdate = false;
        return ReopenSessionsOnStartup || once ? OpenSessions.ToList() : [];
    }

    /// <summary>Copia indipendente (elenchi compresi), per i dialoghi che si possono annullare.</summary>
    public AppSettings Clone()
    {
        var copy = (AppSettings)MemberwiseClone();
        copy.OpenSessions = [.. OpenSessions ?? []];
        copy.Shortcuts = new Dictionary<string, string>(Shortcuts ?? []);
        copy.FullScreenBar = FullScreenBar?.Clone();
        copy.TouchGestures = TouchGestures is null ? null : new Dictionary<string, string>(TouchGestures);
        return copy;
    }


    /// <summary>Ripara i valori mancanti o non validi dopo il caricamento.</summary>
    public void Normalize()
    {
        OpenSessions ??= [];
        OpenSessions = OpenSessions.Where(id => id != Guid.Empty).Distinct().ToList();
        Shortcuts ??= [];
        if (string.IsNullOrWhiteSpace(PreferredMonitor))
            PreferredMonitor = null;
        if (!Enum.IsDefined(SidebarMode))
            SidebarMode = SidebarMode.Pinned;
        if (!Enum.IsDefined(Theme))
            Theme = AppTheme.System;
        if (!Enum.IsDefined(SessionTouch))
            SessionTouch = SessionTouchMode.Remote;
        // null = file della 1.0/1.1 senza il campo: si usa il predefinito; "" = disattivata dall'utente.
        if (GlobalHotkey is null)
            GlobalHotkey = HotkeyRules.DefaultText;
        else if (GlobalHotkey.Length > 0 && !HotkeyRules.IsValid(GlobalHotkey))
            GlobalHotkey = HotkeyRules.DefaultText;
        SplitRatio = SplitLayout.ClampRatio(SplitRatio);
        if (!Enum.IsDefined(ConnectionOrder))
            ConnectionOrder = ConnectionOrder.Alphabetical;
        if (!Enum.IsDefined(UpdateMode))
            UpdateMode = UpdateMode.AutomaticWithConfirmation;
        if (LockPin is { IsValid: false })
            LockPin = null;
        LockAfterMinutes = Math.Clamp(LockAfterMinutes, 0, 24 * 60);
        SidebarWidth = Math.Clamp(SidebarWidth, WindowSidebar.MinWidth, WindowSidebar.MaxWidth);
        FileTransferParts = Math.Clamp(FileTransferParts, 1, VpnTransferManager.MaxParallel);
        ReceivedFilesFolder = string.IsNullOrWhiteSpace(ReceivedFilesFolder) ? null : ReceivedFilesFolder.Trim();
        TouchMode = TouchPolicy.Normalize(TouchMode);
        if (TouchGestures is { Count: 0 })
            TouchGestures = null;
        Bar.Normalize();
    }
}
