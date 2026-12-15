using RdpManager.Core;

namespace RdpManager.UI;

/// <summary>Impostazioni dell'app: aspetto, area di notifica, monitor, barre, schermo intero, avvio, cronologia, scorciatoie.</summary>
public sealed class SettingsDialog : TouchForm
{
    private readonly AppSettings _settings;
    private readonly Dictionary<ShortcutAction, ShortcutBox> _boxes = [];
    private readonly ComboBox _monitor = new() { Width = 320, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly RadioButton _pinned = new() { Text = "Fissa", AutoSize = true };
    private readonly RadioButton _autoHide = new() { Text = "A comparsa (bordo sinistro)", AutoSize = true };
    private readonly CheckBox _reopen = new() { Text = "Riapri all'avvio le sessioni lasciate aperte", AutoSize = true };
    private readonly ComboBox _theme = new() { Width = 200, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _touchMode = new() { Width = 320, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _sessionTouch = new() { Width = 420, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Dictionary<TouchGesture, ComboBox> _gestureBoxes = [];
    private readonly CheckBox _tray = new() { Text = "Icona nell'area di notifica con il menu delle connessioni", AutoSize = true };
    private readonly CheckBox _closeToTray = new() { Text = "Chiudendo la finestra, resta attivo nell'area di notifica", AutoSize = true };
    private readonly ShortcutBox _globalHotkey = new() { Width = 200 };
    private readonly CheckBox _history = new() { Text = "Annota inizio, fine e motivo di ogni sessione", AutoSize = true };
    private readonly RadioButton _updAuto = new() { Text = "Automatici: si installano da soli quando non ci sono sessioni aperte", AutoSize = true };
    private readonly RadioButton _updNotify = new() { Text = "Solo avviso nella barra di stato", AutoSize = true };
    private readonly RadioButton _updOff = new() { Text = "Spenti (resta «Aiuto › Controlla aggiornamenti»)", AutoSize = true };
    private readonly CheckBox _verboseLog = new() { Text = "Log dettagliato (anche gli indirizzi dei PC; mai le password)", AutoSize = true };
    private readonly CheckBox _manualOrder = new() { Text = "Ordine delle connessioni scelto trascinandole (altrimenti per nome)", AutoSize = true };
    private readonly Label _pinState = new() { AutoSize = true, Margin = new Padding(3, 7, 10, 3) };
    private readonly NumericUpDown _lockAfter = new() { Minimum = 0, Maximum = 24 * 60, Width = 70 };
    private readonly NumericUpDown _fileParts = new() { Minimum = 1, Maximum = VpnTransferManager.MaxParallel, Width = 70 };
    private readonly TextBox _receivedFolder = new() { Width = 300 };
    private PinHash? _pin;
    private readonly ComboBox _role = new() { Width = 260, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly AppRole _initialRole;
    private readonly ComboBox _barPosition = new() { Width = 200, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _barMode = new() { Width = 260, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly NumericUpDown _barWidth = new() { Minimum = FullScreenBarSettings.MinWidth, Maximum = FullScreenBarSettings.MaxWidth, Increment = 10, Width = 70 };
    private readonly NumericUpDown _barDelay = new() { Minimum = 0, Maximum = FullScreenBarSettings.MaxRevealDelayMs, Increment = 50, Width = 70 };
    private readonly ComboBox _barStyle = new() { Width = 200, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TouchCheckedListBox _barSections = new() { Width = 300, Height = 130, CheckOnClick = true, IntegralHeight = false };
    private readonly List<BarSectionSetting> _sections;
    private readonly IReadOnlyList<ScreenInfo> _screens = Screens.All();

    private static readonly (AppTheme Theme, string Text)[] ThemeChoices =
    [
        (AppTheme.System, "Come Windows"),
        (AppTheme.Light, "Chiaro"),
        (AppTheme.Dark, "Scuro"),
    ];

    public SettingsDialog(AppSettings settings)
    {
        _settings = settings;
        Text = "Impostazioni";
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        Font = SystemFonts.MessageBoxFont ?? Font;

        var general = NewPage();
        var look = NewPage();
        var full = NewPage();
        var touch = NewPage();
        var shortcuts = NewPage();
        var security = NewPage();
        var updates = NewPage();
        var logs = NewPage();

        _theme.Items.AddRange(ThemeChoices.Select(t => (object)t.Text).ToArray());
        _theme.SelectedIndex = Math.Max(0, Array.FindIndex(ThemeChoices, t => t.Theme == settings.Theme));
        look.Controls.Add(Group("Tema dei colori", Flow(Caption("Tema"), _theme),
            Note("«Come Windows» segue la modalità chiara o scura del sistema.")));

        _touchMode.Items.AddRange(["Automatica (se c'è uno schermo touch)", "Sempre attiva", "Spenta"]);
        _touchMode.SelectedIndex = (int)TouchPolicy.Normalize(settings.TouchMode);
        look.Controls.Add(Group("Modalità tocco", _touchMode,
            Note("Righe, schede, menu e pulsanti più grandi; trascinando l'elenco col dito scorre; la X chiude le schede.")));

        _tray.Checked = settings.ShowTrayIcon;
        _closeToTray.Checked = settings.CloseToTray;
        _closeToTray.Enabled = _tray.Checked;
        _tray.CheckedChanged += (_, _) => _closeToTray.Enabled = _tray.Checked;
        _globalHotkey.Combo = GlobalHotkey.FromSettings(settings.GlobalHotkey);
        general.Controls.Add(Group("Area di notifica", _tray, _closeToTray,
            Note("L'icona accanto all'orologio apre il menu delle connessioni. Chiudendo la finestra l'app può restare lì in attesa.")));
        general.Controls.Add(Group("Richiamo rapido dell'app",
            Flow(Caption("Scorciatoia globale"), _globalHotkey),
            Note("Porta RdpManager in primo piano anche da altri programmi. Canc la disattiva.")));

        _monitor.Items.Add("Principale");
        foreach (var s in MonitorLayout.Ordered(_screens))
            _monitor.Items.Add(Screens.Describe(s, _screens));
        var preferred = settings.PreferredMonitor is { } dev
            ? MonitorLayout.Ordered(_screens).FindIndex(s => s.DeviceName.Equals(dev, StringComparison.OrdinalIgnoreCase))
            : -1;
        _monitor.SelectedIndex = preferred + 1;
        full.Controls.Add(Group("Monitor", _monitor,
            Note("Su quale schermo si apre una sessione a schermo intero.")));

        _pinned.Checked = settings.SidebarMode == SidebarMode.Pinned;
        _autoHide.Checked = !_pinned.Checked;
        look.Controls.Add(Group("Barra laterale della finestra", _pinned, _autoHide,
            Note("A schermo intero vale la barra della scheda «Schermo intero».")));

        _manualOrder.Checked = settings.ConnectionOrder == ConnectionOrder.Manual;
        general.Controls.Add(Group("Elenco delle connessioni", _manualOrder));

        _role.Items.AddRange(Enum.GetValues<AppRole>().Select(r => (object)AppRoleStore.Describe(r)).ToArray());
        _initialRole = AppRoleStore.Load();
        _role.SelectedIndex = (int)_initialRole;
        general.Controls.Add(Group("Ruolo di questa installazione", _role,
            Note("Con «Gestore marshmelloVPN» all'avvio si apre la Plancia marshmelloVPN; la finestra con le schede resta raggiungibile. Vale dal prossimo avvio.")));

        _sessionTouch.Items.AddRange(Enum.GetValues<SessionTouchMode>().Select(m => (object)SessionTouchModes.Describe(m)).ToArray());
        _sessionTouch.SelectedIndex = (int)settings.SessionTouch;
        touch.Controls.Add(Group("Dito dentro la sessione remota", _sessionTouch,
            Note("Si cambia anche dalla barra della sessione («Tocco: …»). La modalità «remoto» vale dalla prossima connessione.")));

        var gestures = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Margin = Padding.Empty };
        foreach (var gesture in Enum.GetValues<TouchGesture>())
        {
            var box = new ComboBox { Width = 300, DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(3, 3, 3, 6) };
            box.Items.Add(TouchGestureMap.Describe((TouchActionKind?)null));
            box.Items.AddRange(TouchGestureMap.Choices.Select(k => (object)TouchGestureMap.Describe(k)).ToArray());
            _gestureBoxes[gesture] = box;
            gestures.Controls.Add(new Label { Text = TouchGestureMap.Describe(gesture), AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 3, 12, 6) });
            gestures.Controls.Add(box);
        }
        ShowGestures(settings.GestureMap);
        var resetGestures = new Button { Text = "Ripristina predefiniti", AutoSize = true };
        resetGestures.Click += (_, _) => ShowGestures(TouchGestureMap.Default);
        touch.Controls.Add(Group("Gesti a più dita", gestures, resetGestures,
            Note("Valgono dentro la sessione remota (in modalità «mouse» o col clic destro armato) e, per le schede, anche nella finestra principale su uno schermo touch. Le azioni «scheda» e «barra» riguardano RdpManager, le altre il PC remoto.")));

        // ---------- Schermo intero ----------
        var bar = settings.Bar;
        _barPosition.Items.AddRange(Enum.GetValues<BarPosition>().Select(p => (object)FullScreenBarSettings.Describe(p)).ToArray());
        _barPosition.SelectedIndex = (int)bar.Position;
        _barMode.Items.AddRange(Enum.GetValues<BarMode>().Select(m => (object)FullScreenBarSettings.Describe(m)).ToArray());
        _barMode.SelectedIndex = (int)bar.Mode;
        _barWidth.Value = bar.Thickness;
        _barDelay.Value = Math.Clamp(bar.RevealDelayMs, 0, FullScreenBarSettings.MaxRevealDelayMs);
        _barStyle.Items.AddRange(["Con miniatura", "Compatte (una riga)"]);
        _barStyle.SelectedIndex = bar.SessionStyle == SessionListStyle.Thumbnails ? 0 : 1;
        _barMode.SelectedIndexChanged += (_, _) => _barDelay.Enabled = _barMode.SelectedIndex == (int)BarMode.AutoReveal;
        _barDelay.Enabled = bar.Mode == BarMode.AutoReveal;
        full.Controls.Add(Group("Barra a schermo intero",
            Flow(Caption("Posizione"), _barPosition),
            Flow(Caption("Modalità"), _barMode),
            Flow(Caption("Larghezza"), _barWidth, Caption("pixel (in basso: altezza)")),
            Note("Si cambia anche trascinando il bordo della barra."),
            Flow(Caption("Ritardo di comparsa"), _barDelay, Caption("millisecondi sul bordo")),
            Note("In alto non c'è niente: la parte alta dello schermo resta della sessione. Con la barra fissa la sessione si restringe e non viene coperta; a comparsa o nascosta la barra si apre sopra la sessione (anche con la scorciatoia della barra laterale).")));

        _sections = bar.Sections.Select(s => new BarSectionSetting(s.Kind, s.Visible)).ToList();
        FillSections(0);
        _barSections.ItemCheck += (_, e) => _sections[e.Index].Visible = e.NewValue == CheckState.Checked;
        var up = new Button { Text = "Su", AutoSize = true };
        var down = new Button { Text = "Giù", AutoSize = true };
        up.Click += (_, _) => MoveSection(-1);
        down.Click += (_, _) => MoveSection(+1);
        var sectionButtons = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Margin = Padding.Empty };
        sectionButtons.Controls.AddRange([up, down]);
        full.Controls.Add(Group("Sezioni della barra",
            Note("Spunta quelle da mostrare; l'ordine è quello dell'elenco (Su e Giù lo cambiano)."),
            Flow(_barSections, sectionButtons),
            Flow(Caption("Sessioni connesse"), _barStyle),
            Note("I pulsanti rapidi sono le stesse azioni delle scorciatoie. Sezioni vuote (nessun preferito, spazio di lavoro o testo rapido) non si mostrano.")));

        // ---------- Avvio e aggiornamenti ----------
        _reopen.Checked = settings.ReopenSessionsOnStartup;
        general.Controls.Add(Group("Avvio", _reopen,
            Note("Le sessioni aperte alla chiusura si riaprono da sole.")));
        _fileParts.Value = Math.Clamp(settings.FileTransferParts, 1, VpnTransferManager.MaxParallel);
        _receivedFolder.Text = settings.ReceivedFilesFolder ?? "";
        _receivedFolder.PlaceholderText = VpnFileModel.DownloadsFolder();
        var browseReceived = new Button { Text = "Sfoglia…", AutoSize = true };
        browseReceived.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog
            {
                Description = "Dove salvare i file che arrivano dagli altri PC",
                UseDescriptionForTitle = true,
                SelectedPath = _receivedFolder.Text.Trim().Length > 0 ? _receivedFolder.Text.Trim() : _receivedFolder.PlaceholderText,
            };
            if (dlg.ShowDialog(this) == DialogResult.OK)
                _receivedFolder.Text = dlg.SelectedPath;
        };
        general.Controls.Add(Group("File fra i PC", Flow(Caption("Pezzi alla volta"), _fileParts),
            Note("Quanti pezzi di un file si mandano o si scaricano insieme (da 1 a 8). Di più va più veloce sulle reti buone; 1 o 2 se la rete è lenta o condivisa."),
            Flow(Caption("Cartella dei file in arrivo"), _receivedFolder, browseReceived),
            Note("I file che arrivano dagli altri PC si salvano qui da soli, senza domande; alla fine compare solo un avviso. Vuota = la cartella dei download. Se c'è già un file con lo stesso nome, quello nuovo diventa «nome (1)».")));
        _updAuto.Checked = settings.UpdateMode == UpdateMode.AutomaticWithConfirmation;
        _updNotify.Checked = settings.UpdateMode == UpdateMode.NotifyOnly;
        _updOff.Checked = settings.UpdateMode == UpdateMode.Off;
        updates.Controls.Add(Group("Controllo degli aggiornamenti", _updAuto, _updNotify, _updOff,
            Note("Controllo all'avvio e ogni 24 ore. L'installer si usa solo se il suo SHA256 coincide con SHA256SUMS.txt della release; l'installazione chiede sempre conferma. La versione portatile apre la pagina della release.")));
        _history.Checked = settings.HistoryEnabled;
        _verboseLog.Checked = settings.VerboseLog;
        var openLogs = new Button { Text = "Apri la cartella dei log", AutoSize = true };
        openLogs.Click += (_, _) => OpenFolder(AppLog.Default?.Directory ?? AppLog.DefaultDirectory);
        _pin = settings.LockPin;
        _lockAfter.Value = Math.Clamp(settings.LockAfterMinutes, 0, 24 * 60);
        var setPin = new Button { Text = "Imposta PIN…", AutoSize = true };
        var removePin = new Button { Text = "Togli PIN", AutoSize = true };
        void ShowPinState()
        {
            _pinState.Text = _pin is { IsValid: true } ? "PIN impostato" : "Nessun PIN: il blocco è spento";
            removePin.Enabled = _pin is not null;
        }
        setPin.Click += (_, _) =>
        {
            using var dlg = new PinSetDialog();
            if (dlg.ShowDialog(this) == DialogResult.OK && dlg.Result is { } hash)
                _pin = hash;
            ShowPinState();
        };
        removePin.Click += (_, _) => { _pin = null; ShowPinState(); };
        ShowPinState();
        security.Controls.Add(Group("Blocco con PIN", Flow(_pinState, setPin, removePin),
            Flow(new Label { Text = "Blocca dopo", AutoSize = true, Margin = new Padding(3, 7, 6, 3) }, _lockAfter,
                new Label { Text = "minuti di inattività (0 = solo a mano)", AutoSize = true, Margin = new Padding(6, 7, 3, 3) }),
            Note("Si salva solo un'impronta del PIN (PBKDF2). Da bloccata RdpManager nasconde le sessioni, tiene le password cifrate e non apre sessioni nuove. Se dimentichi il PIN le connessioni restano, le password vanno reinserite.")));
        logs.Controls.Add(Group("Cronologia e log", _history, _verboseLog,
            Note(@"Log a rotazione in %LOCALAPPDATA%\RdpManager\logs (5 file da 1 MB)."), openLogs));

        // ---------- Scorciatoie ----------
        var keys = new TableLayoutPanel { ColumnCount = 2, AutoSize = true };
        var map = settings.GetShortcuts();
        foreach (var action in Enum.GetValues<ShortcutAction>())
        {
            var box = new ShortcutBox { Combo = map[action], Width = 170 };
            _boxes[action] = box;
            keys.Controls.Add(new Label { Text = ShortcutMap.Describe(action), AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 6, 12, 3) });
            keys.Controls.Add(box);
        }
        var defaults = new Button { Text = "Predefinite", AutoSize = true };
        defaults.Click += (_, _) =>
        {
            foreach (var (action, box) in _boxes)
                box.Combo = ShortcutMap.Defaults[action];
        };
        shortcuts.Controls.Add(Group("Combinazioni di tasti", keys,
            Note("Valgono anche dentro la sessione remota. Clic su una casella e premi la combinazione (con Ctrl o Alt); Canc la disattiva."),
            Note("Funzionano con RegisterHotKey solo mentre RdpManager è in primo piano: nessun hook di tastiera (dalla 1.3). Se un altro programma usa già una combinazione, la barra di stato lo dice."),
            defaults));

        _pageList =
        [
            new("Generale", "Avvio, elenco delle connessioni e area di notifica", general),
            new("Aspetto", "Tema, tocco e barra laterale", look),
            new("Schermo intero", "Monitor e barra delle sessioni", full),
            new("Tocco e gesti", "Il dito dentro le sessioni remote", touch),
            new("Scorciatoie", "Combinazioni di tasti", shortcuts),
            new("Sicurezza", "Blocco dell'app con il PIN", security),
            new("Aggiornamenti", "Come si aggiorna RdpManager", updates),
            new("Cronologia e log", "Registri delle sessioni e dell'app", logs),
        ];

        var host = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        foreach (var page in _pageList)
        {
            page.Panel.Visible = false;
            host.Controls.Add(page.Panel);
        }
        _host = host;
        _title.Font = UiMetrics.Title(Font);
        _subtitle.ForeColor = SystemColors.GrayText;
        var header = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Top, Padding = UiMetrics.PageHeader };
        header.Controls.AddRange([_title, _subtitle]);
        _header = header;
        var right = new Panel { Dock = DockStyle.Fill };
        right.Controls.Add(host);
        right.Controls.Add(header);

        _nav.Dock = DockStyle.Left;
        _nav.DrawMode = DrawMode.OwnerDrawFixed;
        _nav.IntegralHeight = false;
        _nav.BorderStyle = BorderStyle.None;
        _nav.ItemHeight = Math.Max(_nav.ItemHeight, _nav.Font.Height * 2);
        _nav.Width = 190;
        _nav.Items.AddRange(_pageList.Select(p => (object)p.Title).ToArray());
        _nav.DrawItem += DrawNavItem;
        _nav.SelectedIndexChanged += (_, _) => ShowPage(_nav.SelectedIndex);

        var ok = new Button { Text = "Salva", DialogResult = DialogResult.OK, AutoSize = true, MinimumSize = new Size(UiMetrics.DialogButtonWidth, 0) };
        var cancel = new Button { Text = "Annulla", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(UiMetrics.DialogButtonWidth, 0) };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Bottom, Padding = UiMetrics.ButtonBar };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        CancelButton = cancel;
        ok.Click += OnOk;

        Controls.Add(right);
        Controls.Add(_nav);
        Controls.Add(buttons);
        _buttons = buttons;
        _nav.SelectedIndex = 0;
        ThemeManager.Apply(this);
    }

    private sealed record SettingsPage(string Title, string Subtitle, FlowLayoutPanel Panel);

    private readonly ListBox _nav = new();
    private readonly Label _title = new() { AutoSize = true };
    private readonly Label _subtitle = new() { AutoSize = true };
    private SettingsPage[] _pageList = [];
    private Panel _host = null!;
    private FlowLayoutPanel _header = null!;
    private FlowLayoutPanel _buttons = null!;

    /// <summary>Sezione mostrata (indice nell'elenco di sinistra).</summary>
    internal int SelectedSection => _nav.SelectedIndex;

    internal IReadOnlyList<string> SectionTitles => _pageList.Select(p => p.Title).ToList();

    internal void SelectSection(int index) => _nav.SelectedIndex = index;

    /// <summary>Per le prove: pannello che scorre con la sezione mostrata.</summary>
    internal Panel PageHost => _host;

    private void ShowPage(int index)
    {
        if (index < 0 || index >= _pageList.Length)
            return;
        for (int i = 0; i < _pageList.Length; i++)
            _pageList[i].Panel.Visible = i == index;
        _title.Text = _pageList[index].Title;
        _subtitle.Text = _pageList[index].Subtitle;
        _host.AutoScrollPosition = Point.Empty;
    }

    private void DrawNavItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0)
            return;
        var p = ThemeManager.Current;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        using (var back = new SolidBrush(_nav.BackColor))
            e.Graphics.FillRectangle(back, e.Bounds);
        int inset = TouchUi.Px(this, 6);
        if (selected)
        {
            // Voce scelta come nelle impostazioni di Windows 11: fondo arrotondato tenue e trattino d'accento a sinistra.
            var pill = Rectangle.Inflate(e.Bounds, -inset, -TouchUi.Px(this, 2));
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using (var fill = new SolidBrush(p.IsDark ? p.Hover : p.Pressed))
            using (var path = UiMetrics.RoundedRect(pill, TouchUi.Px(this, UiMetrics.CornerRadius)))
                e.Graphics.FillPath(fill, path);
            int barHeight = Math.Max(TouchUi.Px(this, 12), pill.Height / 2);
            var bar = new Rectangle(pill.X, pill.Y + (pill.Height - barHeight) / 2, TouchUi.Px(this, 3), barHeight);
            using (var accent = new SolidBrush(p.IsDark ? p.Accent : p.Highlight))
            using (var path = UiMetrics.RoundedRect(bar, bar.Width / 2))
                e.Graphics.FillPath(accent, path);
        }
        int pad = inset + Math.Max(TouchUi.Px(this, 10), e.Bounds.Height / 4);
        TextRenderer.DrawText(e.Graphics, _nav.Items[e.Index].ToString(), _nav.Font,
            new Rectangle(e.Bounds.X + pad, e.Bounds.Y, e.Bounds.Width - pad - inset, e.Bounds.Height),
            p.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
    }

    /// <summary>Misura voluta: la sezione più grande (ma non oltre un'altezza comoda: poi scorre) più elenco, titolo e pulsanti.</summary>
    protected override void ArrangeForTouch()
    {
        _nav.ItemHeight = Math.Max(_nav.Font.Height * 2, TouchUi.MinTarget(this));
        int header = _header.GetPreferredSize(Size.Empty).Height;
        int navHeight = _nav.ItemHeight * _pageList.Length + TouchUi.Px(this, 8);
        int pageHeight = Math.Min(_pageList.Max(p => p.Panel.PreferredSize.Height), TouchUi.Px(this, 520));
        int width = _nav.Width + _pageList.Max(p => p.Panel.PreferredSize.Width) + SystemInformation.VerticalScrollBarWidth;
        int buttons = _buttons.GetPreferredSize(Size.Empty).Height;
        ClientSize = new Size(width, Math.Max(header + pageHeight, navHeight) + buttons);
        MinimumSize = new Size(Math.Min(Size.Width, TouchUi.Px(this, 520)), Math.Min(Size.Height, TouchUi.Px(this, 360)));
    }

    private static void OpenFolder(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { ArgumentList = { dir }, UseShellExecute = false });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private void FillSections(int selected)
    {
        _barSections.BeginUpdate();
        _barSections.Items.Clear();
        foreach (var s in _sections)
            _barSections.Items.Add(FullScreenBarSettings.Describe(s.Kind), s.Visible);
        if (_sections.Count > 0)
            _barSections.SelectedIndex = Math.Clamp(selected, 0, _sections.Count - 1);
        _barSections.EndUpdate();
    }

    private void MoveSection(int delta)
    {
        int i = _barSections.SelectedIndex;
        if (i < 0)
            return;
        var bar = new FullScreenBarSettings { Sections = _sections };
        int j = bar.MoveSection(_sections[i].Kind, delta);
        FillSections(j);
    }

    // ---------- accesso per le prove automatiche ----------

    internal ComboBox BarPositionBox => _barPosition;
    internal ComboBox BarModeBox => _barMode;
    internal ComboBox BarStyleBox => _barStyle;
    internal NumericUpDown BarWidthBox => _barWidth;
    internal NumericUpDown FilePartsBox => _fileParts;
    internal TextBox ReceivedFolderBox => _receivedFolder;
    internal NumericUpDown BarDelayBox => _barDelay;
    internal CheckedListBox BarSectionsBox => _barSections;
    internal void MoveSectionForTests(int delta) => MoveSection(delta);

    private static Label Caption(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(3, 7, 8, 3) };

    /// <summary>Una sezione: colonna di gruppi con margine interno uniforme; la pagina scorre se non sta nella finestra.</summary>
    private static FlowLayoutPanel NewPage() =>
        new() { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Padding = new Padding(16, 8, 16, 16), Location = Point.Empty };

    private void ShowGestures(TouchGestureMap map)
    {
        foreach (var (gesture, box) in _gestureBoxes)
        {
            int index = map.ActionFor(gesture) is { } kind ? TouchGestureMap.Choices.ToList().IndexOf(kind) + 1 : 0;
            box.SelectedIndex = Math.Max(0, index);
        }
    }

    private TouchGestureMap ReadGestures()
    {
        var map = TouchGestureMap.Default;
        foreach (var (gesture, box) in _gestureBoxes)
            map = map.With(gesture, box.SelectedIndex <= 0 ? null : TouchGestureMap.Choices[box.SelectedIndex - 1]);
        return map;
    }

    private static FlowLayoutPanel Flow(params Control[] items)
    {
        var f = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        f.Controls.AddRange(items);
        return f;
    }

    /// <summary>Gruppo di opzioni: titolo in grassetto, contenuto rientrato, spazio uniforme sotto.</summary>
    private static FlowLayoutPanel Group(string title, params Control[] content)
    {
        var box = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, UiMetrics.SectionGap) };
        box.Controls.Add(new Label
        {
            Text = title,
            AutoSize = true,
            Font = UiMetrics.Heading(UiMetrics.BaseFont),
            Margin = new Padding(0, 0, 0, 6),
        });
        var inner = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Margin = new Padding(UiMetrics.GroupIndent, 0, 0, 0) };
        foreach (var c in content)
        {
            if (c is Label { AutoSize: true } note && note.ForeColor == SystemColors.GrayText)
                note.Margin = new Padding(3, 0, 3, 8); // la nota sta sotto l'opzione a cui si riferisce
            inner.Controls.Add(c);
        }
        box.Controls.Add(inner);
        return box;
    }

    private static Label Note(string text) =>
        new() { Text = text, AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(460, 0) };

    private void OnOk(object? sender, EventArgs e)
    {
        var map = new ShortcutMap();
        foreach (var (action, box) in _boxes)
            map[action] = box.Combo;
        var conflicts = map.Conflicts();
        if (conflicts.Count > 0)
        {
            var lines = conflicts.Select(g => $"{map[g[0]]}: {string.Join(", ", g.Select(ShortcutMap.Describe))}");
            MessageBox.Show(this, "La stessa combinazione è usata più volte:\n\n" + string.Join('\n', lines), Text,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DialogResult = DialogResult.None;
            return;
        }
        if (GlobalHotkey.ConflictWith(_globalHotkey.Combo, map) is { } clash)
        {
            MessageBox.Show(this, $"La scorciatoia globale {_globalHotkey.Combo} è già usata per «{ShortcutMap.Describe(clash)}».", Text,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DialogResult = DialogResult.None;
            return;
        }
        if (_role.SelectedIndex >= 0 && (AppRole)_role.SelectedIndex != _initialRole)
            AppRoleStore.Save((AppRole)_role.SelectedIndex);
        _settings.SetShortcuts(map);
        _settings.PreferredMonitor = _monitor.SelectedIndex <= 0 ? null : MonitorLayout.Ordered(_screens)[_monitor.SelectedIndex - 1].DeviceName;
        _settings.SidebarMode = _pinned.Checked ? SidebarMode.Pinned : SidebarMode.AutoHide;
        _settings.ReopenSessionsOnStartup = _reopen.Checked;
        _settings.Theme = ThemeChoices[Math.Max(0, _theme.SelectedIndex)].Theme;
        _settings.TouchMode = (TouchMode)Math.Max(0, _touchMode.SelectedIndex);
        _settings.ShowTrayIcon = _tray.Checked;
        _settings.CloseToTray = _tray.Checked && _closeToTray.Checked;
        _settings.GlobalHotkey = _globalHotkey.Combo.IsEmpty ? "" : _globalHotkey.Combo.ToString();
        _settings.HistoryEnabled = _history.Checked;
        _settings.VerboseLog = _verboseLog.Checked;
        _settings.UpdateMode = _updOff.Checked ? UpdateMode.Off : _updNotify.Checked ? UpdateMode.NotifyOnly : UpdateMode.AutomaticWithConfirmation;
        _settings.SessionTouch = (SessionTouchMode)Math.Max(0, _sessionTouch.SelectedIndex);
        _settings.GestureMap = ReadGestures();
        _settings.ConnectionOrder = _manualOrder.Checked ? ConnectionOrder.Manual : ConnectionOrder.Alphabetical;
        _settings.LockPin = _pin;
        _settings.LockAfterMinutes = (int)_lockAfter.Value;
        _settings.FileTransferParts = (int)_fileParts.Value;
        _settings.ReceivedFilesFolder = string.IsNullOrWhiteSpace(_receivedFolder.Text) ? null : _receivedFolder.Text.Trim();
        _settings.FullScreenBar = new FullScreenBarSettings
        {
            Position = (BarPosition)Math.Max(0, _barPosition.SelectedIndex),
            Mode = (BarMode)Math.Max(0, _barMode.SelectedIndex),
            Width = (int)_barWidth.Value,
            RevealDelayMs = (int)_barDelay.Value,
            SessionStyle = _barStyle.SelectedIndex == 0 ? SessionListStyle.Thumbnails : SessionListStyle.Compact,
            Sections = _sections.Select(s => new BarSectionSetting(s.Kind, s.Visible)).ToList(),
        };
        _settings.FullScreenBar.Normalize();
    }

    /// <summary>Casella che registra una combinazione di tasti invece di testo.</summary>
    private sealed class ShortcutBox : TextBox
    {
        private KeyCombo _combo;

        public ShortcutBox()
        {
            ReadOnly = true;
            BackColor = SystemColors.Window;
            ShortcutsEnabled = false;
        }

        public KeyCombo Combo
        {
            get => _combo;
            set
            {
                _combo = value;
                Text = value.IsEmpty ? "(nessuna)" : value.ToString();
            }
        }

        /// <summary>
        /// Ogni combinazione arriva alla casella (anche Ctrl+Tab o Alt+lettera, che altrimenti farebbero
        /// navigazione o scorciatoie), tranne Tab ed Esc da soli: servono a passare oltre e ad annullare.
        /// </summary>
        protected override bool IsInputKey(Keys keyData)
        {
            var key = keyData & Keys.KeyCode;
            bool plain = (keyData & Keys.Modifiers) == 0;
            if (key is Keys.Tab && (keyData & (Keys.Control | Keys.Alt)) == 0)
                return false;
            if (key is Keys.Escape && plain)
                return false;
            return true;
        }

        protected override bool ProcessDialogKey(Keys keyData) =>
            IsInputKey(keyData) || base.ProcessDialogKey(keyData);

        protected override void OnKeyDown(KeyEventArgs e)
        {
            e.Handled = e.SuppressKeyPress = true;
            var key = e.KeyData & Keys.KeyCode;
            if (key is Keys.Delete or Keys.Back && (e.KeyData & Keys.Modifiers) == 0)
            {
                Combo = default;
                return;
            }
            var combo = KeyCombo.FromKeys(e.KeyData);
            if (!combo.IsEmpty && combo.HasCommandModifier)
                Combo = combo;
        }
    }
}
