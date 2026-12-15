using RdpManager.Core;
using RdpManager.Rdp;

namespace RdpManager.UI;

// Sessioni, schermo intero dell'app, barra laterale, monitor e scorciatoie.
public sealed partial class MainForm
{
    private readonly Panel _root = new() { Dock = DockStyle.Fill };
    private readonly Panel _sidebar = new() { Dock = DockStyle.Left, Width = 280, BackColor = SystemColors.Window };
    private readonly Splitter _splitter = new() { Dock = DockStyle.Left, Width = 5, MinSize = 180, MinExtra = 300 };
    private readonly Panel _edge = new() { Dock = DockStyle.Left, Width = 6, BackColor = ThemeManager.Light.Rail, Cursor = Cursors.Hand, Visible = false };
    private readonly Panel _content = new() { Dock = DockStyle.Fill };
    private readonly FullScreenSideBar _fsBar = new() { Visible = false };
    private readonly ToolStripButton _pinButton = new("A comparsa") { Alignment = ToolStripItemAlignment.Right, CheckOnClick = false };
    private readonly ToolTip _tips = new();
    private readonly System.Windows.Forms.Timer _edgeTimer = new() { Interval = 120 };
    private ShortcutMap _shortcuts = new();

    private bool _fullScreen;
    private FormBorderStyle _savedBorder;
    private FormWindowState _savedState;
    private Rectangle _savedBounds;
    private Padding _tabInsets;

    /// <summary>Barra fissa nascosta a mano (Ctrl+Alt+B): resta nascosta finché non la si rimostra.</summary>
    private bool _sidebarHiddenByUser;
    /// <summary>Barra a comparsa attualmente aperta sopra le sessioni.</summary>
    private bool _sidebarRevealed;
    private int _sidebarAwayTicks, _fsBarAwayTicks;

    /// <summary>Barra fissa a schermo intero nascosta a mano (scorciatoia della barra laterale).</summary>
    private bool _fsBarHiddenByUser;
    /// <summary>Barra a schermo intero aperta sopra la sessione (a comparsa o richiamata).</summary>
    private bool _fsBarRevealed;
    /// <summary>Da quando il mouse è sul bordo della barra a comparsa (null = non c'è).</summary>
    private DateTime? _fsEdgeSince;
    private DateTime _fsBarShownUntil;
    private readonly System.Windows.Forms.Timer _thumbTimer = new() { Interval = 2000 };
    /// <summary>Bordo della barra laterale a comparsa, da trascinare per cambiarne la larghezza (quella fissa ha lo splitter).</summary>
    private readonly ResizeGrip _sidebarGrip = new() { Edge = DockStyle.Right, Visible = false };
    private int _barDragStartThickness, _sidebarDragStartWidth;

    private void BuildLayout()
    {
        _sidebar.Controls.Add(_tree);
        _sidebar.Controls.Add(BuildTouchBar());
        _sidebar.Controls.Add(BuildTreeToolbar());
        _sidebar.Controls.Add(_search);
        _sidebar.Controls.Add(BuildSidebarHeader());
        _sidebar.Controls.Add(_sidebarGrip);
        _tips.SetToolTip(_sidebarGrip, "Trascina per cambiare la larghezza della barra laterale");
        _sidebarGrip.Drag += (_, e) => OnSidebarResize(e);
        _splitter.SplitterMoved += (_, _) => RememberSidebarWidth();

        _content.Controls.Add(_tabs);
        _content.Controls.Add(_emptyHint);
        _content.Resize += (_, _) => LayoutOverlays();

        // Ordine di aggiunta = ordine di aggancio dall'esterno verso l'interno, al contrario.
        _root.Controls.Add(_content);
        _root.Controls.Add(_splitter);
        _root.Controls.Add(_sidebar);
        _root.Controls.Add(_edge);
        _root.Controls.Add(_fsBar);
        _root.Resize += (_, _) => LayoutOverlays();

        _tips.SetToolTip(_edge, "Barra laterale");
        _edge.MouseEnter += (_, _) => ShowSidebar(focusSearch: false);
        _edge.Click += (_, _) => ShowSidebar(focusSearch: false);

        _fsBar.SessionClicked += (_, view) => SelectView(view);
        _fsBar.ConnectionClicked += (_, c) => OpenSession(c);
        _fsBar.WorkspaceClicked += (_, ws) => OpenWorkspace(ws);
        _fsBar.ActionClicked += (_, action) => ExecuteShortcut(action);
        _fsBar.SessionActionClicked += (_, action) => ExecuteSessionAction(action);
        _fsBar.ResizeDrag += (_, e) => OnFullScreenBarResize(e);
        _fsBar.QuickTextClicked += async (_, t) =>
        {
            if (CurrentView is { State: SessionState.Connected } v)
                await v.TypeTextAsync(t.TextToType());
        };
        _thumbTimer.Tick += (_, _) => RefreshBarThumbnails();
        _edgeTimer.Tick += (_, _) => OnEdgeTimer();
        _edgeTimer.Start();
    }

    private void ApplySettings()
    {
        _shortcuts = _doc.Settings.GetShortcuts();
        if (AppLog.Default is { } log)
            log.Verbose = _doc.Settings.VerboseLog;
        if (Form.ActiveForm == this || NativeMethods.IsOwnProcessForeground())
            RegisterSessionHotkeys();
        var gestureMap = _doc.Settings.GestureMap;
        foreach (var v in AllViews)
        {
            v.TouchMode = _doc.Settings.SessionTouch;
            v.GestureMap = gestureMap;
        }
        if (_mainTouch is not null)
            _mainTouch.GestureMap = gestureMap;
        _fullScreenItem.ShortcutKeyDisplayString = $"F11, {_shortcuts[ShortcutAction.ToggleFullScreen]}";
        _sidebarItem.ShortcutKeyDisplayString = _shortcuts[ShortcutAction.ToggleSidebar].ToString();
        _nextSessionItem.ShortcutKeyDisplayString = _shortcuts[ShortcutAction.NextSession].ToString();
        _previousSessionItem.ShortcutKeyDisplayString = _shortcuts[ShortcutAction.PreviousSession].ToString();
        _overviewItem.ShortcutKeyDisplayString = _shortcuts[ShortcutAction.Overview].ToString();
        _lockItem.ShortcutKeyDisplayString = _shortcuts[ShortcutAction.Lock].ToString();
        _quickSearchItem.ShortcutKeyDisplayString = _shortcuts[ShortcutAction.QuickSearch].ToString();
        _splitItem.ShortcutKeyDisplayString = _shortcuts[ShortcutAction.ToggleSplitView].ToString();
        UpdateEmptyHint();
        ApplySidebarLayout();
        RefreshTouchMode();
        if (_fullScreen)
            UpdateFullScreenBounds();
    }

    private void ShowSettings()
    {
        var copy = _doc.Settings.Clone();
        // Le combinazioni premute nella finestra servono a registrare le scorciatoie (anche quella globale).
        _sessionHotkeysSuspended = true;
        UnregisterSessionHotkeys();
        UnregisterGlobalHotkey();
        bool ok;
        try
        {
            using var dlg = new SettingsDialog(copy);
            ok = dlg.ShowDialog(this) == DialogResult.OK;
        }
        finally
        {
            _sessionHotkeysSuspended = false;
        }
        if (!ok)
        {
            RegisterGlobalHotkey();
            return;
        }
        _doc.Settings = copy;
        SaveConnections();
        ApplySettings();
        ApplyTheme();
        ApplySystemIntegration();
    }

    // ---------- sessioni ----------

    /// <summary>Sessione su cui agiscono menu e scorciatoie: quella della scheda scelta, o nella vista affiancata quella col fuoco.</summary>
    internal RdpSessionView? CurrentView =>
        _splitLeft is { } left && _splitRight is { } right
            ? (right.ContainsFocus ? right : left.ContainsFocus ? left : _splitActive ?? left)
            : _tabs.SelectedTab?.Tag as RdpSessionView;

    internal IEnumerable<RdpSessionView> AllViews =>
        _tabs.TabPages.Cast<TabPage>().Select(p => (RdpSessionView)p.Tag!).Concat(_detached.Select(d => d.View));

    private List<RdpSessionView> TabViews => _tabs.TabPages.Cast<TabPage>().Select(p => (RdpSessionView)p.Tag!).ToList();

    private void ConnectSelected()
    {
        if (_multi.Count > 1)
            ConnectGroup();
        else if (SelectedConnection is { } c)
            OpenSession(c);
    }

    internal void OpenSession(RdpConnection c)
    {
        // Bloccata con il PIN: nessuna sessione nuova (né password lette) finché non si sblocca.
        if (_locked || _shutdownInProgress)
            return;
        // Una sessione per connessione: se è già aperta la si porta in primo piano.
        var existing = AllViews.FirstOrDefault(v => v.Connection == c);
        if (existing is not null)
        {
            SelectView(existing);
            if (existing.State == SessionState.Disconnected && !existing.ReconnectPending)
                existing.Connect();
            return;
        }

        var view = new RdpSessionView(c);
        var previous = SessionState.Idle;
        view.StateChanged += (_, _) =>
        {
            OnSessionStateChanged(view, previous);
            previous = view.State;
        };
        view.CloseRequested += (_, _) => CloseSession(view);
        view.DetachToggleRequested += (_, _) => ToggleDetach(view);
        view.FullScreenRequested += (_, _) => { if (!view.IsDetached) ToggleFullScreen(); };
        view.SnapshotRequested += async (_, _) => await SaveSnapshotAsync(view);
        view.AttentionRequired += (_, _) => BringSessionToFront(view);
        view.ResolveForConnect = connection => _doc.WithResolvedCredentials(connection);
        view.ResolveGateway = connection => _doc.ResolveGatewayCredentials(connection);
        view.QuickTexts = () => _doc.QuickTexts;
        view.ConnectBlocked = () => _locked;
        view.ManageQuickTextsRequested += (_, _) => ManageQuickTexts();
        view.ScreensMenuOpening += (_, items) => FillScreensMenu(items, view);
        WireSessionTouch(view);
        ConfigureNewSession?.Invoke(view);
        AddTab(view);
        view.Connect();
    }

    private void OnSessionStateChanged(RdpSessionView view, SessionState previous)
    {
        RecordHistory(view, previous);
        UpdateSessionTab(view);
        if (view.State == SessionState.Connected && previous != SessionState.Connected)
        {
            _doc.MarkConnected(view.Connection.Id, DateTime.UtcNow);
            _reach[view.Connection.Id] = ReachabilityStatus.Reachable;
            SaveConnections();
            RefreshTree();
        }
        else
        {
            UpdateTreeStates();
        }
        UpdateFullScreenBarSessions();
    }

    /// <summary>Connette tutte le connessioni della cartella (e sottocartelle), ognuna nella sua scheda.</summary>
    internal void ConnectFolder(string folder)
    {
        var list = _doc.ConnectionsInFolder(folder);
        if (list.Count == 0)
            return;
        if (list.Count > 6 &&
            MessageBox.Show(this, $"Aprire {list.Count} sessioni insieme?", "Connetti tutta la cartella",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        foreach (var c in list)
            OpenSession(c);
    }

    private void SelectView(RdpSessionView view)
    {
        if (view.IsDetached)
        {
            _detached.FirstOrDefault(d => d.View == view)?.Activate();
            return;
        }
        if (IsSplit && !IsSplitView(view))
            LeaveSplit();
        if (!IsSplit && PageOf(view) is { } page)
            _tabs.SelectedTab = page;
        if (Form.ActiveForm != this)
            Activate();
        BeginInvoke(view.FocusSession);
    }

    private void AddTab(RdpSessionView view)
    {
        // Una scheda nuova sotto la vista affiancata resterebbe nascosta: si torna alle schede.
        if (IsSplit)
            LeaveSplit();
        var page = new TabPage { Tag = view };
        page.Controls.Add(view);
        view.ToolbarVisible = !_fullScreen;
        ThemeManager.Apply(view);
        _tabs.TabPages.Add(page);
        _tabs.Visible = true;
        _emptyHint.Visible = false;
        _tabs.SelectedTab = page;
        UpdateSessionTab(view);
    }

    /// <summary>Esito dell'ultima richiesta di primo piano (per le prove automatiche).</summary>
    internal WindowAttention.Result? LastAttentionResult { get; private set; }

    /// <summary>Rende visibile la sessione che ha aperto un avviso/richiesta modale: scheda selezionata, finestra ripristinata e in primo piano.</summary>
    private void BringSessionToFront(RdpSessionView view)
    {
        Form host;
        if (view.IsDetached)
        {
            host = _detached.First(d => d.View == view);
        }
        else
        {
            if (IsSplit && !IsSplitView(view))
                LeaveSplit();
            if (!IsSplitView(view) && PageOf(view) is { } page)
                _tabs.SelectedTab = page;
            host = this;
        }
        LastAttentionResult = WindowAttention.BringToFront(host);
    }

    private void UpdateSessionTab(RdpSessionView view)
    {
        if (PageOf(view) is { } page)
        {
            var c = view.Connection;
            page.Text = c.DisplayName + (c.Label.Length > 0 ? $" [{c.Label}]" : "") + "   ";
            page.ToolTipText = $"{RdpFile.FormatAddress(c.Host, c.Port)}\n{view.StateText}";
            page.ImageIndex = (int)view.State;
        }
        UpdateStatus();
    }

    private void UpdateSessionTitles()
    {
        foreach (var v in AllViews)
            UpdateSessionTab(v);
        UpdateFullScreenBarSessions();
    }

    internal void CloseSession(RdpSessionView view)
    {
        if (view.State == SessionState.Connected &&
            MessageBox.Show(this, $"Disconnettere «{view.Connection.DisplayName}» e chiudere la scheda?", "Chiudi sessione",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;

        if (IsSplitView(view))
            LeaveSplit();
        EndHistory(view, "Sessione chiusa in RdpManager");
        if (view.IsDetached)
        {
            if (_detached.FirstOrDefault(d => d.View == view) is { } form)
            {
                _detached.Remove(form);
                form.ReleaseView();
                form.Close();
            }
        }
        else if (view.Parent is TabPage page)
        {
            int index = _tabs.TabPages.IndexOf(page);
            // Prima la vista esce dalla scheda: eliminare la scheda eliminerebbe subito anche il controllo RDP, ancora connesso.
            page.Controls.Remove(view);
            _tabs.TabPages.Remove(page);
            page.Dispose();
            if (_tabs.TabCount > 0)
                _tabs.SelectedIndex = Math.Min(index, _tabs.TabCount - 1);
        }
        else
        {
            view.Parent?.Controls.Remove(view);
        }
        // Il controllo RDP si elimina solo a disconnessione avvenuta (o scaduta l'attesa), mai dentro il suo stesso evento.
        view.CloseGracefully(TimeSpan.FromSeconds(3));
        ShowHintIfEmpty();
        UpdateStatus();
        UpdateTreeStates();
        UpdateFullScreenBarSessions();
    }

    internal void ToggleDetach(RdpSessionView view)
    {
        if (view.IsDetached)
        {
            if (_detached.FirstOrDefault(d => d.View == view) is { } detachedForm)
                ReattachFromForm(detachedForm, closeForm: true);
            else
                view.SetDetached(false);
            return;
        }
        if (IsSplitView(view))
            LeaveSplit();
        if (view.Parent is not TabPage page)
            return;
        page.Controls.Remove(view);
        _tabs.TabPages.Remove(page);
        page.Dispose();
        ShowHintIfEmpty();

        view.SetDetached(true);
        view.ToolbarVisible = true;
        var form = new DetachedSessionForm(view, Icon);
        ThemeManager.Apply(form);
        form.FormClosing += (_, e) =>
        {
            // Chiudere la finestra separata riporta la sessione in una scheda (non la disconnette).
            if (_detached.Contains(form) && e.CloseReason != CloseReason.ApplicationExitCall)
                ReattachFromForm(form, closeForm: false);
        };
        _detached.Add(form);
        form.ShowOn(Screens.Of(this));
        UpdateStatus();
    }

    private void ReattachFromForm(DetachedSessionForm form, bool closeForm)
    {
        _detached.Remove(form);
        form.ReleaseView();
        form.View.SetDetached(false);
        AddTab(form.View);
        if (closeForm)
            form.Close();
        Activate();
    }

    internal void CycleTab(int delta)
    {
        if (_tabs.TabCount < 2)
            return;
        if (IsSplit)
            LeaveSplit();
        _tabs.SelectedIndex = (_tabs.SelectedIndex + delta + _tabs.TabCount) % _tabs.TabCount;
    }

    private void ShowHintIfEmpty()
    {
        bool empty = _tabs.TabCount == 0;
        _tabs.Visible = !empty;
        _emptyHint.Visible = empty;
    }

    private void LaunchMstsc(RdpConnection c)
    {
        try { MstscLauncher.Launch(_doc.WithResolvedCredentials(c)); }
        catch (Exception ex) { MessageBox.Show(this, "Impossibile avviare mstsc.exe: " + ex.Message, "RdpManager", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    /// <summary>Salva l'immagine della sessione in Immagini\RdpManager e la copia negli appunti.</summary>
    private async Task SaveSnapshotAsync(RdpSessionView view)
    {
        HideFullScreenBarOverlay();
        await Task.Delay(250); // il menu o la barra appena chiusi non devono finire nella foto
        using var bmp = view.CaptureSession();
        if (bmp is null)
        {
            ShowNotice("Foto non riuscita: la sessione non è visibile.");
            return;
        }
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "RdpManager");
        var safe = string.Concat(view.Connection.DisplayName.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        var path = Path.Combine(dir, $"{safe}-{DateTime.Now:yyyyMMdd-HHmmss}.png");
        try
        {
            Directory.CreateDirectory(dir);
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            try { Clipboard.SetImage(bmp); } catch (System.Runtime.InteropServices.ExternalException) { }
            ShowNotice($"Foto salvata in {path} e copiata negli appunti");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException)
        {
            MessageBox.Show(this, "Foto non salvata: " + ex.Message, "RdpManager", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // ---------- riapertura all'avvio ----------

    private void ReopenSessions()
    {
        if (_locked)
        {
            _reopenAfterUnlock = true; // dopo lo sblocco
            return;
        }
        bool afterUpdate = _doc.Settings.ReopenOnceAfterUpdate;
        var ids = _doc.Settings.TakeSessionsToReopen();
        if (afterUpdate)
        {
            SaveConnections(); // il segnale «dopo l'aggiornamento» vale una volta sola
            AppLog.Default?.Info($"Riavvio dopo l'aggiornamento a {AppInfo.VersionText}: riapro {ids.Count} sessioni");
            if (ids.Count > 0)
                ShowNotice($"RdpManager aggiornato alla {AppInfo.VersionText}: riapro le sessioni di prima.");
        }
        foreach (var id in ids)
            if (_doc.Find(id) is { } c)
                OpenSession(c);
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        // Già annullata prima di noi (Validate, finestre possedute): niente effetti, e OnFormClosing riparte da capo.
        if (e.Cancel)
            return;
        // Spegnimento o riavvio di Windows: la chiusura non si annulla mai (si bloccherebbe l'arresto) e non si elimina
        // nulla di ciò che è ancora connesso dentro WM_QUERYENDSESSION: si chiede solo la disconnessione.
        bool windows = e.CloseReason == CloseReason.WindowsShutDown;
        // Una chiusura già in corso (domanda aperta o disconnessione delle sessioni in attesa): un altro clic sulla X,
        // «Esci» dall'area di notifica o una scorciatoia non ne fanno partire una seconda e non toccano il cane da guardia.
        if (!windows && !_sessionsDisconnected && (_shutdownInProgress || _closeQuestionOpen))
        {
            e.Cancel = true;
            _closeCancelledByUs = true;
            return;
        }
        // «Preparo l'aggiornamento…» (copia di riserva in sottofondo): la prima X o «Esci» vuol dire «aggiorna e chiudi».
        // Si aspetta la fine della copia: poi è l'aggiornamento a chiudere la finestra (o a dire perché non può). La seconda
        // esce subito, senza aggiornare: la copia potrebbe non finire mai (disco lentissimo, antivirus).
        bool leavingWithoutUpdate = false;
        if (!windows && _updateFlowBusy && !_closingForUpdate && e.CloseReason == CloseReason.UserClosing)
        {
            if (!_closeAskedWhilePreparing)
            {
                _closeAskedWhilePreparing = true;
                e.Cancel = true;
                _closeCancelledByUs = true;
                ShowNotice(UpdateTexts.ClosesWhenReady);
                return;
            }
            leavingWithoutUpdate = true;
            AppLog.Default?.Warning("Chiusa di nuovo mentre si preparava l'aggiornamento: esco subito, senza aggiornare");
        }
        if (!_sessionsDisconnected)
        {
            if (!leavingWithoutUpdate && HideToTrayInsteadOfClosing(e))
                return;
            var asked = AllViews.ToList();
            int connected = asked.Count(v => v.State == SessionState.Connected);
            // Con «Aggiorna ora» la conferma è già stata chiesta (e le sessioni si riaprono dopo).
            if (connected > 0 && e.CloseReason == CloseReason.UserClosing && !_closingForUpdate)
            {
                _closeQuestionOpen = true;
                DialogResult answer;
                try
                {
                    answer = MessageBox.Show(this, $"Ci sono {connected} sessioni connesse. Disconnetterle e uscire?", "Esci",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                }
                finally { _closeQuestionOpen = false; }
                if (answer != DialogResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
            }
            // Aggiornamento automatico che aspettava la fine delle sessioni: si installa adesso, senza riaprire (non allo
            // spegnimento di Windows, che potrebbe interrompere l'installazione a metà).
            if (!windows && !_installNowRequested && !_updates.InstallOnExit && AutomaticInstallAtExit())
                _automaticAtExit = _quietUpdate = true;
            // «Alla chiusura»: la copia di riserva si prepara prima di armare il cane da guardia, così non viene interrotta a metà.
            if (InstallAtExitWanted && !_installNowRequested && !RunnerStillReady())
                PrepareUpdateRunner();
            // Da qui l'uscita è decisa: niente più sincronizzazioni, VPN o timer, e un cane da guardia su un thread suo
            // fa uscire il programma comunque se la chiusura si blocca (vedi ShutdownWatchdog).
            BeginShutdown(armWatchdog: !windows);
            _closeCommitted = true; // da qui la chiusura non si annulla più (solo noi, per aspettare le sessioni)
            if (windows)
            {
                _sessionsWaitTimer?.Dispose();
                _sessionsWaitTimer = null;
            }
            var views = _closingViews = AllViews.ToList();
            Overview?.Close();
            foreach (var v in views)
                EndHistory(v, "Uscita da RdpManager");
            // Si ricordano le sessioni aperte (nell'ordine delle schede) per riaprirle al prossimo avvio.
            var open = _doc.Settings.ReopenSessionsOnStartup || _closingForUpdate ? views.Select(v => v.Connection.Id).ToList() : [];
            if (_closingForUpdate && open.Count > 0 && !_doc.Settings.ReopenOnceAfterUpdate)
            {
                _doc.Settings.ReopenOnceAfterUpdate = true;
                _doc.Settings.OpenSessions = [];   // forza il salvataggio qui sotto
            }
            if (!open.SequenceEqual(_doc.Settings.OpenSessions))
            {
                _doc.Settings.OpenSessions = open;
                SaveConnections();
            }
            // «Aggiorna ora» e «Alla chiusura»: il programma di aggiornamento parte adesso (aspetta lui l'uscita, fino a
            // 90 secondi), così un'uscita forzata più avanti non lo salta.
            if (_installNowRequested || InstallAtExitWanted)
                StartVerifiedInstaller(relaunch: _installNowRequested);
            // Si chiede la disconnessione a tutte (non blocca). Se qualcuna è ancora connessa la chiusura si annulla e
            // riparte da sola appena sono giù (o allo scadere): eliminare un controllo RDP connesso può restare appeso.
            foreach (var v in views)
                v.DisconnectForShutdown();
            if (e.CloseReason == CloseReason.UserClosing && StillOpen(views) > 0)
            {
                e.Cancel = true;
                _closeCancelledByUs = true;
                // Durante l'attesa niente sessioni nuove né comandi (CancelShutdown riabilita la finestra).
                Enabled = false;
                if (_closingForUpdate)
                    ShowUpdateStep(UpdateAppStep.ClosingSessions);
                WaitForSessionsThenClose(views, ClosingForInstall ? TimeSpan.FromSeconds(8) : TimeSpan.FromSeconds(3));
                return;
            }
            LogSessionsDisconnected(views);
        }
        _closeCommitted = true;
        FinishClosing(keepConnected: windows);
    }

    private bool _shutdownInProgress, _sessionsDisconnected, _closeQuestionOpen;
    // Valgono per la singola chiamata di OnFormClosing (salvati e ripristinati là): le chiusure annidate non si pestano.
    private bool _closeCancelledByUs, _closeCommitted;

    /// <summary>Si chiude per installare un aggiornamento (subito o «Alla chiusura»): più tempo per tutto.</summary>
    private bool ClosingForInstall => _closingForUpdate || _installNowRequested || (InstallAtExitWanted && _updates.Ready is not null);
    private System.Windows.Forms.Timer? _sessionsWaitTimer;
    private List<RdpSessionView> _closingViews = [];

    private static int StillOpen(IReadOnlyList<RdpSessionView> views)
        => views.Count(v => v.State is SessionState.Connected or SessionState.Connecting);

    private static void LogSessionsDisconnected(IReadOnlyList<RdpSessionView> views)
    {
        int left = StillOpen(views);
        AppLog.Default?.Info($"Chiusura: {views.Count - left} sessioni disconnesse" + (left > 0 ? $", {left} ancora aperte (chiuse con il controllo)" : ""));
    }

    /// <summary>Aspetta (con un timer, senza bloccare l'interfaccia) che le sessioni siano giù, al massimo <paramref name="timeout"/>, poi richiama Close().</summary>
    private void WaitForSessionsThenClose(IReadOnlyList<RdpSessionView> views, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        _sessionsWaitTimer?.Dispose();
        var timer = _sessionsWaitTimer = new System.Windows.Forms.Timer { Interval = 50 };
        timer.Tick += (_, _) =>
        {
            if (IsDisposed)
            {
                timer.Dispose();
                return;
            }
            if (StillOpen(views) > 0 && DateTime.UtcNow < until)
                return;
            timer.Stop();
            timer.Dispose();
            if (ReferenceEquals(_sessionsWaitTimer, timer))
                _sessionsWaitTimer = null;
            LogSessionsDisconnected(views);
            _sessionsDisconnected = true;
            if (_closingForUpdate)
            {
                ShowUpdateStep(UpdateAppStep.Closing); // ultimo passo nella striscia, poi lo riprende la finestra del programma di aggiornamento
                _updateBar.Refresh();
            }
            Close();
        };
        timer.Start();
    }

    /// <summary>Ultima parte della chiusura: tutto ciò che resta si ferma e si elimina.</summary>
    private void FinishClosing(bool keepConnected)
    {
        UnregisterSessionHotkeys();
        // Spegnimento di Windows: l'arresto spetta al sistema, niente viene eliminato (eliminare un controllo RDP
        // connesso dentro WM_QUERYENDSESSION è proprio ciò che si bloccava) e, se l'arresto viene annullato da un'altra app, la finestra è intatta.
        if (keepConnected)
            return;
        foreach (var form in _detached.ToList())
        {
            _detached.Remove(form);
            form.ReleaseView();
            form.Close();
        }
        foreach (var v in _closingViews)
            v.Dispose();
    }

    private ShutdownWatchdog? _shutdownWatchdog;
    private CancellationTokenSource _shutdownCts = new();
    private readonly List<System.Windows.Forms.Timer> _timersStoppedForShutdown = [];

    /// <summary>Per le prove: uscita forzata al posto di <c>Environment.Exit</c>.</summary>
    internal Action ForcedExit { get; set; } = ShutdownWatchdog.DefaultExit;

    /// <summary>Per le prove: terminazione di riserva al posto di <c>Process.Kill</c>.</summary>
    internal Action ForcedKill { get; set; } = ShutdownWatchdog.DefaultKill;

    /// <summary>Per le prove: tempo concesso alla chiusura; null = quello di serie (più lungo se si chiude per aggiornare).</summary>
    internal TimeSpan? ShutdownTimeout { get; set; }

    /// <summary>Vero se l'uscita è decisa e in corso (per le prove).</summary>
    internal bool ShutdownInProgress => _shutdownInProgress;

    /// <summary>Per le prove: il segnale di annullamento della chiusura in corso.</summary>
    internal CancellationToken ShutdownToken => _shutdownCts.Token;

    /// <summary>Per le prove: il timer del messaggio in basso e quello delle miniature.</summary>
    internal bool NoticeTimerRunning => _noticeTimer.Enabled;

    internal void ShowNoticeForTests(string text) => ShowNotice(text);

    /// <summary>Per le prove: come WM_ENDSESSION di Windows (<paramref name="ending"/> falso = arresto annullato da un'altra app).</summary>
    internal void EndSessionForTests(bool ending)
    {
        var m = Message.Create(Handle, NativeMethods.WM_ENDSESSION, ending ? (IntPtr)1 : IntPtr.Zero, IntPtr.Zero);
        WndProc(ref m);
    }

    /// <summary>L'uscita è decisa: ferma ciò che va in rete e tutti i timer, e arma l'uscita forzata.</summary>
    private void BeginShutdown(bool armWatchdog = true)
    {
        _shutdownCts.Cancel();
        if (!_shutdownInProgress)
        {
            _shutdownInProgress = true;
            _timersStoppedForShutdown.Clear();
            foreach (var t in new[] { _syncDelay, _syncPoll, _edgeTimer, _reachTimer, _updateTimer, _autoInstallTimer, _idleTimer, _overviewTimer, _thumbTimer, _noticeTimer })
            {
                // Quelli che giravano ripartono se la chiusura viene annullata (la panoramica e la sincronizzazione ritardata si riarmano da sole).
                if (t.Enabled && !ReferenceEquals(t, _overviewTimer) && !ReferenceEquals(t, _syncDelay))
                    _timersStoppedForShutdown.Add(t);
                t.Stop();
            }
        }
        _shutdownWatchdog?.Stop();
        _shutdownWatchdog = null;
        // Con lo spegnimento di Windows l'arresto lo governa il sistema: niente uscita forzata a metà della sua attesa.
        if (!armWatchdog)
            return;
        var timeout = ShutdownTimeout ?? (ClosingForInstall ? ShutdownWatchdog.DefaultTimeout + TimeSpan.FromSeconds(12) : ShutdownWatchdog.DefaultTimeout);
        _shutdownWatchdog = ShutdownWatchdog.Start(timeout, ForcedExit, ForcedKill, msg => AppLog.Default?.Warning(msg));
    }

    /// <summary>La chiusura è stata annullata (da un altro gestore o dalla domanda): tutto riparte come prima.</summary>
    private void CancelShutdown()
    {
        _shutdownWatchdog?.Stop();
        _shutdownWatchdog = null;
        _sessionsWaitTimer?.Dispose();
        _sessionsWaitTimer = null;
        _sessionsDisconnected = false;
        // Ciò che aveva deciso l'uscita non vale più, anche se l'annullamento arriva tardi.
        _exitRequested = false;
        _installNowRequested = _closingForUpdate = false;
        _quietUpdate = _reopenHidden = _automaticAtExit = false;
        if (!IsDisposed)
            Enabled = true;
        // Chiusura per aggiornare annullata: la striscia non resta su «Chiudo le sessioni…», torna l'offerta.
        if (!IsDisposed && IsHandleCreated && _updateBar.State == UpdateBarState.Working && !_updateFlowBusy)
            BeginInvoke(() => ShowUpdateOffer(userAsked: true));
        if (!_shutdownInProgress)
            return;
        _shutdownInProgress = false;
        foreach (var v in _closingViews)
            v.CancelShutdown();
        _closingViews = [];
        _shutdownCts.Dispose();
        _shutdownCts = new CancellationTokenSource();
        foreach (var t in _timersStoppedForShutdown)
            t.Start();
        _timersStoppedForShutdown.Clear();
    }

    /// <summary>Per le prove: la stessa strada di una chiusura vera, con gli argomenti scelti da chi prova.</summary>
    internal void RaiseClosingForTests(FormClosingEventArgs e) => OnFormClosing(e);

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        var savedByUs = _closeCancelledByUs;
        var savedCommitted = _closeCommitted;
        _closeCancelledByUs = _closeCommitted = false;
        bool byUs, committed;
        try
        {
            base.OnFormClosing(e);
            byUs = _closeCancelledByUs;
            committed = _closeCommitted;
        }
        finally
        {
            _closeCancelledByUs = savedByUs;
            _closeCommitted = savedCommitted;
        }
        if (committed)
        {
            // Dopo il punto di non ritorno nessun altro gestore può annullare: si annulla solo se l'abbiamo deciso noi (attesa delle sessioni).
            e.Cancel = byUs;
            return;
        }
        // Annullata da noi per ignorare una chiusura annidata: la chiusura vera continua.
        // Annullata da altri (domanda, un altro gestore): si riparte da capo la prossima volta.
        if (e.Cancel && !byUs)
            CancelShutdown();
    }

    // ---------- scorciatoie e hook di tastiera ----------

    internal enum ShortcutRoute { Handled, ToRemote, Normal }

    /// <summary>Decide chi gestisce una combinazione di tasti diretta alla finestra <paramref name="target"/>.</summary>
    internal ShortcutRoute RouteShortcut(Keys keyData, IntPtr target)
    {
        switch (keyData)
        {
            case Keys.Control | Keys.Tab:
                CycleTab(1);
                return ShortcutRoute.Handled;
            case Keys.Control | Keys.Shift | Keys.Tab:
                CycleTab(-1);
                return ShortcutRoute.Handled;
        }
        // Le scorciatoie configurabili valgono ovunque (senza hook, es. se Windows non lo concede).
        if (_shortcuts.TryGetAction(keyData, out var action))
        {
            ExecuteShortcut(action);
            return ShortcutRoute.Handled;
        }
        // Con il fuoco dentro una sessione remota le altre combinazioni (Ctrl+N, F5, …) vanno al PC remoto.
        return Control.FromChildHandle(target) is RdpClientHost ? ShortcutRoute.ToRemote : ShortcutRoute.Normal;
    }

    /// <summary>
    /// Filtro dei tasti premuti nei controlli di questa finestra, prima della gestione normale di WinForms
    /// (scorciatoie dei menu comprese): Ctrl+Tab e le scorciatoie configurabili si eseguono qui; con il fuoco
    /// nella sessione remota le altre combinazioni vanno dritte al controllo RDP, senza far scattare i menu.
    /// </summary>
    private sealed class ShortcutFilter(MainForm form) : IMessageFilter
    {
        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg is not (NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN) || form.IsDisposed)
                return false;
            if (Control.FromChildHandle(m.HWnd)?.FindForm() != form)
                return false;
            var keyData = (Keys)(int)m.WParam & Keys.KeyCode | Control.ModifierKeys;
            switch (form.RouteShortcut(keyData, m.HWnd))
            {
                case ShortcutRoute.Handled:
                    return true;
                case ShortcutRoute.ToRemote:
                    var msg = new NativeMethods.MSG { hwnd = m.HWnd, message = m.Msg, wParam = m.WParam, lParam = m.LParam };
                    NativeMethods.TranslateMessage(ref msg);
                    NativeMethods.DispatchMessage(ref msg);
                    return true;
                default:
                    return false;
            }
        }
    }

    private ShortcutFilter? _shortcutFilter;

    private void InstallShortcutFilter()
    {
        _shortcutFilter = new ShortcutFilter(this);
        Application.AddMessageFilter(_shortcutFilter);
        FormClosed += (_, _) => Application.RemoveMessageFilter(_shortcutFilter);
        Disposed += (_, _) => Application.RemoveMessageFilter(_shortcutFilter);
    }

    /// <summary>Quante scorciatoie sono state eseguite (da tastiera o dai menu), per le prove automatiche.</summary>
    internal int ShortcutsExecuted { get; private set; }

    internal void ExecuteShortcut(ShortcutAction action)
    {
        if (_locked)
            return;
        ShortcutsExecuted++;
        if (action != ShortcutAction.Overview)
            Overview?.Close();
        switch (action)
        {
            case ShortcutAction.ToggleFullScreen:
                ToggleFullScreen();
                return;
            case ShortcutAction.ToggleSidebar:
                ToggleSidebar();
                return;
            case ShortcutAction.Overview:
                ToggleOverview();
                return;
            case ShortcutAction.QuickSearch:
                ShowQuickSearch();
                return;
            case ShortcutAction.ToggleSplitView:
                ToggleSplitView();
                return;
            case ShortcutAction.Lock:
                LockApp();
                return;
            case ShortcutAction.NextSession or ShortcutAction.PreviousSession when IsSplit:
                // Nella vista affiancata si passa da una metà all'altra.
                var other = CurrentView == _splitLeft ? _splitRight : _splitLeft;
                if (other is not null)
                    BeginInvoke(other.FocusSession);
                return;
        }
        var views = TabViews;
        var connected = views.Select(v => v.State == SessionState.Connected).ToList();
        int current = _tabs.SelectedIndex;
        if (SessionCycler.Target(action, connected, current) is int target)
        {
            SelectView(views[target]);
            if (_fullScreen)
                FlashFullScreenBar();
        }
        else if (_fullScreen)
        {
            FlashFullScreenBar(); // nessuna sessione connessa dove andare: la barra mostra perché
        }
    }

    // ---------- scorciatoie dentro la sessione (RegisterHotKey, nessun hook di tastiera) ----------

    /// <summary>Id delle scorciatoie registrate con RegisterHotKey: 0x100 + valore dell'azione.</summary>
    private const int SessionHotkeyBase = 0x100;
    private readonly List<int> _sessionHotkeys = [];
    private bool _sessionHotkeysSuspended;

    /// <summary>Vero se le scorciatoie delle sessioni sono registrate (app in primo piano).</summary>
    internal bool SessionHotkeysRegistered => _sessionHotkeys.Count > 0;

    /// <summary>
    /// Registra le scorciatoie configurabili con RegisterHotKey mentre l'app è in primo piano: così funzionano anche
    /// con il fuoco nella sessione remota (il controllo RDP ha KeyboardHookMode = 0), senza un hook di tastiera
    /// (WH_KEYBOARD_LL, tolto nella 1.3 perché alcuni antivirus lo segnalano). Si tolgono appena l'app perde il
    /// primo piano.
    /// </summary>
    private void RegisterSessionHotkeys()
    {
        UnregisterSessionHotkeys();
        if (_sessionHotkeysSuspended || !IsHandleCreated || IsDisposed)
            return;
        var failed = new List<string>();
        foreach (var (action, combo) in _shortcuts.All)
        {
            if (combo.IsEmpty)
                continue;
            var (mods, vk) = GlobalHotkey.ToNative(combo);
            int id = SessionHotkeyBase + (int)action;
            if (NativeMethods.RegisterHotKey(Handle, id, mods, vk))
                _sessionHotkeys.Add(id);
            else
                failed.Add(combo.ToString());
        }
        RegisterWorkspaceHotkeys(failed);
        if (failed.Count > 0 && !_hotkeyConflictShown)
        {
            _hotkeyConflictShown = true;
            ShowNotice("Scorciatoie già usate da un altro programma: " + string.Join(", ", failed.Distinct()));
        }
    }

    private bool _hotkeyConflictShown;

    private void UnregisterSessionHotkeys()
    {
        if (IsHandleCreated)
            foreach (var id in _sessionHotkeys)
                NativeMethods.UnregisterHotKey(Handle, id);
        _sessionHotkeys.Clear();
    }

    protected override void WndProc(ref Message m)
    {
        // Le scorciatoie registrate esistono solo mentre l'app è in primo piano.
        if (m.Msg == NativeMethods.WM_ACTIVATEAPP)
        {
            if (m.WParam != IntPtr.Zero)
                RegisterSessionHotkeys();
            else
                UnregisterSessionHotkeys();
        }
        // Arresto di Windows annullato (da un'altra app): OnFormClosing non viene richiamato, quindi si ripristina qui.
        if (m.Msg == NativeMethods.WM_ENDSESSION && m.WParam == IntPtr.Zero)
            CancelShutdown();
        if (m.Msg == NativeMethods.WM_HOTKEY)
        {
            int id = (int)m.WParam;
            // Scorciatoia globale (RegisterHotKey): riporta l'app in primo piano da qualunque programma.
            if (id == HotkeyId)
            {
                RestoreFromTray();
                return;
            }
            if (HandleWorkspaceHotkey(id))
                return;
            if (id >= SessionHotkeyBase && Enum.IsDefined((ShortcutAction)(id - SessionHotkeyBase)))
            {
                // Con un dialogo aperto la finestra principale è disabilitata: niente cambi di sessione alle sue spalle.
                if (NativeMethods.IsWindowEnabled(Handle))
                    ExecuteShortcut((ShortcutAction)(id - SessionHotkeyBase));
                return;
            }
        }
        base.WndProc(ref m);
    }

    // ---------- schermo intero dell'app ----------

    internal bool IsFullScreen => _fullScreen;

    /// <summary>
    /// Schermo intero dell'app: la finestra principale diventa senza bordi e copre il monitor scelto
    /// (tutti i monitor se la sessione corrente lo chiede). Le schede restano, senza intestazioni. In alto non
    /// c'è niente (dalla 1.5): sessioni, connessioni e comandi stanno nella barra a schermo intero, a sinistra,
    /// a destra o in basso, fissa, a comparsa o nascosta come scelto nelle impostazioni.
    /// </summary>
    internal void ToggleFullScreen()
    {
        if (_fullScreen)
            LeaveFullScreen();
        else if (CurrentView is { MultimonActive: true, State: SessionState.Connected } multi)
            multi.EnterControlFullScreen(); // connessione su più schermi: schermo intero vero, un monitor remoto per schermo
        else
            EnterFullScreen();
    }

    private void EnterFullScreen()
    {
        if (_fullScreen)
            return;
        _savedBorder = FormBorderStyle;
        _savedState = WindowState;
        _savedBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        var display = _tabs.DisplayRectangle;
        _tabInsets = new Padding(display.Left, display.Top, _tabs.Width - display.Right, _tabs.Height - display.Bottom);

        _fullScreen = true;
        _fsBarHiddenByUser = false;
        _fsBarRevealed = false;
        _fsEdgeSince = null;
        SuspendLayout();
        _menu.Visible = false;
        _statusStrip.Visible = false;
        _updateBar.Suppressed = true; // a schermo intero la striscia non sposta le sessioni: ricompare all'uscita
        foreach (var v in AllViews.Where(v => !v.IsDetached))
            v.ToolbarVisible = false;
        WindowState = FormWindowState.Normal;
        FormBorderStyle = FormBorderStyle.None;
        UpdateFullScreenBounds();
        ApplySidebarLayout();
        ResumeLayout(true);
        LayoutOverlays();
        SettleAfterModeChange();
        _fullScreenItem.Checked = true;
        Activate();
        FlashFullScreenBar();
        if (CurrentView is { } cv)
            BeginInvoke(cv.FocusSession);
    }

    private void LeaveFullScreen()
    {
        if (!_fullScreen)
            return;
        _fullScreen = false;
        SuspendLayout();
        _fsBarRevealed = false;
        _fsBar.Visible = false;
        _thumbTimer.Stop();
        _content.Dock = DockStyle.Fill;
        _tabs.Dock = DockStyle.Fill;
        FormBorderStyle = _savedBorder;
        var restored = MonitorLayout.EnsureVisible(_savedBounds, Screens.All(), _doc.Settings.PreferredMonitor);
        Bounds = restored;
        WindowState = _savedState == FormWindowState.Minimized ? FormWindowState.Normal : _savedState;
        if (WindowState == FormWindowState.Normal && Bounds != restored)
            Bounds = restored; // con DPI diverso fra i monitor Windows può riscalare la misura passando di schermo
        _menu.Visible = true;
        _statusStrip.Visible = true;
        _updateBar.Suppressed = false;
        foreach (var v in AllViews)
            v.ToolbarVisible = true;
        ApplySidebarLayout();
        ResumeLayout(true);
        LayoutOverlays();
        SettleAfterModeChange();
        _fullScreenItem.Checked = false;
    }

    /// <summary>
    /// Dopo l'entrata o l'uscita dallo schermo intero: con DPI alto (e monitor a scale diverse) Windows può riscalare
    /// la finestra mentre cambia bordo e posizione e lasciare l'immagine vecchia (barra laterale doppia, intestazioni
    /// in alto). Rimette la misura giusta, ricalcola tutto e ridisegna da capo.
    /// </summary>
    private void SettleAfterModeChange()
    {
        if (IsDisposed || !IsHandleCreated)
            return;
        if (_fullScreen)
            UpdateFullScreenBounds();
        PerformLayout();
        LayoutOverlays();
        Invalidate(true);
        Update();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        if (_fullScreen && !IsDisposed && IsHandleCreated)
            BeginInvoke(SettleAfterModeChange);
    }

    /// <summary>
    /// Monitor dello schermo intero del programma: quello scelto (o lo schermo scelto dalla connessione). Le sessioni su più
    /// schermi vanno a schermo intero vero nel controllo RDP (<see cref="NativeMultiScreen"/>); l'insieme degli schermi
    /// qui resta solo come ripiego quando il controllo non accetta più schermi.
    /// </summary>
    internal Rectangle FullScreenTarget() =>
        Screens.FullScreenBounds(Screens.All(), CurrentView?.Connection, _doc.Settings.PreferredMonitor);

    private void UpdateFullScreenBounds()
    {
        if (!_fullScreen)
            return;
        var target = FullScreenTarget();
        if (Bounds != target)
            Bounds = target;
    }

    /// <summary>
    /// Posizione degli elementi: a schermo intero sessione e barra secondo <see cref="FullScreenBarLayout"/> (con la
    /// barra fissa la sessione prende solo lo spazio che resta), schede senza intestazioni; in finestra la barra
    /// laterale a comparsa sopra le sessioni.
    /// </summary>
    private void LayoutOverlays()
    {
        if (_fullScreen)
        {
            bool shown = FullScreenBarShown;
            var r = FullScreenBarLayout.Compute(_root.ClientRectangle, _doc.Settings.Bar, shown);
            if (_content.Dock != DockStyle.None)
                _content.Dock = DockStyle.None;
            if (_content.Bounds != r.Session)
                _content.Bounds = r.Session;
            if (shown)
            {
                _fsBar.Bounds = r.Bar;
                _fsBar.BringToFront();
            }
            if (_fsBar.Visible != shown)
                _fsBar.Visible = shown;
            // Le intestazioni delle schede finiscono fuori dall'area visibile: resta solo la sessione.
            // Le misure delle intestazioni si rileggono ogni volta: con DPI alto o linguette larghe su più righe
            // cambiano quando la finestra cambia misura, e un valore vecchio lascerebbe le schede visibili in alto.
            _tabs.Dock = DockStyle.None;
            for (int pass = 0; pass < 3; pass++)
            {
                var want = new Rectangle(-_tabInsets.Left, -_tabInsets.Top,
                    _content.Width + _tabInsets.Horizontal, _content.Height + _tabInsets.Vertical);
                if (_tabs.Bounds != want)
                    _tabs.Bounds = want;
                var display = _tabs.DisplayRectangle;
                var insets = new Padding(display.Left, display.Top, _tabs.Width - display.Right, _tabs.Height - display.Bottom);
                if (insets == _tabInsets)
                    break;
                _tabInsets = insets;
            }
            UpdateFullScreenHandle();
            return;
        }
        UpdateFullScreenHandle();
        if (_tabs.Dock != DockStyle.Fill)
            _tabs.Dock = DockStyle.Fill;
        if (_doc.Settings.SidebarMode == SidebarMode.AutoHide && _sidebarRevealed)
        {
            _sidebar.Bounds = new Rectangle(_edge.Visible ? _edge.Width : 0, 0, _sidebar.Width, _root.Height);
            _sidebar.BringToFront();
        }
    }

    // ---------- barra a schermo intero ----------

    /// <summary>Vero se a schermo intero la barra si vede (fissa non nascosta a mano, oppure aperta sopra la sessione).</summary>
    internal bool FullScreenBarShown =>
        _fullScreen && (_fsBarRevealed || (_doc.Settings.Bar.Mode == BarMode.Fixed && !_fsBarHiddenByUser));

    internal FullScreenSideBar FullScreenBarControl => _fsBar;

    private List<FullScreenSideBar.SessionItem> BarSessions()
    {
        var views = TabViews;
        var connected = views.Select(v => v.State == SessionState.Connected).ToList();
        int selected = _tabs.SelectedIndex;
        var current = CurrentView;
        return views.Select((v, i) =>
        {
            int number = connected.Take(i + 1).Count(x => x);
            return new FullScreenSideBar.SessionItem(v, connected[i] && number <= 9 ? number : null,
                IsSplit ? v == current : i == selected);
        }).ToList();
    }

    private bool CanTypeQuickText => CurrentView is { State: SessionState.Connected };

    /// <summary>Ricostruisce la barra (sezioni, connessioni, spazi di lavoro…) se si vede.</summary>
    private void RebuildFullScreenBar()
    {
        if (!_fullScreen || !_fsBar.Visible)
            return;
        _fsBar.Rebuild(new FullScreenSideBar.Content(
            _doc.Settings.Bar,
            BarSessions(),
            _doc.InDisplayOrder(_doc.Connections.Where(c => c.IsFavorite)).ToList(),
            _doc.InDisplayOrder(_doc.Connections).ToList(),
            _doc.Workspaces,
            _doc.QuickTexts,
            _shortcuts,
            CanTypeQuickText,
            Screen.AllScreens.Length > 1));
        bool thumbs = _doc.Settings.Bar.SessionStyle == SessionListStyle.Thumbnails
                      && _doc.Settings.Bar.VisibleSections.Contains(BarSection.ConnectedSessions);
        if (thumbs)
        {
            _thumbTimer.Start();
            RefreshBarThumbnails();
        }
        else
        {
            _thumbTimer.Stop();
        }
    }

    /// <summary>Per le prove automatiche: se impostata, riceve le azioni sulla sessione invece di eseguirle.</summary>
    internal Action<SessionBarAction>? SessionActionForTests { get; set; }

    /// <summary>Azioni sulla sessione della barra (le funzioni della 1.1 della barra in alto), sulla sessione attiva.</summary>
    internal void ExecuteSessionAction(SessionBarAction action)
    {
        if (_locked)
            return;
        if (SessionActionForTests is { } test)
        {
            test(action);
            return;
        }
        switch (action)
        {
            case SessionBarAction.SendCtrlAltDel:
                CurrentView?.SendCtrlAltDel();
                break;
            case SessionBarAction.Snapshot when CurrentView is { } v:
                _ = SaveSnapshotAsync(v);
                break;
            case SessionBarAction.NextMonitor:
                MoveToNextMonitor();
                break;
            case SessionBarAction.ExtendScreens:
                NativeMultiScreen(CurrentView);
                break;
            case SessionBarAction.ScreenKeyboard:
                OpenScreenKeyboard();
                break;
            default:
                ExecuteTouchSessionAction(action);
                break;
        }
    }

    /// <summary>Aggiorna solo le sessioni della barra (stato, numeri, scheda scelta).</summary>
    private void UpdateFullScreenBarSessions()
    {
        if (_fullScreen && _fsBar.Visible)
            _fsBar.UpdateSessions(BarSessions(), CanTypeQuickText);
    }

    /// <summary>
    /// Miniature: si fotografa (PrintWindow) solo la sessione visibile, così non si cambia scheda alle spalle
    /// dell'utente; le altre tengono l'ultima immagine di quando erano visibili.
    /// </summary>
    private void RefreshBarThumbnails()
    {
        if (!_fullScreen || !_fsBar.Visible || _locked)
        {
            _thumbTimer.Stop();
            return;
        }
        var visible = IsSplit ? new[] { _splitLeft, _splitRight } : new[] { _tabs.SelectedTab?.Tag as RdpSessionView };
        foreach (var v in visible.OfType<RdpSessionView>().Where(v => v.State == SessionState.Connected))
        {
            using var full = v.CaptureSession();
            if (full is null)
                continue;
            int w = Math.Min(full.Width, 480);
            int h = Math.Max(1, full.Height * w / Math.Max(1, full.Width));
            var small = new Bitmap(w, h);
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                g.DrawImage(full, 0, 0, w, h);
            }
            _fsBar.UpdateThumbnail(v, small);
        }
    }

    /// <summary>Scorciatoia della barra laterale a schermo intero: fissa → la nasconde o la rimostra; altrimenti la apre o la chiude.</summary>
    private void ToggleFullScreenBar()
    {
        if (_doc.Settings.Bar.Mode == BarMode.Fixed && !_fsBarRevealed)
        {
            _fsBarHiddenByUser = !_fsBarHiddenByUser;
            LayoutOverlays();
            RebuildFullScreenBar();
        }
        else if (_fsBarRevealed)
        {
            HideFullScreenBarOverlay();
        }
        else
        {
            RevealFullScreenBar();
            if (_fsBar.SearchBox is { } box)
            {
                if (Form.ActiveForm != this)
                    Activate();
                box.Focus();
            }
            return;
        }
        if (CurrentView is { } v)
            BeginInvoke(v.FocusSession);
    }

    /// <summary>Apre la barra sopra la sessione (a comparsa o nascosta).</summary>
    internal void RevealFullScreenBar()
    {
        if (!_fullScreen || FullScreenBarShown)
            return;
        _fsBarRevealed = true;
        _fsBarAwayTicks = 0;
        LayoutOverlays();
        RebuildFullScreenBar();
    }

    private void HideFullScreenBarOverlay()
    {
        _fsEdgeSince = null;
        if (!_fsBarRevealed)
            return;
        _fsBarRevealed = false;
        _fsBarShownUntil = DateTime.MinValue;
        LayoutOverlays();
    }

    /// <summary>Barra a comparsa: si apre per un attimo, come conferma dopo un cambio di sessione da tastiera.</summary>
    private void FlashFullScreenBar()
    {
        if (!_fullScreen)
            return;
        if (FullScreenBarShown)
        {
            if (_fsBar.Visible && _fsBar.ShownSections.Count == 0)
                RebuildFullScreenBar();
            else
                UpdateFullScreenBarSessions();
        }
        if (_doc.Settings.Bar.Mode != BarMode.AutoReveal || _fsBarRevealed)
        {
            if (FullScreenBarShown && _fsBar.ShownSections.Count == 0)
                RebuildFullScreenBar();
            return;
        }
        RevealFullScreenBar();
        _fsBarShownUntil = DateTime.UtcNow.AddSeconds(1.5);
    }

    /// <summary>
    /// Il mouse sopra il controllo RDP non genera eventi per WinForms: la posizione si controlla a intervalli.
    /// A schermo intero: bordo della barra a comparsa (per il ritardo scelto) → si apre; fuori dalla barra → si
    /// richiude. Il bordo in alto non fa niente. In finestra: fuori dalla barra laterale a comparsa → si richiude.
    /// </summary>
    private void OnEdgeTimer()
    {
        if (IsDisposed || WindowState == FormWindowState.Minimized)
            return;
        // Metà della vista affiancata usata per ultima: il clic dentro il controllo RDP non arriva a WinForms.
        if (_splitLeft is { } l && _splitRight is { } r)
            _splitActive = r.ContainsFocus ? r : l.ContainsFocus ? l : _splitActive;
        var p = Cursor.Position;
        bool active = Form.ActiveForm == this;

        if (_fullScreen)
        {
            var bar = _doc.Settings.Bar;
            if (_fsBarRevealed)
            {
                var area = _fsBar.RectangleToScreen(_fsBar.ClientRectangle);
                area.Inflate(16, 16);
                bool inside = area.Contains(p) || _fsBar.IsSearching || _fsBar.IsResizing || _fsBar.ContainsFocus && Form.ActiveForm == this
                              || DateTime.UtcNow < _fsBarShownUntil;
                _fsBarAwayTicks = inside ? 0 : _fsBarAwayTicks + 1;
                if (_fsBarAwayTicks >= 5)
                    HideFullScreenBarOverlay();
            }
            else if (bar.Mode == BarMode.AutoReveal && !_locked)
            {
                var screen = _root.RectangleToScreen(_root.ClientRectangle);
                if (active && FullScreenBarLayout.IsOnRevealEdge(p, screen, bar.Position))
                {
                    _fsEdgeSince ??= DateTime.UtcNow;
                    if ((DateTime.UtcNow - _fsEdgeSince.Value).TotalMilliseconds >= bar.RevealDelayMs)
                        RevealFullScreenBar();
                }
                else
                {
                    _fsEdgeSince = null;
                }
            }
            return;
        }

        if (_doc.Settings.SidebarMode == SidebarMode.AutoHide && _sidebarRevealed)
        {
            var area = _sidebar.RectangleToScreen(_sidebar.ClientRectangle);
            area.Inflate(12, 0);
            bool menuOpen = _treeMenu.Visible;
            bool inside = area.Contains(p) || menuOpen || _sidebarGrip.IsDragging
                          || (_sidebar.ContainsFocus && _search.Focused && _search.TextLength > 0);
            _sidebarAwayTicks = inside ? 0 : _sidebarAwayTicks + 1;
            if (_sidebarAwayTicks >= 5)
                HideRevealedSidebar();
        }
    }

    // ---------- barra laterale ----------

    internal bool SidebarShown => _sidebar.Visible;

    private void SetSidebarMode(SidebarMode mode)
    {
        _doc.Settings.SidebarMode = mode;
        _sidebarHiddenByUser = false;
        _sidebarRevealed = false;
        SaveConnections();
        ApplySidebarLayout();
    }

    /// <summary>
    /// Trascinando il bordo della barra a schermo intero: nuova larghezza (o altezza, in basso) entro i limiti del Core;
    /// la sessione si adatta subito (con la barra fissa prende lo spazio che resta). Si salva a fine trascinamento.
    /// </summary>
    internal void OnFullScreenBarResize(GripDragEventArgs e)
    {
        var bar = _doc.Settings.Bar;
        var area = _root.ClientRectangle;
        if (e.Phase == GripPhase.Start)
            _barDragStartThickness = Math.Min(bar.Thickness, FullScreenBarLayout.MaxThickness(area, bar.Position));
        int thickness = FullScreenBarLayout.DragThickness(bar.Position, _barDragStartThickness, e.Start, e.Current, area);
        if (thickness != bar.Width)
        {
            bar.Width = thickness;
            LayoutOverlays();
        }
        if (e.Phase == GripPhase.End)
        {
            SaveConnections();
            AppLog.Default?.Info($"Barra a schermo intero: misura {bar.Width} px");
        }
    }

    /// <summary>Barra laterale a comparsa: trascinando il bordo destro si cambia la larghezza, poi si salva.</summary>
    private void OnSidebarResize(GripDragEventArgs e)
    {
        if (e.Phase == GripPhase.Start)
            _sidebarDragStartWidth = _sidebar.Width;
        int width = WindowSidebar.Fit(_sidebarDragStartWidth + e.Current.X - e.Start.X, _root.ClientSize.Width);
        if (width != _sidebar.Width)
        {
            _sidebar.Width = width;
            LayoutOverlays();
        }
        if (e.Phase == GripPhase.End)
            RememberSidebarWidth();
    }

    /// <summary>Salva la larghezza della barra laterale scelta trascinando (splitter della barra fissa o bordo di quella a comparsa).</summary>
    private void RememberSidebarWidth()
    {
        int width = Math.Clamp(_sidebar.Width, WindowSidebar.MinWidth, WindowSidebar.MaxWidth);
        if (_doc.Settings.SidebarWidth == width)
            return;
        _doc.Settings.SidebarWidth = width;
        SaveConnections();
    }

    /// <summary>Larghezza salvata della barra laterale, ridotta se la finestra è stretta (le sessioni tengono almeno 300 px).</summary>
    private int FittedSidebarWidth()
    {
        int available = _root.ClientSize.Width > 0 ? _root.ClientSize.Width : int.MaxValue / 2;
        return WindowSidebar.Fit(_doc.Settings.SidebarWidth, available);
    }

    private void ApplySidebarLayout()
    {
        bool pinned = _doc.Settings.SidebarMode == SidebarMode.Pinned;
        SuspendLayout();
        if (!_fullScreen)
            _sidebar.Width = FittedSidebarWidth();
        _sidebarGrip.Visible = !pinned;
        if (_fullScreen)
        {
            // A schermo intero vale la barra a schermo intero: la barra laterale della finestra si toglie.
            _edge.Visible = false;
            _splitter.Visible = false;
            _sidebar.Visible = false;
            _sidebarRevealed = false;
        }
        else if (pinned)
        {
            _edge.Visible = false;
            _sidebar.Dock = DockStyle.Left;
            _sidebar.Visible = !_sidebarHiddenByUser;
            // Non _sidebar.Visible: prima che la finestra si mostri vale falso e lo splitter resterebbe nascosto.
            _splitter.Visible = !_sidebarHiddenByUser;
            // Ordine nell'elenco dei controlli = ordine di aggancio (vedi BuildLayout).
            _root.Controls.SetChildIndex(_content, 0);
            _root.Controls.SetChildIndex(_splitter, 1);
            _root.Controls.SetChildIndex(_sidebar, 2);
            _root.Controls.SetChildIndex(_edge, 3);
            _sidebar.BorderStyle = BorderStyle.None;
        }
        else
        {
            _splitter.Visible = false;
            _edge.Visible = true;
            _sidebar.Dock = DockStyle.None;
            _sidebar.BorderStyle = BorderStyle.FixedSingle;
            _sidebar.Visible = _sidebarRevealed;
        }
        ResumeLayout();
        LayoutOverlays();
        RebuildFullScreenBar();
        _pinButton.Text = pinned ? "A comparsa" : "Fissa";
        _pinButton.ToolTipText = pinned
            ? "Barra a comparsa: si nasconde e riappare portando il mouse sul bordo sinistro"
            : "Fissa la barra laterale accanto alle sessioni";
        _pinItem.Checked = pinned;
    }

    /// <summary>Ctrl+Alt+B: barra fissa → la nasconde o la rimostra; barra a comparsa → la apre o la chiude.</summary>
    internal void ToggleSidebar()
    {
        if (_fullScreen)
        {
            ToggleFullScreenBar();
            return;
        }
        if (SidebarShown)
        {
            if (_doc.Settings.SidebarMode == SidebarMode.Pinned)
            {
                _sidebarHiddenByUser = true;
                ApplySidebarLayout();
            }
            else
            {
                HideRevealedSidebar();
            }
            if (CurrentView is { } v)
                BeginInvoke(v.FocusSession);
        }
        else
        {
            ShowSidebar(focusSearch: true);
        }
    }

    private void ShowSidebar(bool focusSearch)
    {
        if (_fullScreen)
        {
            RevealFullScreenBar();
            return;
        }
        if (_doc.Settings.SidebarMode == SidebarMode.Pinned)
        {
            _sidebarHiddenByUser = false;
            ApplySidebarLayout();
        }
        else if (!_sidebarRevealed)
        {
            _sidebarRevealed = true;
            _sidebarAwayTicks = 0;
            _sidebar.Visible = true;
            LayoutOverlays();
        }
        if (focusSearch)
        {
            if (Form.ActiveForm != this)
                Activate();
            _tree.Focus();
        }
    }

    private void HideRevealedSidebar()
    {
        if (!_sidebarRevealed)
            return;
        _sidebarRevealed = false;
        _sidebar.Visible = false;
    }

    // ---------- monitor ----------

    private void FillMonitorMenu()
    {
        _monitorMenu.DropDownItems.Clear();
        var all = Screens.All();
        var chosen = MonitorLayout.ChooseScreen(all, _doc.Settings.PreferredMonitor);
        foreach (var s in MonitorLayout.Ordered(all))
        {
            var item = new ToolStripMenuItem(Screens.Describe(s, all)) { Checked = s.DeviceName == chosen?.DeviceName };
            item.Click += (_, _) => SetPreferredMonitor(s);
            _monitorMenu.DropDownItems.Add(item);
        }
    }

    private void SetPreferredMonitor(ScreenInfo screen)
    {
        _doc.Settings.PreferredMonitor = screen.DeviceName;
        SaveConnections();
        if (_fullScreen)
            UpdateFullScreenBounds();
        else
            Screens.MoveForm(this, screen);
    }

    /// <summary>Finestra (o schermo intero) sul monitor successivo; il monitor scelto viene ricordato.</summary>
    private void MoveToNextMonitor()
    {
        var all = Screens.All();
        if (all.Count < 2)
        {
            ShowNotice("C'è un solo monitor.");
            return;
        }
        var current = MonitorLayout.ScreenOf(all, Bounds);
        if (MonitorLayout.NextScreen(all, current) is { } next)
            SetPreferredMonitor(next);
        UpdateFullScreenBarSessions();
    }

    /// <summary>All'avvio la finestra si apre sul monitor scelto (se è collegato).</summary>
    private void PlaceOnPreferredMonitor()
    {
        if (_doc.Settings.PreferredMonitor is null)
            return;
        var all = Screens.All();
        var target = MonitorLayout.ChooseScreen(all, _doc.Settings.PreferredMonitor);
        if (target is not null && MonitorLayout.ScreenOf(all, Bounds)?.DeviceName != target.DeviceName)
            Bounds = MonitorLayout.Center(Size, target.WorkingArea);
    }

    // ---------- accesso per le prove automatiche ----------

    /// <summary>Chiamata su ogni nuova sessione prima della connessione (le prove la usano per impostare opzioni).</summary>
    internal Action<RdpSessionView>? ConfigureNewSession { get; set; }
    internal TabControl Tabs => _tabs;
    internal TreeView Tree => _tree;
    internal TextBox SearchBox => _search;
    internal ConnectionsDocument Document => _doc;
    internal IReadOnlyList<DetachedSessionForm> DetachedForms => _detached;
    internal Control Sidebar => _sidebar;
    internal ResizeGrip SidebarGrip => _sidebarGrip;
    internal Splitter SidebarSplitter => _splitter;

    internal void SetSidebarModeForTests(SidebarMode mode) => SetSidebarMode(mode);

    /// <summary>Come dopo «OK» nelle impostazioni, con solo la barra a schermo intero cambiata.</summary>
    internal void ApplyFullScreenBarForTests(FullScreenBarSettings bar)
    {
        bar.Normalize();
        _doc.Settings.FullScreenBar = bar;
        _fsBarHiddenByUser = false;
        _fsBarRevealed = false;
        ApplySettings();
    }

    internal void HideFullScreenBarOverlayForTests() => HideFullScreenBarOverlay();
    internal void RefreshTreeForTests() => RefreshTree();
    internal void ShowSidebarForTests() => ShowSidebar(focusSearch: false);
}
