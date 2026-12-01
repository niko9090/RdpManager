using System.Runtime.InteropServices;
using RdpManager.Core;
using RdpManager.Rdp;

namespace RdpManager.UI;

public enum SessionState { Idle, Connecting, Connected, Disconnected }

/// <summary>
/// Una sessione RDP: barra comandi + controllo ActiveX. È un UserControl (ContainerControl) così
/// il controllo ActiveX resta nello stesso contenitore quando la vista viene spostata fra
/// scheda e finestra separata.
/// </summary>
public sealed class RdpSessionView : UserControl
{
    private readonly ToolStrip _bar = new() { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Top };
    private readonly ToolStripLabel _stateLabel = new();
    private readonly ToolStripButton _reconnectButton = new("Riconnetti");
    private readonly ToolStripButton _detachButton = new("Stacca");
    private readonly ToolStripButton _monitorButton = new("Monitor ›") { ToolTipText = "Sposta la finestra sul monitor successivo", Visible = false };
    private readonly ToolStripButton _touchModeButton = new() { ToolTipText = "Come agisce il dito sulla sessione: passato al PC remoto, oppure fa da mouse (pressione lunga = clic destro, due dita = scorrimento)" };
    private readonly ToolStripButton _rightClickButton = new("Clic destro") { CheckOnClick = true, ToolTipText = "Il prossimo tocco sulla sessione vale come clic destro" };
    private readonly ToolStripDropDownButton _sendButton = new("Invia") { ToolTipText = "Comandi verso il PC remoto" };
    private readonly ToolStripDropDownButton _screensButton = new("Schermi") { ToolTipText = "Schermi di questa connessione: uno solo, tutti o quelli scelti, a schermo intero vero", Name = "sessionScreens" };
    private readonly Panel _host = new() { Dock = DockStyle.Fill, BackColor = UiColors.SessionBackdrop };
    private readonly Label _message = new()
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
        ForeColor = Color.Gainsboro, Font = new Font(SystemFonts.MessageBoxFont!.FontFamily, 11f),
    };
    private readonly System.Windows.Forms.Timer _reconnectTimer = new();
    private readonly SessionResizeCoordinator _resizer;

    private RdpClientHost? _rdp;
    private bool _pendingConnect;
    private Size _lastSentSize;
    private int _reconnectAttempts;
    private bool _closing;
    private readonly SessionTouchInput _touch;
    private SessionTouchMode _touchMode = SessionTouchMode.Remote;

    public RdpSessionView(RdpConnection connection)
    {
        Connection = connection;
        Dock = DockStyle.Fill;

        _sendButton.DropDownItems.Add("Incolla appunti come digitazione", null, async (_, _) => await PasteClipboardAsTypingAsync());
        _sendButton.DropDownItems.Add("Ctrl+Alt+Canc", null, (_, _) => SendCtrlAltDel());
        _sendButton.DropDownItems.Add("Esc", null, (_, _) => SendEscape());
        _sendButton.DropDownItems.Add("Tasto Windows", null, (_, _) => SendWindowsKey());
        _sendButton.DropDownItems.Add(new ToolStripSeparator());
        _sendButton.DropDownItems.Add("Foto della sessione", null, (_, _) => SnapshotRequested?.Invoke(this, EventArgs.Empty));
        _sendButton.DropDownItems.Add(new ToolStripSeparator());
        _sendButton.DropDownItems.Add(_quickTextsItem);
        _sendButton.DropDownOpening += (_, _) =>
        {
            foreach (ToolStripItem item in _sendButton.DropDownItems)
                item.Enabled = State == SessionState.Connected;
            FillQuickTextsMenu(_quickTextsItem);
        };

        _bar.Items.Add(_stateLabel);
        _bar.Items.Add(new ToolStripSeparator());
        _bar.Items.Add(_reconnectButton);
        _bar.Items.Add(new ToolStripButton("Schermo intero", null, (_, _) => FullScreenRequested?.Invoke(this, EventArgs.Empty)) { ToolTipText = "Schermo intero (Ctrl+Alt+Invio)" });
        // Subito dopo lo schermo intero: estendere su più schermi deve vedersi senza cercarlo nei menu.
        _screensButton.DropDownItems.Add("(caricamento)");
        _screensButton.DropDownOpening += (_, _) => ScreensMenuOpening?.Invoke(this, _screensButton.DropDownItems);
        _bar.Items.Add(_screensButton);
        _bar.Items.Add(new ToolStripButton("Ctrl+Alt+Canc", null, (_, _) => SendCtrlAltDel()) { ToolTipText = "Invia Ctrl+Alt+Canc alla sessione" });
        _bar.Items.Add(new ToolStripButton("Esc", null, (_, _) => SendEscape()) { ToolTipText = "Invia il tasto Esc alla sessione" });
        _bar.Items.Add(new ToolStripButton("Win", null, (_, _) => SendWindowsKey()) { ToolTipText = "Invia il tasto Windows alla sessione" });
        _bar.Items.Add(_rightClickButton);
        _bar.Items.Add(new ToolStripButton("Tastiera", null, (_, _) => OpenScreenKeyboard()) { ToolTipText = "Apre la tastiera su schermo di Windows: i tasti vanno a questa sessione" });
        _bar.Items.Add(_touchModeButton);
        // Meno usati: nel menu di overflow, così sulla barra restano i pulsanti grandi e comodi da toccare.
        _detachButton.Overflow = ToolStripItemOverflow.AsNeeded;
        _bar.Items.Add(_detachButton);
        _bar.Items.Add(_monitorButton);
        _bar.Items.Add(_sendButton);
        _bar.Items.Add(new ToolStripButton("Apri con mstsc", null, (_, _) => OpenWithMstsc()) { ToolTipText = "Apre la connessione con il client Desktop remoto di Windows", Overflow = ToolStripItemOverflow.Always });
        _bar.Items.Add(new ToolStripButton("Chiudi", null, (_, _) => CloseRequested?.Invoke(this, EventArgs.Empty)) { Alignment = ToolStripItemAlignment.Right });
        _bar.OverflowButton.ToolTipText = "Altri comandi";
        _touch = new SessionTouchInput(_host);
        _touch.CommandRequested += (_, kind) => OnTouchCommand(kind);
        _touch.RightClickUsed += (_, _) => { _rightClickButton.Checked = false; UpdateTouchFilter(); };
        _touchModeButton.Click += (_, _) => TouchModeToggleRequested?.Invoke(this, EventArgs.Empty);
        _rightClickButton.CheckedChanged += (_, _) => { _touch.RightClickArmed = _rightClickButton.Checked; UpdateTouchFilter(); FocusSession(); };
        TouchMode = SessionTouchMode.Remote;
        _reconnectButton.Click += (_, _) => Connect();
        _detachButton.Click += (_, _) => DetachToggleRequested?.Invoke(this, EventArgs.Empty);
        _monitorButton.Click += (_, _) => { if (FindForm() is { } f) Screens.MoveFormToNext(f); };

        _host.Controls.Add(_message);
        Controls.Add(_host);
        Controls.Add(_bar);
        // Barra e menu da dito (40 px logici): i dpi veri si sanno solo con la finestra creata.
        HandleCreated += (_, _) => ApplyBarTouch();
        DpiChangedAfterParent += (_, _) => ApplyBarTouch();

        _resizer = new SessionResizeCoordinator(new ResizeTarget(this), new WinFormsResizeTimer());
        // Ogni evento chiede l'aggiornamento anche se la sessione non è (ancora) connessa o la scheda è nascosta:
        // il coordinatore tiene la richiesta in sospeso e la esegue appena possibile.
        _host.Resize += (_, _) => _resizer.Request();
        _reconnectTimer.Tick += (_, _) => { _reconnectTimer.Stop(); Connect(keepAttempts: true); };
        VisibleChanged += (_, _) =>
        {
            TryStartPendingConnect();
            if (Visible)
                _resizer.Request(); // scheda tornata in primo piano dopo che la finestra è cambiata
        };
        DpiChangedAfterParent += (_, _) => _resizer.Request();
        HandleCreated += (_, _) => Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        HandleDestroyed += (_, _) => Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;

        SetState(SessionState.Idle, "Pronta");
    }

    public RdpConnection Connection { get; }

    /// <summary>Si apre il menu «Schermi» della barra: la finestra principale lo riempie con gli schermi della connessione.</summary>
    public event EventHandler<ToolStripItemCollection>? ScreensMenuOpening;

    internal ToolStripDropDownButton ScreensButton => _screensButton;

    /// <summary>Vero se l'ultima connessione è partita con più schermi accettati dal controllo (UseMultimon).</summary>
    internal bool MultimonActive { get; private set; }

    /// <summary>
    /// La sessione su più schermi vuole lo schermo intero vero del controllo: vero a ogni connessione avviata (e dopo
    /// essere entrati a schermo intero), falso quando l'utente ne esce dalla barra della sessione. Con più schermi accettati
    /// (<see cref="MultimonActive"/>) la sessione entra a schermo intero appena l'accesso riesce, o appena la sua scheda
    /// diventa visibile; le riconnessioni automatiche lo conservano.
    /// </summary>
    internal bool ControlFullScreenAfterLogin { get; set; }

    /// <summary>Il controllo RDP è nel suo schermo intero (tra OnEnterFullScreenMode e OnLeaveFullScreenMode).</summary>
    internal bool InControlFullScreen { get; private set; }

    /// <summary>Si chiede di passare dal tocco «remoto» al dito che fa da mouse (e viceversa): la finestra salva la scelta per tutte le sessioni.</summary>
    public event EventHandler? TouchModeToggleRequested;

    /// <summary>Gesto a più dita che riguarda RdpManager e non il PC remoto (scheda precedente/successiva, mostra/nascondi la barra): lo esegue la finestra principale.</summary>
    public event EventHandler<TouchActionKind>? TouchCommandRequested;

    private void OnTouchCommand(TouchActionKind kind)
    {
        switch (kind)
        {
            case TouchActionKind.AltTab:
                SendAltTab();
                break;
            case TouchActionKind.ShowDesktop:
                SendWinD();
                break;
            case TouchActionKind.TaskView:
                SendWinTab();
                break;
            default:
                TouchCommandRequested?.Invoke(this, kind);
                break;
        }
    }

    /// <summary>Come il dito agisce sulla sessione (la modalità mouse vale subito; il tocco remoto dalla prossima connessione).</summary>
    public SessionTouchMode TouchMode
    {
        get => _touchMode;
        set
        {
            _touchMode = value;
            _touchModeButton.Text = SessionTouchModes.Short(value);
            UpdateTouchFilter();
        }
    }

    internal SessionTouchInput TouchInput => _touch;

    /// <summary>Cosa fa ogni gesto a più dita dentro la sessione.</summary>
    public TouchGestureMap GestureMap
    {
        get => _touch.GestureMap;
        set => _touch.GestureMap = value;
    }

    internal ToolStrip Bar => _bar;

    private void UpdateTouchFilter() => _touch.Enabled = _touchMode == SessionTouchMode.Mouse || _rightClickButton.Checked;

    /// <summary>Pulsanti della barra grandi come quelli a schermo intero (48 px logici) e menu di overflow comodo.</summary>
    private void ApplyBarTouch()
    {
        TouchUi.Apply(_bar);
        TouchUi.TouchifyStrip(_bar, TouchUi.Px(this, TouchMetrics.SessionTarget));
        int pad = TouchUi.Px(this, 10);
        _bar.OverflowButton.Padding = new Padding(pad, 0, pad, 0);
        _bar.OverflowButton.AutoSize = true;
    }

    private readonly ToolStripMenuItem _quickTextsItem = new("Testi rapidi");

    /// <summary>
    /// Connessione con le credenziali effettive (dal profilo, se ne usa uno): la usano il controllo RDP e mstsc.
    /// Null = la connessione così com'è.
    /// </summary>
    public Func<RdpConnection, RdpConnection>? ResolveForConnect { get; set; }

    /// <summary>Credenziali del Remote Desktop Gateway (null = da chiedere o stesse della connessione).</summary>
    public Func<RdpConnection, ResolvedCredentials?>? ResolveGateway { get; set; }

    /// <summary>Testi rapidi da offrire nel menu «Invia».</summary>
    public Func<IReadOnlyList<QuickText>>? QuickTexts { get; set; }

    /// <summary>Chiesta la gestione dei testi rapidi (voce «Gestisci…» del menu).</summary>
    public event EventHandler? ManageQuickTextsRequested;

    private RdpConnection Effective => ResolveForConnect?.Invoke(Connection) ?? Connection;

    /// <summary>Riempie un menu con i testi rapidi: un clic li digita in questa sessione.</summary>
    internal void FillQuickTextsMenu(ToolStripMenuItem menu)
    {
        menu.DropDownItems.Clear();
        var texts = QuickTexts?.Invoke() ?? [];
        foreach (var t in texts)
        {
            var text = t;
            var item = new ToolStripMenuItem(t.DisplayName.Replace("&", "&&")) { ToolTipText = QuickText.Preview(t.Text, 120) };
            item.Click += async (_, _) => await TypeTextAsync(text.TextToType());
            item.Enabled = State == SessionState.Connected;
            menu.DropDownItems.Add(item);
        }
        if (texts.Count > 0)
            menu.DropDownItems.Add(new ToolStripSeparator());
        menu.DropDownItems.Add("Gestisci testi rapidi…", null, (_, _) => ManageQuickTextsRequested?.Invoke(this, EventArgs.Empty));
        menu.Enabled = true;
    }

    /// <summary>Controllo ActiveX corrente (null prima della connessione); per le prove automatiche.</summary>
    internal RdpClientHost? Client => _rdp;

    /// <summary>
    /// Se falso, il controllo non mostra mai la propria finestra di richiesta credenziali
    /// (senza password l'accesso fallisce invece di chiederla). Predefinito: vero.
    /// </summary>
    public bool AllowCredentialPrompt { get; set; } = true;

    /// <summary>Vero se, con <see cref="AllowCredentialPrompt"/> falso, il controllo ha confermato PromptForCredentials = false.</summary>
    internal bool PromptForCredentialsDisabledVerified { get; private set; }

    /// <summary>Ultimo codice di disconnessione ricevuto dal controllo (null se mai disconnessa).</summary>
    public int? LastDisconnectReason { get; private set; }

    /// <summary>Codice esteso (ExtendedDisconnectReason) dell'ultima disconnessione, se disponibile.</summary>
    public int? LastExtendedDisconnectReason { get; private set; }

    /// <summary>Spiegazione dell'ultima disconnessione (causa probabile e cosa fare); null se non c'è stata.</summary>
    public ConnectionErrorInfo? LastError { get; private set; }

    /// <summary>Testo lungo per il riquadro della sessione disconnessa (spiegazione dell'errore).</summary>
    private string? _errorDetail;

    /// <summary>Testo mostrato al posto della sessione disconnessa (per le prove automatiche).</summary>
    internal string MessageText => _message.Text;

    /// <summary>Vero mentre il controllo mostra l'avviso sull'identità/certificato del server.</summary>
    public bool AuthenticationWarningVisible { get; private set; }

    /// <summary>Quante volte il controllo ha mostrato l'avviso certificato dall'ultima Connect().</summary>
    internal int AuthenticationWarningCount { get; private set; }
    public SessionState State { get; private set; }
    public string StateText { get; private set; } = "";
    public bool IsDetached { get; private set; }

    /// <summary>Tentativi di riconnessione automatica fatti dall'ultima connessione riuscita.</summary>
    public int ReconnectAttempts => _reconnectAttempts;

    /// <summary>Vero mentre si aspetta il prossimo tentativo di riconnessione automatica.</summary>
    public bool ReconnectPending => _reconnectTimer.Enabled;

    /// <summary>Barra comandi della sessione: nascosta a schermo intero, dove c'è la barra di passaggio.</summary>
    public bool ToolbarVisible
    {
        get => _toolbarVisible;
        set => _bar.Visible = _toolbarVisible = value; // Visible di un controllo nascosto (scheda non scelta) è sempre falso
    }

    private bool _toolbarVisible = true;

    public event EventHandler? StateChanged;
    public event EventHandler? CloseRequested;
    public event EventHandler? DetachToggleRequested;
    public event EventHandler? FullScreenRequested;
    public event EventHandler? SnapshotRequested;

    /// <summary>
    /// Il controllo sta per mostrare una finestra modale (avviso certificato o richiesta credenziali):
    /// chi ospita la vista deve renderla visibile e portarla in primo piano.
    /// </summary>
    public event EventHandler? AttentionRequired;

    public const string AuthenticationWarningText =
        "In attesa di conferma: certificato non verificabile o credenziali richieste";

    public void SetDetached(bool detached)
    {
        IsDetached = detached;
        _detachButton.Text = detached ? "Riaggancia" : "Stacca";
        _monitorButton.Visible = detached && Screen.AllScreens.Length > 1;
    }

    /// <summary>Avvia (o riavvia) la connessione ricreando il controllo ActiveX. Con più schermi va poi a schermo intero.</summary>
    public void Connect()
    {
        ControlFullScreenAfterLogin = true;
        Connect(keepAttempts: false);
    }

    /// <summary>Vero mentre RdpManager è bloccato con il PIN: niente connessioni (né riconnessioni automatiche).</summary>
    public Func<bool>? ConnectBlocked { get; set; }

    private void Connect(bool keepAttempts)
    {
        if (ConnectBlocked?.Invoke() == true)
        {
            _reconnectTimer.Stop();
            SetState(SessionState.Disconnected, "RdpManager è bloccato: sbloccalo con il PIN per connetterti.");
            return;
        }
        _reconnectTimer.Stop();
        if (!keepAttempts)
            _reconnectAttempts = 0;
        DisposeClient();
        _resizer.Reset();
        AuthenticationWarningCount = 0;
        try
        {
            _rdp = RdpClientHost.Create();
        }
        catch (Exception ex)
        {
            SetState(SessionState.Disconnected, ex.Message + " Usa «Apri con mstsc».");
            return;
        }
        _rdp.Dock = DockStyle.Fill;
        _rdp.Connecting += (_, _) => SetState(SessionState.Connecting, "Connessione in corso…");
        _rdp.Connected += (_, _) => SetState(SessionState.Connecting, "Accesso in corso…");
        _rdp.LoginComplete += (_, _) =>
        {
            _reconnectAttempts = 0;
            SetState(SessionState.Connected, "Connessa");
            _resizer.Request(); // la finestra può essere cambiata durante la connessione
            EnterMultiScreenIfWanted();
        };
        _rdp.EnterFullScreen += (_, _) =>
        {
            InControlFullScreen = true;
            ControlFullScreenAfterLogin = true;
            if (MultimonActive)
                Try(() => _rdp!.Ocx.AdvancedSettings2.SmartSizing = false);
        };
        _rdp.LeaveFullScreen += (_, _) =>
        {
            InControlFullScreen = false;
            ControlFullScreenAfterLogin = false; // uscita scelta dall'utente: resta nella scheda finché non chiede di nuovo
            // Nella scheda il desktop remoto su più schermi è più grande: si vede tutto rimpicciolito.
            if (MultimonActive)
                Try(() => _rdp!.Ocx.AdvancedSettings2.SmartSizing = true);
        };
        _rdp.Disconnected += (_, reason) => OnDisconnected(reason);
        _rdp.AuthenticationWarningDisplayed += (_, _) =>
        {
            AuthenticationWarningVisible = true;
            AuthenticationWarningCount++;
            // Lo stesso evento arriva sia per l'avviso sul certificato sia per la richiesta credenziali.
            SetState(SessionState.Connecting, AuthenticationWarningText);
            AttentionRequired?.Invoke(this, EventArgs.Empty);
        };
        _rdp.AuthenticationWarningDismissed += (_, _) =>
        {
            AuthenticationWarningVisible = false;
            if (State == SessionState.Connecting)
                SetState(SessionState.Connecting, "Connessione in corso…");
        };
        _rdp.FatalError += (_, code) => SetState(SessionState.Disconnected, $"Errore irreversibile del controllo RDP (codice {code}). Prova «Apri con mstsc».");

        _host.Controls.Add(_rdp);
        _rdp.BringToFront();
        _pendingConnect = true;
        SetState(SessionState.Connecting, keepAttempts && _reconnectAttempts > 0
            ? $"Riconnessione automatica (tentativo {_reconnectAttempts} di {MaxAttempts})…"
            : "Connessione in corso…");
        TryStartPendingConnect();
    }

    /// <summary>Sessione su più schermi connessa e visibile che vuole lo schermo intero: ci entra (dopo l'evento in corso).</summary>
    private void EnterMultiScreenIfWanted()
    {
        if (MultimonActive && ControlFullScreenAfterLogin && !InControlFullScreen && State == SessionState.Connected && Visible && IsHandleCreated)
            BeginInvoke(() => { if (!InControlFullScreen) EnterControlFullScreen(); });
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        EnterMultiScreenIfWanted(); // scheda aperta dopo l'accesso: la sessione su più schermi va a schermo intero ora
    }

    private int MaxAttempts => Math.Clamp(Connection.AutoReconnectMaxAttempts, 0, ReconnectPolicy.MaxAllowedAttempts);

    /// <summary>Disconnessione prima di chiudere l'app (aggiornamento): niente riconnessione automatica dopo.</summary>
    public void DisconnectForShutdown()
    {
        _closing = true;
        Disconnect();
    }

    /// <summary>Vero se la chiusura con attesa (<see cref="CloseGracefully"/>) è già partita.</summary>
    public bool IsClosingGracefully { get; private set; }

    /// <summary>
    /// Chiude la sessione senza bloccare: se è connessa chiede la disconnessione e aspetta (con un timer, al massimo
    /// <paramref name="timeout"/>) che il controllo la confermi; solo allora lo elimina. Eliminare un controllo RDP
    /// ancora connesso, o dentro l'evento della sua stessa disconnessione, può restare appeso o far cadere il programma.
    /// <paramref name="afterDispose"/> parte a eliminazione avvenuta.
    /// </summary>
    public void CloseGracefully(TimeSpan timeout, Action? afterDispose = null)
    {
        if (IsDisposed || IsClosingGracefully)
            return;
        IsClosingGracefully = true;
        if (State is not (SessionState.Connected or SessionState.Connecting))
        {
            Dispose();
            afterDispose?.Invoke();
            return;
        }
        DisconnectForShutdown();
        var until = DateTime.UtcNow + timeout;
        var timer = new System.Windows.Forms.Timer { Interval = 50 };
        timer.Tick += (_, _) =>
        {
            if (!IsDisposed && State is SessionState.Connected or SessionState.Connecting && DateTime.UtcNow < until)
                return;
            timer.Stop();
            timer.Dispose();
            if (!IsDisposed)
                Dispose();
            afterDispose?.Invoke();
        };
        timer.Start();
    }

    /// <summary>La chiusura dell'app è stata annullata: la riconnessione automatica torna attiva.</summary>
    public void CancelShutdown() => _closing = false;

    public void Disconnect()
    {
        bool neverStarted = _pendingConnect;
        DisconnectCore();
        // Mai partita (il controllo non era ancora pronto): nessun evento di disconnessione arriverà, quindi la si porta giù qui.
        if (neverStarted && State == SessionState.Connecting)
            SetState(SessionState.Disconnected, "Disconnessa.");
    }

    private void DisconnectCore()
    {
        _pendingConnect = false;
        _reconnectTimer.Stop();
        if (_rdp is { IsOcxReady: true } && State is SessionState.Connected or SessionState.Connecting)
        {
            try { _rdp.Ocx.Disconnect(); } catch (Exception) { }
        }
    }

    /// <summary>Schermo intero del controllo RDP stesso (usato dalle finestre staccate).</summary>
    public void EnterControlFullScreen()
    {
        if (_rdp is null || State != SessionState.Connected)
            return;
        try { _rdp.Ocx.FullScreen = true; }
        catch (Exception ex) { MessageBox.Show(this, "Schermo intero non disponibile: " + ex.Message, "RdpManager"); }
    }

    public void OpenWithMstsc()
    {
        try { MstscLauncher.Launch(Effective); }
        catch (Exception ex) { MessageBox.Show(this, "Impossibile avviare mstsc.exe: " + ex.Message, "RdpManager", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    /// <summary>Apre la tastiera su schermo di Windows e rimette il fuoco nella sessione, così i tasti arrivano lì.</summary>
    public void OpenScreenKeyboard()
    {
        TouchUi.OpenScreenKeyboard(FindForm());
        if (IsHandleCreated)
            BeginInvoke(FocusSession);
    }

    /// <summary>Porta il fuoco della tastiera dentro la sessione remota.</summary>
    public void FocusSession()
    {
        if (_rdp is { IsHandleCreated: true, Visible: true })
            _rdp.Focus();
    }

    // ---------- comandi verso il PC remoto ----------

    /// <summary>Invia Ctrl+Alt+Canc alla sessione (il tasto vero resterebbe al PC locale).</summary>
    public bool SendCtrlAltDel()
    {
        if (_rdp?.NonScriptable is not { } ns || State != SessionState.Connected)
            return false;
        // Scan code: Ctrl 0x1D, Alt 0x38, Canc 0x53; prima le pressioni poi i rilasci in ordine inverso.
        short[] up = [0, 0, 0, -1, -1, -1];
        int[] keys = [0x1D, 0x38, 0x53, 0x53, 0x38, 0x1D];
        try
        {
            FocusSession();
            ns.SendKeys(keys.Length, ref up[0], ref keys[0]);
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or NotImplementedException)
        {
            MessageBox.Show(this, "Invio di Ctrl+Alt+Canc non riuscito: " + ex.Message, "RdpManager",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
    }

    /// <summary>Invia Esc alla sessione.</summary>
    public bool SendEscape() => SendScanCodes(0x01);

    /// <summary>Invia il tasto Windows (apre il menu Start del PC remoto).</summary>
    public bool SendWindowsKey() => SendScanCodes(0x15B); // Windows di sinistra: scan code 0x5B con il bit dei tasti estesi

    /// <summary>Alt+Tab sul PC remoto (tocco a tre dita).</summary>
    public bool SendAltTab() => SendScanCodes(0x38, 0x0F);

    /// <summary>Win+D sul PC remoto: mostra il desktop (quattro dita giù).</summary>
    public bool SendWinD() => SendScanCodes(0x15B, 0x20);

    /// <summary>Win+Tab sul PC remoto: vista attività (quattro dita su).</summary>
    public bool SendWinTab() => SendScanCodes(0x15B, 0x0F);

    /// <summary>Preme i tasti nell'ordine dato e li rilascia in ordine inverso (scan code).</summary>
    private bool SendScanCodes(params int[] scanCodes)
    {
        if (_rdp?.NonScriptable is not { } ns || State != SessionState.Connected)
            return false;
        int n = scanCodes.Length;
        short[] up = new short[n * 2];
        int[] keys = new int[n * 2];
        for (int i = 0; i < n; i++)
        {
            keys[i] = scanCodes[i];
            keys[n + i] = scanCodes[n - 1 - i];
            up[n + i] = -1;
        }
        try
        {
            FocusSession();
            ns.SendKeys(keys.Length, ref up[0], ref keys[0]);
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or NotImplementedException)
        {
            MessageBox.Show(this, "Invio del tasto non riuscito: " + ex.Message, "RdpManager", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
    }

    /// <summary>Il prossimo tocco sulla sessione vale come clic destro (lo stesso pulsante della barra).</summary>
    public void ArmRightClick() => _rightClickButton.Checked = true;

    public async Task PasteClipboardAsTypingAsync()
    {
        string text;
        try { text = Clipboard.ContainsText() ? Clipboard.GetText() : ""; }
        catch (ExternalException) { text = ""; }
        if (text.Length == 0)
        {
            MessageBox.Show(this, "Negli appunti non c'è testo.", "Incolla come digitazione", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (text.Length > TypingLimit &&
            MessageBox.Show(this, $"Il testo è lungo {text.Length} caratteri: la digitazione richiede un po' di tempo. Continuare?",
                "Incolla come digitazione", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        await TypeTextAsync(text);
    }

    private const int TypingLimit = 2000;

    /// <summary>
    /// Digita il testo nella sessione come se arrivasse dalla tastiera (caratteri Unicode, Invio per gli a capo):
    /// utile dove gli appunti non passano, per esempio nella schermata di accesso. Si ferma se l'app perde il primo piano.
    /// </summary>
    public async Task<int> TypeTextAsync(string text, CancellationToken cancellationToken = default)
    {
        if (_rdp is null || State != SessionState.Connected)
            return 0;
        FocusSession();
        await Task.Delay(50, cancellationToken);
        int typed = 0;
        var batch = new List<NativeMethods.INPUT>();
        foreach (var ch in text.Replace("\r\n", "\n").Replace('\r', '\n'))
        {
            if (!NativeMethods.IsOwnProcessForeground() || _rdp is null || State != SessionState.Connected)
                break;
            batch.Clear();
            switch (ch)
            {
                case '\n': AddVirtualKey(batch, 0x0D); break; // VK_RETURN
                case '\t': AddVirtualKey(batch, 0x09); break; // VK_TAB
                default:
                    if (char.IsControl(ch))
                        continue;
                    AddUnicode(batch, ch);
                    break;
            }
            var inputs = batch.ToArray();
            NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
            typed++;
            if (typed % 16 == 0)
                await Task.Delay(15, cancellationToken); // la sessione remota non deve perdere tasti
        }
        return typed;
    }

    private static void AddUnicode(List<NativeMethods.INPUT> list, char ch)
    {
        foreach (var up in new[] { false, true })
            list.Add(new NativeMethods.INPUT
            {
                type = NativeMethods.INPUT_KEYBOARD,
                u = new NativeMethods.InputUnion { ki = new NativeMethods.KEYBDINPUT
                {
                    wScan = ch, dwFlags = NativeMethods.KEYEVENTF_UNICODE | (up ? NativeMethods.KEYEVENTF_KEYUP : 0),
                    dwExtraInfo = NativeMethods.OwnInputMarker,
                } },
            });
    }

    private static void AddVirtualKey(List<NativeMethods.INPUT> list, ushort vk)
    {
        foreach (var up in new[] { false, true })
            list.Add(new NativeMethods.INPUT
            {
                type = NativeMethods.INPUT_KEYBOARD,
                u = new NativeMethods.InputUnion { ki = new NativeMethods.KEYBDINPUT
                {
                    wVk = vk, dwFlags = up ? NativeMethods.KEYEVENTF_KEYUP : 0, dwExtraInfo = NativeMethods.OwnInputMarker,
                } },
            });
    }

    /// <summary>Immagine della sessione così come è mostrata (null se la sessione non è visibile).</summary>
    public Bitmap? CaptureSession()
    {
        if (_rdp is not { IsHandleCreated: true, Visible: true } rdp || rdp.Width <= 0 || rdp.Height <= 0)
            return null;
        var bmp = new Bitmap(rdp.Width, rdp.Height);
        try
        {
            using var g = Graphics.FromImage(bmp);
            if (FindForm() is { } form && Form.ActiveForm == form)
            {
                // In primo piano: copia diretta dallo schermo, la più fedele.
                g.CopyFromScreen(rdp.PointToScreen(Point.Empty), Point.Empty, rdp.Size);
            }
            else
            {
                var hdc = g.GetHdc();
                try { NativeMethods.PrintWindow(rdp.Handle, hdc, NativeMethods.PW_RENDERFULLCONTENT); }
                finally { g.ReleaseHdc(hdc); }
            }
            return bmp;
        }
        catch (Exception ex) when (IsCaptureFailure(ex))
        {
            bmp.Dispose();
            return null;
        }
    }

    /// <summary>
    /// Lo schermo non si può copiare (sessione di Windows bloccata, desktop sicuro, salvaschermo, monitor spento):
    /// niente immagine invece di un errore che farebbe cadere l'app.
    /// </summary>
    private static bool IsCaptureFailure(Exception ex) =>
        ex is System.ComponentModel.Win32Exception or ExternalException or ArgumentException or InvalidOperationException;

    /// <summary>
    /// Copia dallo schermo della zona della sessione (null se non è visibile). La usa la panoramica, che è esclusa
    /// dalle catture: così si vede la sessione anche se la panoramica le sta sopra.
    /// </summary>
    public Bitmap? CaptureFromScreen()
    {
        if (_rdp is not { IsHandleCreated: true, Visible: true } rdp || rdp.Width <= 0 || rdp.Height <= 0)
            return null;
        var bmp = new Bitmap(rdp.Width, rdp.Height);
        try
        {
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(rdp.PointToScreen(Point.Empty), Point.Empty, rdp.Size);
            return bmp;
        }
        catch (Exception ex) when (IsCaptureFailure(ex))
        {
            bmp.Dispose();
            return null;
        }
    }


    // ---------- connessione ----------

    /// <summary>Il controllo ActiveX richiede una finestra visibile: la connessione parte appena c'è.</summary>
    private void TryStartPendingConnect()
    {
        if (!_pendingConnect || _rdp is null || !Visible || !IsHandleCreated)
            return;
        if (!_rdp.Created)
            _rdp.CreateControl();
        if (!_rdp.IsOcxReady)
            return;
        _pendingConnect = false;
        try
        {
            ConfigureClient(_rdp.Ocx);
            _rdp.Ocx.Connect();
        }
        catch (Exception ex)
        {
            SetState(SessionState.Disconnected, "Impossibile avviare la connessione: " + ex.Message);
        }
    }

    private void ConfigureClient(dynamic ocx)
    {
        var c = Effective;
        ocx.Server = c.Host;
        if (!string.IsNullOrEmpty(c.Username))
            ocx.UserName = c.Username;
        if (!string.IsNullOrEmpty(c.Domain))
            ocx.Domain = c.Domain;

        var size = c.ResolutionMode == ResolutionMode.Fixed
            ? new Size(c.DesktopWidth, c.DesktopHeight)
            : ClampSize(_host.ClientSize);
        ocx.DesktopWidth = size.Width;
        ocx.DesktopHeight = size.Height;
        _lastSentSize = size;
        var quality = QualitySettings.For(c.Quality);
        Try(() => ocx.ColorDepth = quality.ColorDepth);
        Try(() => ocx.ConnectingText = $"Connessione a {c.Host}…");
        Try(() => ocx.FullScreenTitle = $"{c.DisplayName} - RdpManager");

        // Scala del desktop remoto uguale a quella del monitor su cui è la sessione.
        int startScale = MonitorLayout.DesktopScaleFactor(DeviceDpi);
        _resizer.SetBaseline(size, startScale);
        Try(() => ocx.SetExtendedProperty("DesktopScaleFactor", (uint)startScale));
        Try(() => ocx.SetExtendedProperty("DeviceScaleFactor", (uint)DeviceScaleFactor(startScale)));

        dynamic adv = ocx.AdvancedSettings2;
        adv.RDPPort = c.Port;
        // Profilo di qualità: effetti grafici, compressione, cache e tipo di rete (7 = rilevamento automatico).
        Try(() => adv.PerformanceFlags = quality.PerformanceFlags);
        Try(() => adv.Compress = quality.Compression ? 1 : 0);
        Try(() => adv.BitmapPersistence = quality.BitmapCaching ? 1 : 0);
        Try(() => ocx.AdvancedSettings8.NetworkConnectionType = (uint)quality.ConnectionType);
        // Sessione tenuta sveglia: segnale periodico contro le chiusure per inattività (0 = spento).
        if (KeepAlive.IntervalFor(c) is int keepAlive and > 0)
            Try(() => adv.keepAliveInterval = keepAlive);
        adv.RedirectDrives = c.RedirectDrives;
        Try(() => adv.RedirectPrinters = c.RedirectPrinters);
        // La riconnessione del controllo stesso (stessa sessione, pochi secondi) resta sempre attiva;
        // quella dell'app (nuova Connect dopo una disconnessione) dipende da AutoReconnect.
        Try(() => adv.EnableAutoReconnect = true);
        Try(() => adv.SmartSizing = SessionFit.ShouldSmartSize(c.ResolutionMode, size, _host.ClientSize));
        ConfigureTouch(ocx);
        if (!string.IsNullOrEmpty(c.Password))
            adv.ClearTextPassword = c.Password;

        Try(() => ocx.SecuredSettings2.AudioRedirectionMode = (int)c.AudioMode);
        // Le combinazioni di Windows (Alt+Tab, tasto Windows…) restano al PC locale e il controllo non installa un
        // proprio hook di tastiera: le scorciatoie dell'app (RegisterHotKey) arrivano sempre a RdpManager.
        Try(() => ocx.SecuredSettings2.KeyboardHookMode = 0);

        // Proprietà delle versioni più recenti dell'interfaccia: se mancano si prosegue.
        Try(() =>
        {
            dynamic adv8 = ocx.AdvancedSettings8;
            adv8.RedirectClipboard = c.RedirectClipboard;
            adv8.EnableCredSspSupport = true;  // NLA
            adv8.AuthenticationLevel = 2;      // avvisa se il server non è verificabile
        });
        Try(() => ocx.AdvancedSettings8.AudioCaptureRedirectionMode = c.RedirectMicrophone);
        if (c.HasGateway)
            ConfigureGateway(ocx, c);
        ConfigureMonitors(_rdp!.Ocx, c);
        var prompt = CredentialPromptPolicy.For(!string.IsNullOrEmpty(c.Password), AllowCredentialPrompt);
        if (!prompt.Strict)
        {
            // Il controllo nuovo parte con la richiesta permessa: con una password salvata va vietata a ogni
            // connessione, altrimenti dopo una caduta Windows richiede di nuovo le credenziali.
            Try(() => _rdp!.NonScriptable?.put_PromptForCredentials(prompt.PromptForCredentials));
            Try(() => (_rdp!.Ocx as IMsRdpClientNonScriptable5)?.put_AllowPromptingForCredentials(prompt.AllowPrompting));
        }
        else
        {
            // Richiesta disattivata esplicitamente: se non si riesce a garantirlo, non ci si connette.
            var ns = _rdp!.NonScriptable ?? throw new InvalidOperationException("impossibile disattivare la richiesta di credenziali");
            ns.put_PromptForCredentials(false);
            if (ns.get_PromptForCredentials())
                throw new InvalidOperationException("la richiesta di credenziali risulta ancora attiva");
            // Con NLA serve anche questo, altrimenti Windows mostra comunque «Immettere le credenziali».
            var ns5 = _rdp.Ocx as IMsRdpClientNonScriptable5 ?? throw new InvalidOperationException("impossibile vietare la richiesta di credenziali (IMsRdpClientNonScriptable5 assente)");
            ns5.put_AllowPromptingForCredentials(false);
            if (ns5.get_AllowPromptingForCredentials())
                throw new InvalidOperationException("la richiesta di credenziali risulta ancora permessa");
            PromptForCredentialsDisabledVerified = true;
        }
    }

    /// <summary>
    /// Esito dell'ultima configurazione multi-schermo del controllo (null = sessione a uno schermo o tutto applicato).
    /// Valorizzato quando il controllo non ha accettato <c>UseMultimon</c> o la scelta di un sottoinsieme.
    /// </summary>
    internal string? MonitorFallbackNote { get; private set; }

    /// <summary>
    /// Fa usare davvero più schermi alla sessione a schermo intero: <c>UseMultimon</c> di IMsRdpClientNonScriptable5 e,
    /// per un sottoinsieme di schermi, la proprietà estesa «SelectedMonitors» (indici come in mstsc). Ogni passo è
    /// verificato a runtime. Ripiego se il controllo li rifiuta: la sessione resta a uno schermo (UseMultimon) oppure,
    /// per il sottoinsieme, copre gli schermi sotto la finestra a schermo intero (che
    /// <see cref="Screens.FullScreenBounds"/> dimensiona sull'insieme scelto); per l'esattezza resta «Apri con mstsc»,
    /// che passa «use multimon» e «selectedmonitors» dal .rdp.
    /// </summary>
    private void ConfigureMonitors(object ocx, RdpConnection c)
    {
        MonitorFallbackNote = null;
        MultimonActive = false;
        var resolution = Screens.Resolve(c);
        if (!resolution.UseMultimon)
            return;
        bool multimon = false;
        try
        {
            if (ocx is IMsRdpClientNonScriptable5 ns5)
            {
                ns5.put_UseMultimon(true);
                multimon = ns5.get_UseMultimon();
            }
        }
        catch (Exception) { }
        if (!multimon)
        {
            MonitorFallbackNote = "Il controllo di Desktop remoto non supporta più schermi: la sessione usa uno schermo solo. Per più schermi usa «Apri con mstsc».";
            return;
        }
        MultimonActive = true;
        if (resolution.Indexes.Count >= Screens.All().Count)
            return;
        try
        {
            ((dynamic)ocx).SetExtendedProperty("SelectedMonitors", string.Join(",", resolution.Indexes));
        }
        catch (Exception)
        {
            MonitorFallbackNote = "Il controllo non permette di scegliere gli schermi: la sessione copre quelli sotto la finestra a schermo intero. Per la scelta esatta usa «Apri con mstsc».";
        }
    }

    /// <summary>
    /// Remote Desktop Gateway: host, uso sempre (TSC_PROXY_MODE_DIRECT) e credenziali. Se il controllo non accetta
    /// il gateway la connessione non parte (andare diretti al PC remoto non è quello che l'utente ha chiesto).
    /// </summary>
    private void ConfigureGateway(dynamic ocx, RdpConnection c)
    {
        dynamic ts = ocx.TransportSettings;
        ts.GatewayHostname = c.GatewayHost.Trim();
        ts.GatewayUsageMethod = 1u;         // TSC_PROXY_MODE_DIRECT: usa sempre il gateway
        ts.GatewayProfileUsageMethod = 1u;  // impostazioni esplicite, non quelle predefinite
        ts.GatewayCredsSource = 0u;         // TSC_PROXY_CREDS_MODE_USERPASS
        bool same = c.GatewayCredentials == GatewayCredentialsSource.SameAsConnection;
        Try(() => ocx.TransportSettings2.GatewayCredSharing = same ? 1u : 0u);
        if (!same && ResolveGateway?.Invoke(Connection) is { } g)
        {
            dynamic ts2 = ocx.TransportSettings2;
            ts2.GatewayUsername = g.Username;
            ts2.GatewayDomain = g.Domain;
            if (!string.IsNullOrEmpty(g.Password))
                ts2.GatewayPassword = g.Password;
        }
    }

    /// <summary>
    /// Tocco passato al PC remoto (modalità «remoto»): si prova ad accendere l'ingresso touch del controllo; nelle
    /// versioni che non lo conoscono la proprietà manca e si prosegue (Windows trasforma il tocco in mouse).
    /// Con la modalità «mouse» il tocco remoto resta spento: il dito lo gestisce l'app.
    /// </summary>
    private void ConfigureTouch(dynamic ocx)
    {
        bool remote = _touchMode == SessionTouchMode.Remote;
        foreach (var name in TouchProperties)
        {
            string n = name;
            Try(() => ocx.SetExtendedProperty(n, remote));
        }
    }

    private static readonly string[] TouchProperties = ["EnableTouchInput", "RedirectTouchInput"];

    /// <summary>Il controllo accetta come fattore del dispositivo solo 100, 140 o 180.</summary>
    private static int DeviceScaleFactor(int desktopScale) => desktopScale switch
    {
        < 125 => 100,
        < 175 => 140,
        _ => 180,
    };

    /// <summary>
    /// Adatta la risoluzione remota alla scheda o finestra (e alla scala del monitor) senza riconnettere,
    /// se il server lo permette; altrimenti l'immagine viene scalata.
    /// </summary>
    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated)
            return;
        // L'evento arriva da un altro thread, e il monitor sta ancora cambiando: la finestra si assesta e poi si aggiorna.
        try { BeginInvoke(() => _resizer.Request()); } catch (InvalidOperationException) { }
    }

    /// <summary>Il coordinatore (logica in Core) agisce sul controllo tramite questa classe.</summary>
    private sealed class ResizeTarget(RdpSessionView v) : IResizeTarget
    {
        // Più schermi: il PC remoto ha la disposizione dei monitor; cambiarla con la misura della scheda la ridurrebbe a uno.
        public bool IsConnected => v._rdp is not null && v.State == SessionState.Connected && !v.MultimonActive;
        public bool IsShown => v.Visible && v.IsHandleCreated && v._host.ClientSize.Width > 0 && v._host.ClientSize.Height > 0;
        public ResolutionMode Mode => v.Connection.ResolutionMode;
        public Size ClientSize => v._host.ClientSize;
        public int Scale => MonitorLayout.DesktopScaleFactor(v.DeviceDpi);

        public bool TryUpdate(Size size, int scale)
        {
            if (v._rdp is null)
                return false;
            v._rdp.Ocx.UpdateSessionDisplaySettings((uint)size.Width, (uint)size.Height, (uint)size.Width, (uint)size.Height, 0u,
                (uint)scale, (uint)DeviceScaleFactor(scale));
            v._lastSentSize = size;
            return true;
        }

        public void UpdateSmartSizing()
        {
            // Risoluzione fissa: se il tablet è piccolo o ruota, l'immagine si scala per stare nello schermo.
            if (v._rdp is null)
                return;
            bool smart = SessionFit.ShouldSmartSize(ResolutionMode.Fixed, v._lastSentSize, v._host.ClientSize);
            Try(() => v._rdp.Ocx.AdvancedSettings2.SmartSizing = smart);
        }

        public void GiveUp()
        {
            // Server o controllo senza ridimensionamento dinamico: si scala l'immagine.
            if (v._rdp is not null)
                Try(() => v._rdp.Ocx.AdvancedSettings2.SmartSizing = true);
        }
    }

    private sealed class WinFormsResizeTimer : IResizeTimer
    {
        private readonly System.Windows.Forms.Timer _timer = new();

        public WinFormsResizeTimer() => _timer.Tick += (_, _) => Elapsed?.Invoke();

        public event Action? Elapsed;

        public void Restart(int delayMs)
        {
            _timer.Stop();
            _timer.Interval = delayMs;
            _timer.Start();
        }

        public void Stop() => _timer.Stop();
    }

    private void OnDisconnected(int reason)
    {
        if (IsDisposed)
            return;
        LastDisconnectReason = reason;
        LastExtendedDisconnectReason = null;
        AuthenticationWarningVisible = false;
        if (_rdp is not null)
        {
            try { LastExtendedDisconnectReason = (int)_rdp.Ocx.ExtendedDisconnectReason; } catch (Exception) { }
        }
        var info = ConnectionErrors.Explain(reason, LastExtendedDisconnectReason, Connection.HasGateway);
        LastError = info;
        string text = DisconnectReasons.Describe(reason);
        string? native = null;
        if (!DisconnectReasons.IsUserInitiated(reason) && _rdp is not null)
        {
            // Descrizione localizzata fornita dal controllo stesso, se disponibile.
            try
            {
                dynamic ocx = _rdp.Ocx;
                string? described = ocx.GetErrorDescription((uint)reason, (uint)ocx.ExtendedDisconnectReason);
                if (!string.IsNullOrWhiteSpace(described))
                    text = native = described.Trim();
            }
            catch (Exception) { }
        }

        _errorDetail = info.ToMessage() +
                       (native is not null && native != info.Title ? $"\n\nMessaggio di Windows: {native}" : "");
        AppLog.Default?.Connection(LogLevel.Info, "Disconnessa", Connection,
            $"codice {reason}" + (LastExtendedDisconnectReason is int ext and > 0 ? $", esteso {ext}" : "") + $", {info.Kind}");
        if (!_closing && ReconnectPolicy.ShouldReconnect(Connection, reason, _reconnectAttempts))
        {
            _reconnectAttempts++;
            var delay = ReconnectPolicy.DelayBefore(_reconnectAttempts);
            SetState(SessionState.Disconnected,
                $"Disconnessa: {text} — nuovo tentativo tra {delay.TotalSeconds:0} s ({_reconnectAttempts} di {MaxAttempts})");
            _reconnectTimer.Interval = (int)delay.TotalMilliseconds;
            _reconnectTimer.Start();
            return;
        }
        SetState(SessionState.Disconnected, $"Disconnessa: {text}");
    }

    /// <summary>Solo per le prove automatiche: simula uno stato senza un server vero.</summary>
    internal void SetStateForTests(SessionState state, string text) => SetState(state, text);

    private void SetState(SessionState state, string text)
    {
        if (IsDisposed)
            return; // evento arrivato dopo la chiusura della scheda
        if (state == SessionState.Connected)
            LastDisconnectReason = LastExtendedDisconnectReason = null; // il codice di una disconnessione passata non vale più
        State = state;
        StateText = text;
        // Le descrizioni del controllo possono essere su più righe: nella barra va una riga sola.
        var oneLine = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        _stateLabel.Text = $"{Connection.DisplayName} — {(oneLine.Length > 110 ? oneLine[..110] + "…" : oneLine)}";
        _stateLabel.ToolTipText = text;
        ApplyStateColor();
        _reconnectButton.Enabled = state != SessionState.Connecting;
        if (state != SessionState.Disconnected)
            _errorDetail = null;
        _message.Text = state == SessionState.Disconnected
            ? (_errorDetail ?? text) + "\n\nPremi «Riconnetti» (F5) oppure «Apri con mstsc»."
            : "";
        if (state == SessionState.Connected)
            AppLog.Default?.Connection(LogLevel.Info, "Connessa", Connection);
        if (_rdp is not null)
            _rdp.Visible = state != SessionState.Disconnected;
        UpdateLoadingOverlay(state, text);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Il controllo RDP (finestra nativa, a pieno riquadro) copre sempre la scritta sotto di lui: durante la connessione la
    /// scritta «Connessione in corso…» va quindi portata sopra, e tolta appena la sessione è connessa. Se il controllo
    /// mostra una sua finestra (avviso del certificato, credenziali) la scritta si fa da parte per non coprirla.
    /// </summary>
    private void UpdateLoadingOverlay(SessionState state, string text)
    {
        if (state == SessionState.Connecting && !AuthenticationWarningVisible)
        {
            _message.Text = text;
            _message.Visible = true;
            _message.BringToFront();
        }
        else if (state != SessionState.Disconnected)
        {
            _message.Visible = false;
            _rdp?.BringToFront();
        }
        else
        {
            _message.Visible = true;
            _message.BringToFront();
        }
    }

    /// <summary>Per le prove: la scritta di caricamento è visibile e sta sopra a tutti gli altri controlli della sessione.</summary>
    internal bool LoadingOverlayOnTop => _message.Visible && _host.Controls.GetChildIndex(_message) == 0;

    internal void SetAuthenticationWarningForTests(bool visible) => AuthenticationWarningVisible = visible;

    /// <summary>Per le prove: aggiunge un controllo che copre la scheda come il controllo RDP vero.</summary>
    internal void AddCoverForTests(Control cover) { cover.Dock = DockStyle.Fill; _host.Controls.Add(cover); cover.BringToFront(); }

    /// <summary>Colore del testo di stato, leggibile nel tema corrente (almeno 4,5:1 sul fondo della barra).</summary>
    private void ApplyStateColor()
    {
        var p = ThemeManager.Current;
        _stateLabel.ForeColor = State switch
        {
            SessionState.Connected => p.Success,
            SessionState.Disconnected => p.Danger,
            SessionState.Connecting => p.Warning,
            _ => p.Text,
        };
    }

    /// <summary>Dopo un cambio di tema.</summary>
    internal void RefreshStateColors() => ApplyStateColor();

    /// <summary>Parola breve dello stato, la stessa usata in barra laterale e barra di passaggio.</summary>
    public static string StateWord(SessionState state) => state switch
    {
        SessionState.Connected => "Connessa",
        SessionState.Connecting => "In connessione",
        SessionState.Disconnected => "Disconnessa",
        _ => "Pronta",
    };

    public static Color StateColor(SessionState state) => state switch
    {
        SessionState.Connected => UiColors.Connected,
        SessionState.Connecting => UiColors.Connecting,
        SessionState.Disconnected => UiColors.Disconnected,
        _ => UiColors.Idle,
    };

    private static Size ClampSize(Size s) =>
        new(Math.Clamp(s.Width - s.Width % 2, 640, 8192), Math.Clamp(s.Height, 480, 8192));

    private static void Try(Action action)
    {
        try { action(); } catch (Exception) { }
    }

    private void DisposeClient()
    {
        if (_rdp is null)
            return;
        DisconnectCore();
        InControlFullScreen = false;
        var old = _rdp;
        _rdp = null;
        _host.Controls.Remove(old);
        try { old.Dispose(); } catch (Exception) { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _closing = true;
            _resizer.Reset();
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _reconnectTimer.Dispose();
            _touch.Dispose();
            DisposeClient();
        }
        base.Dispose(disposing);
    }
}
