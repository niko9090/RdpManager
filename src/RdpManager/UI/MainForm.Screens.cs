using RdpManager.Core;

namespace RdpManager.UI;

// Più schermi (dalla 1.20): pulsante «Schermi» in alto a destra nel menu e nella barra di ogni sessione, finestra del
// programma estesa su tutti gli schermi, scelta rapida degli schermi della connessione.
public sealed partial class MainForm
{
    private readonly ToolStripMenuItem _screensButton = new("Schermi")
    {
        Alignment = ToolStripItemAlignment.Right, Name = "screensButton",
        ToolTipText = "Estendi il programma e la sessione su tutti gli schermi, o scegli quali schermi usa la connessione",
    };
    private ToolStripMenuItem _extendItem = null!;
    private Rectangle? _boundsBeforeExtend;
    private FormWindowState _stateBeforeExtend = FormWindowState.Normal;
    private bool _applyingExtend;

    private void InitScreens()
    {
        _screensButton.Image = ScreensIcon();
        _screensButton.DropDownItems.Add("(caricamento)");
        _screensButton.DropDownOpening += (_, _) => FillScreensMenu(_screensButton.DropDownItems, CurrentView);
        _menu.Items.Add(_screensButton);

        // Anche nel menu Visualizza, accanto alla scelta del monitor.
        _extendItem = new ToolStripMenuItem("&Estendi su tutti gli schermi", null, (_, _) => ToggleExtended()) { ShortcutKeys = Keys.Shift | Keys.F11, Name = "extendMenuItem" };
        if (_monitorMenu.OwnerItem is ToolStripMenuItem view)
        {
            view.DropDownItems.Insert(view.DropDownItems.IndexOf(_monitorMenu), _extendItem);
            view.DropDownOpening += (_, _) => UpdateScreensButton();
        }

        Load += (_, _) => { if (_doc.Settings.ExtendAcrossScreens) ApplyExtension(); };
        Resize += (_, _) => OnResizeWhileExtended();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnScreensChanged;
        FormClosed += (_, _) => Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnScreensChanged;
        UpdateScreensButton();
    }

    /// <summary>La finestra è (davvero) estesa: impostazione attiva e più di uno schermo collegato.</summary>
    internal bool IsExtended => _doc.Settings.ExtendAcrossScreens && Screens.All().Count > 1;

    internal ToolStripMenuItem ScreensButton => _screensButton;

    internal void ToggleExtended() => SetExtended(!_doc.Settings.ExtendAcrossScreens);

    internal void SetExtended(bool on)
    {
        if (on && Screens.All().Count < 2)
        {
            ShowNotice("C'è un solo schermo collegato: collegane un altro per estendere il programma.");
            return;
        }
        _doc.Settings.ExtendAcrossScreens = on;
        SaveConnections();
        ApplyExtension();
        ShowNotice(on
            ? "Programma esteso su tutti gli schermi: la sessione si allarga con la finestra. Per tornare a uno schermo usa di nuovo «Schermi» in alto."
            : "Programma di nuovo su uno schermo.");
    }

    /// <summary>
    /// Mette la finestra come chiede l'impostazione: estesa sull'insieme delle aree di lavoro (a schermo intero su tutti
    /// gli schermi interi), oppure di nuovo com'era prima di estenderla. Le sessioni «adatta alla finestra» seguono la
    /// nuova misura da sole (aggiornamento della risoluzione senza riconnettere).
    /// </summary>
    private void ApplyExtension()
    {
        if (IsDisposed)
            return;
        _applyingExtend = true;
        try
        {
            var all = Screens.All();
            if (_fullScreen)
            {
                UpdateFullScreenBounds();
                SettleAfterModeChange();
            }
            else if (IsExtended && MonitorLayout.ExtendedBounds(all, fullScreen: false) is Rectangle wide)
            {
                if (_boundsBeforeExtend is null)
                {
                    _stateBeforeExtend = WindowState == FormWindowState.Minimized ? FormWindowState.Normal : WindowState;
                    _boundsBeforeExtend = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
                }
                WindowState = FormWindowState.Normal;
                Bounds = wide;
            }
            else if (_boundsBeforeExtend is Rectangle before)
            {
                _boundsBeforeExtend = null;
                Bounds = MonitorLayout.EnsureVisible(before, all, _doc.Settings.PreferredMonitor);
                WindowState = _stateBeforeExtend;
            }
        }
        finally
        {
            _applyingExtend = false;
        }
        UpdateScreensButton();
        UpdateFullScreenBarSessions();
    }

    /// <summary>Ingrandita a mano mentre era estesa: vale la scelta di Windows (uno schermo) e l'estensione si spegne.</summary>
    private void OnResizeWhileExtended()
    {
        if (_applyingExtend || _fullScreen || !_doc.Settings.ExtendAcrossScreens || WindowState != FormWindowState.Maximized)
            return;
        _doc.Settings.ExtendAcrossScreens = false;
        _boundsBeforeExtend = null;
        SaveConnections();
        UpdateScreensButton();
    }

    /// <summary>Schermo collegato o scollegato: con un solo schermo la finestra torna normale, con di nuovo due si riestende.</summary>
    private void OnScreensChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated)
            return;
        try
        {
            BeginInvoke(() =>
            {
                if (_doc.Settings.ExtendAcrossScreens || _boundsBeforeExtend is not null)
                    ApplyExtension();
                else
                    UpdateScreensButton();
            });
        }
        catch (InvalidOperationException) { }
    }

    private void UpdateScreensButton()
    {
        int count = Screens.All().Count;
        bool extended = IsExtended;
        _screensButton.Text = extended ? $"Schermi: estesa su {count}" : count > 1 ? $"Schermi ({count})" : "Schermi";
        _screensButton.Checked = extended;
        if (_extendItem is not null)
        {
            _extendItem.Checked = extended;
            _extendItem.Enabled = count > 1 || _doc.Settings.ExtendAcrossScreens;
        }
    }

    /// <summary>
    /// Il menu «Schermi» (in alto e nella barra della sessione): estendi il programma, poi gli schermi della connessione
    /// della sessione (o di quella scelta nell'elenco), poi lo schermo intero del controllo su più schermi.
    /// </summary>
    internal void FillScreensMenu(ToolStripItemCollection items, RdpSessionView? view)
    {
        items.Clear();
        var all = Screens.All();
        int count = all.Count;
        bool extended = IsExtended;

        var extend = new ToolStripMenuItem(count > 1 ? $"Estendi il programma su tutti gli schermi ({count})" : "Estendi il programma su tutti gli schermi (serve un secondo schermo)")
        {
            Checked = extended, Enabled = count > 1 || _doc.Settings.ExtendAcrossScreens, ShortcutKeyDisplayString = "Maiusc+F11", Name = "extendProgram",
            ToolTipText = "La finestra copre tutti gli schermi e la sessione si allarga con lei, senza riconnettere.",
        };
        extend.Click += (_, _) => ToggleExtended();
        items.Add(extend);

        var target = view?.Connection ?? SelectedConnection;
        if (target is not null)
        {
            items.Add(new ToolStripSeparator());
            items.Add(new ToolStripMenuItem($"Connessione «{target.DisplayName}»") { Enabled = false });
            items.Add(ModeItem(target, view, MonitorMode.Single, "Un solo schermo"));
            items.Add(ModeItem(target, view, MonitorMode.All, "Estendi su tutti gli schermi a schermo intero"));
            var choose = new ToolStripMenuItem("Scegli quali schermi…") { Checked = target.MonitorMode == MonitorMode.Selected, Name = "chooseScreens" };
            choose.Click += (_, _) => EditConnection(target);
            items.Add(choose);
            if (view is not null)
            {
                var native = new ToolStripMenuItem("Schermo intero su più schermi (come mstsc)")
                {
                    Enabled = count > 1, Name = "nativeMultiScreen",
                    ToolTipText = "Il PC remoto vede ogni schermo come un monitor suo (barra delle applicazioni e finestre ingrandite per schermo). Se serve, la sessione si riconnette.",
                };
                native.Click += (_, _) => NativeMultiScreen(view);
                items.Add(native);
            }
        }

        items.Add(new ToolStripSeparator());
        var next = new ToolStripMenuItem("Sposta sul monitor successivo") { Enabled = count > 1 && !extended };
        next.Click += (_, _) => MoveToNextMonitor();
        items.Add(next);
        foreach (var s in MonitorLayout.Ordered(all))
        {
            var item = new ToolStripMenuItem("Schermo intero sul monitor " + Screens.Describe(s, all))
            {
                Checked = !extended && s.DeviceName == MonitorLayout.ChooseScreen(all, _doc.Settings.PreferredMonitor)?.DeviceName,
                Enabled = !extended,
            };
            item.Click += (_, _) => SetPreferredMonitor(s);
            items.Add(item);
        }
    }

    private ToolStripMenuItem ModeItem(RdpConnection target, RdpSessionView? view, MonitorMode mode, string text)
    {
        var item = new ToolStripMenuItem(text) { Checked = target.MonitorMode == mode, Name = mode == MonitorMode.All ? "modeAll" : "modeSingle" };
        item.Click += (_, _) => SetMonitorMode(target, view, mode);
        return item;
    }

    /// <summary>Cambia gli schermi della connessione dal menu: si salva subito, lo schermo intero aperto si adegua.</summary>
    internal void SetMonitorMode(RdpConnection target, RdpSessionView? view, MonitorMode mode)
    {
        if (target.MonitorMode == mode)
            return;
        target.MonitorMode = mode;
        SaveConnections();
        if (_fullScreen)
        {
            UpdateFullScreenBounds();
            SettleAfterModeChange();
        }
        if (view is { State: SessionState.Connected or SessionState.Connecting })
            ShowNotice(mode == MonitorMode.Single
                ? $"«{target.DisplayName}»: un solo schermo."
                : $"«{target.DisplayName}»: tutti gli schermi a schermo intero (F11). Il PC remoto vede gli schermi separati dopo «Riconnetti».");
    }

    /// <summary>
    /// Schermo intero del controllo RDP su più schermi, come fa mstsc: il PC remoto riceve la disposizione vera dei
    /// monitor. Serve una connessione partita con più schermi: se non lo è, la connessione passa a «tutti gli schermi»
    /// e la sessione si riconnette, poi entra nello schermo intero appena l'accesso è riuscito.
    /// </summary>
    internal void NativeMultiScreen(RdpSessionView view)
    {
        if (Screens.All().Count < 2)
        {
            ShowNotice("C'è un solo schermo collegato.");
            return;
        }
        if (view.MultimonActive && view.State == SessionState.Connected)
        {
            view.EnterControlFullScreen();
            return;
        }
        if (view.Connection.MonitorMode == MonitorMode.Single)
        {
            view.Connection.MonitorMode = MonitorMode.All;
            SaveConnections();
        }
        view.ControlFullScreenAfterLogin = true;
        ShowNotice($"«{view.Connection.DisplayName}»: riconnessione su tutti gli schermi…");
        view.Connect();
    }

    /// <summary>Icona del pulsante: due monitor affiancati, disegnati nel colore del testo del tema.</summary>
    private Bitmap ScreensIcon()
    {
        int size = TouchUi.Px(this, 16);
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        float u = size / 16f;
        using var pen = new Pen(UiColors.ComputerScreen, Math.Max(1f, 1.4f * u));
        g.DrawRectangle(pen, 0.8f * u, 3f * u, 6.4f * u, 5f * u);
        g.DrawRectangle(pen, 8.8f * u, 3f * u, 6.4f * u, 5f * u);
        g.DrawLine(pen, 4f * u, 8f * u, 4f * u, 11f * u);
        g.DrawLine(pen, 12f * u, 8f * u, 12f * u, 11f * u);
        g.DrawLine(pen, 2f * u, 11.5f * u, 14f * u, 11.5f * u);
        return bmp;
    }
}
