using RdpManager.Core;

namespace RdpManager.UI;

/// <summary>Finestra di aggiunta/modifica di una connessione. Modifica l'oggetto solo con OK.</summary>
public sealed class ConnectionDialog : TouchForm
{
    private readonly RdpConnection _target;
    private readonly TextBox _name = new() { Width = 280 };
    private readonly TextBox _host = new() { Width = 280, PlaceholderText = "nome-pc, indirizzo IP o nome:porta" };
    private readonly NumericUpDown _port = new() { Minimum = 1, Maximum = 65535, Width = 90 };
    private readonly TextBox _user = new() { Width = 280 };
    private readonly TextBox _domain = new() { Width = 280 };
    private readonly TextBox _password = new() { Width = 280, UseSystemPasswordChar = true };
    private readonly CheckBox _showPassword = new() { Text = "Mostra", AutoSize = true };
    private readonly ComboBox _group = new() { Width = 280, DropDownStyle = ComboBoxStyle.DropDown };
    private readonly RadioButton _fit = new() { Text = "Adatta alla finestra", AutoSize = true };
    private readonly RadioButton _fixed = new() { Text = "Fissa:", AutoSize = true };
    private readonly CheckBox _inheritResolution = new() { Text = "Usa la risoluzione della cartella", AutoSize = true };
    private readonly NumericUpDown _width = new() { Minimum = 640, Maximum = 8192, Width = 70 };
    private readonly NumericUpDown _height = new() { Minimum = 480, Maximum = 8192, Width = 70 };
    private readonly CheckBox _clipboard = new() { Text = "Condividi appunti", AutoSize = true };
    private readonly CheckBox _drives = new() { Text = "Condividi unità locali", AutoSize = true };
    private readonly CheckBox _printers = new() { Text = "Stampanti", AutoSize = true };
    private readonly CheckBox _microphone = new() { Text = "Microfono", AutoSize = true };
    private readonly ComboBox _audio = new() { Width = 200, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly RadioButton _monitorSingle = new() { Text = "Un solo schermo, nella scheda", AutoSize = true, Name = "monitorSingle" };
    private readonly RadioButton _monitorAll = new() { Text = "Tutti gli schermi, a schermo intero", AutoSize = true, Name = "monitorAll" };
    private readonly RadioButton _monitorSelected = new() { Text = "Solo gli schermi scelti, a schermo intero", AutoSize = true, Name = "monitorSelected" };
    private readonly FlowLayoutPanel _monitorList = new()
    {
        FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Margin = new Padding(24, 0, 0, 0), Name = "monitorList",
    };
    private readonly IReadOnlyList<ScreenInfo> _screens;
    private readonly ComboBox _quality = new() { Width = 200, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _keepAlive = new() { Text = "Tieni sveglia la sessione", AutoSize = true };

    private static readonly (QualityProfile Profile, string Text)[] QualityChoices =
    [
        (QualityProfile.Automatic, "Automatica (misura la rete)"),
        (QualityProfile.LocalNetwork, "Rete locale (tutti gli effetti)"),
        (QualityProfile.SlowConnection, "Connessione lenta (leggera)"),
    ];
    private readonly CheckBox _autoReconnect = new() { Text = "Riconnetti da sola, al massimo", AutoSize = true };
    private readonly NumericUpDown _attempts = new() { Minimum = 1, Maximum = ReconnectPolicy.MaxAllowedAttempts, Width = 50 };
    private readonly CheckBox _favorite = new() { Text = "Preferita ★", AutoSize = true };
    private readonly TextBox _label = new() { Width = 90, MaxLength = 12, PlaceholderText = "es. PROD" };
    private readonly Button _color = new() { Text = "Colore…", AutoSize = true };
    private readonly Button _noColor = new() { Text = "Nessuno", AutoSize = true };
    private readonly Panel _colorSwatch = new() { Size = new Size(22, 22), BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(3, 4, 3, 3) };
    private readonly TextBox _mac = new() { Width = 160, PlaceholderText = "AA:BB:CC:DD:EE:FF" };
    private readonly ToolTip _tips = new() { AutoPopDelay = 15000 };
    private readonly ComboBox _credentials = new() { Width = 280, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _useGateway = new() { Text = "Passa da un Remote Desktop Gateway", AutoSize = true };
    private readonly TextBox _gatewayHost = new() { Width = 280, PlaceholderText = "gateway.azienda.it (o host:porta)" };
    private readonly ComboBox _gatewayCredentials = new() { Width = 280, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly IReadOnlyList<CredentialProfile> _profiles;
    private bool _gatewayCredentialsTouched;
    private string? _chosenColor;
    private readonly string? _originalPassword;

    private static readonly (AudioMode Mode, string Text)[] AudioChoices =
    [
        (AudioMode.Local, "Su questo PC"),
        (AudioMode.Remote, "Sul PC remoto"),
        (AudioMode.None, "Nessun audio"),
    ];

    // Contenuto: intestazione in alto e due colonne di riquadri (a sinistra connessione e accesso, a destra schermi e
    // immagine). Sta in un riquadro che scorre, con OK e Annulla sempre visibili in basso (schermi piccoli).
    private readonly TableLayoutPanel _grid = new() { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(4, 0, 4, 0) };
    private readonly Panel _scroll = new() { Dock = DockStyle.Fill, AutoScroll = true };
    private readonly FlowLayoutPanel _left = Column();
    private readonly FlowLayoutPanel _right = Column();
    private readonly MonitorPreview _preview;
    private readonly Label _monitorSummary = new() { AutoSize = true, Name = "monitorSummary", Margin = new Padding(0, 4, 0, 8), MaximumSize = new Size(380, 0) };
    private FlowLayoutPanel _buttons = null!;
    private FlowLayoutPanel _cardConnection = null!, _cardScreens = null!;
    private Label _headerNote = null!;
    private bool _narrow;
    private int _wideWidth;

    /// <summary>Misura della finestra: tutto il modulo se ci sta, altrimenti quanto l'area di lavoro permette (e il resto scorre).</summary>
    protected override void ArrangeForTouch()
    {
        SetNarrow(false);
        _wideWidth = _grid.GetPreferredSize(Size.Empty).Width;
        var form = _grid.GetPreferredSize(Size.Empty);
        ClientSize = new Size(form.Width + Padding.Horizontal + SystemInformation.VerticalScrollBarWidth,
            form.Height + _buttons.GetPreferredSize(Size.Empty).Height + Padding.Vertical);
    }

    public ConnectionDialog(RdpConnection target, IEnumerable<string> groups, string title,
        IReadOnlyList<CredentialProfile>? profiles = null, IReadOnlyList<ScreenInfo>? screens = null)
    {
        _target = target;
        _screens = screens ?? Screens.All();
        _profiles = (profiles ?? []).OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        _preview = new MonitorPreview(_screens) { Name = "monitorPreview" };
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        Padding = new Padding(12, 10, 12, 0);
        Font = SystemFonts.MessageBoxFont ?? Font;

        FlowLayoutPanel Flow(params Control[] items)
        {
            var f = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            f.Controls.AddRange(items);
            return f;
        }

        // ---------- intestazione ----------
        var header = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Margin = new Padding(0, 0, 0, 10) };
        header.Controls.Add(new Label { Text = title, AutoSize = true, Font = UiMetrics.Title(Font), Margin = new Padding(0, 0, 0, 2) });
        header.Controls.Add(_headerNote = Note("Indirizzo e accesso a sinistra; schermi, immagine e risorse a destra. Le modifiche valgono dalla prossima connessione.", 560));
        _grid.Controls.Add(header, 0, 0);
        _grid.SetColumnSpan(header, 2);

        // ---------- colonna sinistra ----------
        var connection = Fields();
        Field(connection, "Nome", _name);
        Field(connection, "Host", _host);
        Field(connection, "Porta", _port);
        Field(connection, "Cartella", _group);
        _left.Controls.Add(_cardConnection = Card("Connessione", connection));

        var access = Fields();
        Field(access, "Credenziali", Flow(_credentials, Help("«Proprie» usa utente, dominio e password qui sotto. Un profilo (menu Connessioni › Profili di credenziali) li prende da lì: cambiando il profilo cambiano tutte le connessioni che lo usano.")));
        Field(access, "Utente", _user);
        Field(access, "Dominio", _domain);
        Field(access, "Password", Flow(_password, _showPassword));
        Field(access, "", Note("Facoltativa. Viene salvata cifrata (DPAPI, solo per il tuo utente Windows).", 300));
        Field(access, "Gateway", Flow(_useGateway, Help("Remote Desktop Gateway (RD Gateway): il PC remoto si raggiunge attraverso questo server, di solito da fuori dall'ufficio. Si salva anche nei file .rdp esportati.")));
        Field(access, "", _gatewayHost);
        Field(access, "Credenziali gateway", _gatewayCredentials);
        _left.Controls.Add(Card("Accesso", access));

        var list = Fields();
        Field(list, "Elenco", Flow(_favorite, new Label { Text = "Etichetta", AutoSize = true, Margin = new Padding(10, 6, 3, 0) }, _label));
        Field(list, "Colore", Flow(_colorSwatch, _color, _noColor));
        Field(list, "Riconnessione", Flow(_autoReconnect, _attempts, new Label { Text = "volte", AutoSize = true, Margin = new Padding(3, 6, 0, 0) },
            Help("Dopo una disconnessione non voluta (rete, server riavviato) l'app ritenta con attese crescenti: 2, 4, 8, 16, 30 secondi. Non ritenta se hai chiuso tu la sessione o se le credenziali sono sbagliate.")));
        Field(list, "MAC", Flow(_mac, Help("Indirizzo della scheda di rete del PC remoto, per accenderlo con Wake-on-LAN (menu Connessioni › Accendi). Il PC deve avere il Wake-on-LAN attivo ed essere nella stessa rete.")));
        _left.Controls.Add(Card("Elenco e altro", list));

        // ---------- colonna destra: per prima la scelta degli schermi ----------
        var monitors = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Margin = Padding.Empty };
        monitors.Controls.Add(_preview);
        monitors.Controls.Add(_monitorSummary);
        // I tre pulsanti stanno nello stesso contenitore, così si escludono a vicenda; sotto ognuno la sua spiegazione.
        var choices = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Margin = Padding.Empty };
        _monitorSingle.Font = _monitorAll.Font = _monitorSelected.Font = UiMetrics.Heading(Font);
        choices.Controls.Add(_monitorSingle);
        choices.Controls.Add(OptionNote("La sessione sta nella sua scheda e segue la finestra. Con F11 va a schermo intero su uno schermo."));
        choices.Controls.Add(_monitorAll);
        choices.Controls.Add(OptionNote("Alla connessione si apre a schermo intero su tutti gli schermi: il PC remoto vede un monitor per ogni schermo, come con mstsc."));
        choices.Controls.Add(_monitorSelected);
        choices.Controls.Add(OptionNote("Come sopra, ma solo sugli schermi spuntati qui sotto o cliccati nel disegno (vicini fra loro)."));
        choices.Controls.Add(_monitorList);
        monitors.Controls.Add(choices);
        monitors.Controls.Add(Note("Dallo schermo intero si esce con la barra in alto della sessione; F11 o «Schermo intero» ci rientrano. Si può cambiare anche con «Schermi» in alto a destra o nella barra della sessione: la sessione aperta si riconnette.", 380));
        _right.Controls.Add(_cardScreens = Card("Schermi", monitors, accent: true));

        var picture = Fields();
        Field(picture, "Risoluzione", Flow(_fit, _fixed, _width, new Label { Text = "×", AutoSize = true, Margin = new Padding(0, 6, 0, 0) }, _height));
        Field(picture, "", Flow(_inheritResolution, Help("Se la cartella ha una risoluzione impostata («Impostazioni della cartella…»), vale quella al posto di questa.")));
        Field(picture, "Qualità", Flow(_quality, Help("Rete locale: 32 bit e tutti gli effetti. Connessione lenta: 16 bit, niente sfondo, animazioni e temi, compressione. Automatica: decide il client misurando la rete. «Tieni sveglia» manda un segnale ogni minuto per evitare le disconnessioni per inattività di router e firewall. Valgono anche per «Apri con mstsc» e i file .rdp.")));
        Field(picture, "", _keepAlive);
        _right.Controls.Add(Card("Immagine", picture));

        var resources = Fields();
        Field(resources, "Condividi", Flow(_clipboard, _drives));
        Field(resources, "", Flow(_printers, _microphone));
        Field(resources, "Audio", _audio);
        _right.Controls.Add(Card("Risorse e audio", resources));

        _grid.Controls.Add(_left, 0, 1);
        _grid.Controls.Add(_right, 1, 1);

        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, AutoSize = true, MinimumSize = new Size(UiMetrics.DialogButtonWidth, 0) };
        var cancel = new Button { Text = "Annulla", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(UiMetrics.DialogButtonWidth, 0) };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Bottom, Padding = new Padding(0, 10, 0, 10) };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        AcceptButton = ok;
        CancelButton = cancel;

        _scroll.Controls.Add(_grid);
        _scroll.Resize += (_, _) => FitColumns();
        Controls.Add(_scroll);
        Controls.Add(buttons);
        _buttons = buttons;

        _group.Items.AddRange(groups.Cast<object>().ToArray());
        _showPassword.CheckedChanged += (_, _) => _password.UseSystemPasswordChar = !_showPassword.Checked;
        _fixed.CheckedChanged += (_, _) => _width.Enabled = _height.Enabled = _fixed.Checked;
        _autoReconnect.CheckedChanged += (_, _) => _attempts.Enabled = _autoReconnect.Checked;
        _audio.Items.AddRange(AudioChoices.Select(a => (object)a.Text).ToArray());
        _color.Click += (_, _) =>
        {
            using var dlg = new ColorDialog { FullOpen = true, Color = ToColor(_chosenColor) ?? Color.SteelBlue };
            if (dlg.ShowDialog(this) == DialogResult.OK)
                SetColor($"#{dlg.Color.R:X2}{dlg.Color.G:X2}{dlg.Color.B:X2}");
        };
        _noColor.Click += (_, _) => SetColor(null);
        ok.Click += OnOk;

        _name.Text = target.Name;
        _host.Text = target.Host;
        _port.Value = Math.Clamp(target.Port, 1, 65535);
        _user.Text = target.Username;
        _domain.Text = target.Domain;
        _originalPassword = target.Password ?? "";
        _password.Text = _originalPassword;
        if (target.Password is null && !string.IsNullOrEmpty(target.ProtectedPassword))
            _password.PlaceholderText = "(password salvata non leggibile da questo utente)";
        _credentials.Items.Add("Proprie (qui sotto)");
        _gatewayCredentials.Items.Add("Le stesse della connessione");
        foreach (var p in _profiles)
        {
            _credentials.Items.Add("Profilo: " + p.DisplayName);
            _gatewayCredentials.Items.Add("Profilo: " + p.DisplayName);
        }
        _credentials.SelectedIndex = 1 + IndexOfProfile(target.CredentialProfileId);
        _credentials.SelectedIndexChanged += (_, _) => UpdateCredentialFields();
        UpdateCredentialFields();
        _useGateway.Checked = target.UseGateway;
        _gatewayHost.Text = target.GatewayHost;
        _gatewayCredentials.SelectedIndex = target.GatewayCredentials == GatewayCredentialsSource.Profile
            ? 1 + IndexOfProfile(target.GatewayProfileId)
            : 0;
        _useGateway.CheckedChanged += (_, _) => UpdateGatewayFields();
        _gatewayCredentials.SelectionChangeCommitted += (_, _) => _gatewayCredentialsTouched = true;
        UpdateGatewayFields();
        _group.Text = target.Group;
        _inheritResolution.Checked = target.InheritFolderResolution;
        _fit.Checked = target.ResolutionMode == ResolutionMode.FitToWindow;
        _fixed.Checked = !_fit.Checked;
        _width.Value = Math.Clamp(target.DesktopWidth, 640, 8192);
        _height.Value = Math.Clamp(target.DesktopHeight, 480, 8192);
        _width.Enabled = _height.Enabled = _fixed.Checked;
        _clipboard.Checked = target.RedirectClipboard;
        _drives.Checked = target.RedirectDrives;
        _printers.Checked = target.RedirectPrinters;
        _microphone.Checked = target.RedirectMicrophone;
        _audio.SelectedIndex = Math.Max(0, Array.FindIndex(AudioChoices, a => a.Mode == target.AudioMode));
        LoadMonitors(target);
        _quality.Items.AddRange(QualityChoices.Select(q => (object)q.Text).ToArray());
        _quality.SelectedIndex = Math.Max(0, Array.FindIndex(QualityChoices, q => q.Profile == target.Quality));
        _keepAlive.Checked = target.KeepAlive;
        _autoReconnect.Checked = target.AutoReconnect;
        _attempts.Value = Math.Clamp(target.AutoReconnectMaxAttempts, 1, ReconnectPolicy.MaxAllowedAttempts);
        _attempts.Enabled = _autoReconnect.Checked;
        _favorite.Checked = target.IsFavorite;
        _label.Text = target.Label;
        _mac.Text = target.MacAddress;
        SetColor(target.Color);
    }

    /// <summary>Una casella dell'elenco schermi: <paramref name="Index"/> è la posizione nell'elenco rilevato (o quella salvata, se non collegato).</summary>
    internal sealed record MonitorChoice(string Text, string Device, int Index, bool Connected, bool Checked);

    /// <summary>
    /// Le caselle: prima gli schermi collegati (numerati da sinistra), poi quelli salvati e non più collegati,
    /// spuntati e marcati «(non collegato)» così non si perdono salvando.
    /// </summary>
    internal static List<MonitorChoice> BuildMonitorChoices(IReadOnlyList<ScreenInfo> screens, RdpConnection c)
    {
        var saved = c.SelectedMonitors;
        var devices = c.SelectedMonitorDevices;
        var checkedIndexes = new HashSet<int>();
        var missing = new List<MonitorChoice>();
        for (int k = 0; k < saved.Length; k++)
        {
            string device = k < devices.Length && !string.IsNullOrWhiteSpace(devices[k]) ? devices[k] : "";
            int at = device.Length > 0
                ? screens.ToList().FindIndex(s => s.DeviceName.Equals(device, StringComparison.OrdinalIgnoreCase))
                : saved[k] < screens.Count ? saved[k] : -1;
            if (at >= 0)
                checkedIndexes.Add(at);
            else
                missing.Add(new MonitorChoice($"Schermo {saved[k] + 1}: {(device.Length > 0 ? device : "#" + saved[k])} (non collegato)",
                    device, saved[k], false, true));
        }
        var result = new List<MonitorChoice>();
        var ordered = MonitorLayout.Ordered(screens);
        for (int n = 0; n < ordered.Count; n++)
        {
            var s = ordered[n];
            int index = screens.ToList().IndexOf(s);
            result.Add(new MonitorChoice(
                $"Schermo {n + 1}: {s.DeviceName} ({s.Bounds.Width}×{s.Bounds.Height}{(s.Primary ? ", principale" : "")})",
                s.DeviceName, index, true, checkedIndexes.Contains(index)));
        }
        result.AddRange(missing);
        return result;
    }

    private void LoadMonitors(RdpConnection c)
    {
        var mode = c.MonitorMode;
        _monitorSingle.Checked = mode == MonitorMode.Single;
        _monitorAll.Checked = mode == MonitorMode.All;
        _monitorSelected.Checked = mode == MonitorMode.Selected;
        foreach (var choice in BuildMonitorChoices(_screens, c))
        {
            var box = new CheckBox { Text = choice.Text, AutoSize = true, Checked = choice.Checked, Tag = choice, Name = "monitorBox" };
            box.CheckedChanged += (_, _) => UpdateMonitorFields();
            _monitorList.Controls.Add(box);
        }
        _monitorSingle.CheckedChanged += (_, _) => UpdateMonitorFields();
        _monitorAll.CheckedChanged += (_, _) => UpdateMonitorFields();
        _monitorSelected.CheckedChanged += (_, _) => UpdateMonitorFields();
        _preview.ScreenClicked += OnPreviewClicked;
        UpdateMonitorFields();
    }

    private void UpdateMonitorFields()
    {
        foreach (Control box in _monitorList.Controls)
            box.Enabled = _monitorSelected.Checked;
        var used = UsedScreens();
        _preview.SetUsed(used, clickable: _screens.Count > 1);
        _monitorSummary.Text = MonitorSummary(_screens, used);
    }

    /// <summary>Clic su uno schermo del disegno: passa a «Solo gli schermi scelti» e lo spunta o lo toglie.</summary>
    private void OnPreviewClicked(int index)
    {
        var box = MonitorBoxes.FirstOrDefault(b => b.Tag is MonitorChoice { Connected: true } m && m.Index == index);
        if (box is null)
            return;
        if (!_monitorSelected.Checked)
        {
            // Si parte da quello che si vede adesso nel disegno, poi si cambia lo schermo cliccato.
            var used = UsedScreens();
            foreach (var b in MonitorBoxes)
                if (b.Tag is MonitorChoice { Connected: true } m)
                    b.Checked = used.Contains(m.Index);
            _monitorSelected.Checked = true;
        }
        box.Checked = !box.Checked;
        UpdateMonitorFields();
    }

    /// <summary>Gli schermi (posizioni nell'elenco rilevato) che la sessione userebbe con le scelte di adesso.</summary>
    internal IReadOnlySet<int> UsedScreens()
    {
        if (_screens.Count == 0)
            return new HashSet<int>();
        var probe = new RdpConnection
        {
            MonitorMode = _monitorSelected.Checked ? MonitorMode.Selected : _monitorAll.Checked ? MonitorMode.All : MonitorMode.Single,
        };
        if (probe.MonitorMode == MonitorMode.Selected)
        {
            var chosen = MonitorBoxes.Where(b => b.Checked && b.Tag is MonitorChoice { Connected: true }).Select(b => (MonitorChoice)b.Tag!).ToList();
            if (chosen.Count == 0)
                return new HashSet<int>();
            probe.SelectedMonitors = chosen.Select(m => m.Index).ToArray();
            probe.SelectedMonitorDevices = chosen.Select(m => m.Device).ToArray();
        }
        return MonitorSelection.Resolve(_screens, probe).Indexes.ToHashSet();
    }

    /// <summary>Frase sotto il disegno: quali schermi usa la sessione e quanti monitor vede il PC remoto.</summary>
    internal static string MonitorSummary(IReadOnlyList<ScreenInfo> screens, IReadOnlySet<int> used)
    {
        if (screens.Count <= 1)
            return "C'è un solo schermo collegato: la sessione usa quello. Con un secondo schermo potrai aprirla a schermo intero su entrambi.";
        if (used.Count == 0)
            return "Nessuno schermo scelto: spuntane almeno uno.";
        var ordered = MonitorLayout.Ordered(screens);
        string numbers = string.Join(" e ", used.Select(i => ordered.IndexOf(screens[i]) + 1).Order());
        if (used.Count == 1)
            return $"La sessione usa lo schermo {numbers}.";
        return $"Schermo intero sugli schermi {numbers}: il PC remoto vede {used.Count} monitor.";
    }

    internal MonitorPreview Preview => _preview;
    internal string MonitorSummaryText => _monitorSummary.Text;

    // ---------- impaginazione ----------

    private static FlowLayoutPanel Column() =>
        new() { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Margin = new Padding(0, 0, 12, 0) };

    private static TableLayoutPanel Fields() =>
        new() { ColumnCount = 2, AutoSize = true, Margin = Padding.Empty };

    private static void Field(TableLayoutPanel table, string label, Control control)
    {
        table.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 7, 12, 3), ForeColor = SystemColors.GrayText, Name = "fieldLabel" });
        table.Controls.Add(control);
    }

    /// <summary>
    /// Riquadro di una sezione: fondo chiaro sul grigio del dialogo, bordo sottile, titolo in grassetto. Quello degli
    /// schermi ha in più una striscia d'accento a sinistra, così si trova al primo sguardo.
    /// </summary>
    private FlowLayoutPanel Card(string title, Control body, bool accent = false)
    {
        var card = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, BackColor = SystemColors.Window,
            Padding = new Padding(accent ? 18 : 14, 10, 14, 12), Margin = new Padding(0, 0, 0, 12), Name = "card",
        };
        card.Controls.Add(new Label
        {
            Text = title, AutoSize = true, Font = new Font(Font.FontFamily, Font.Size * 1.2f, FontStyle.Bold), Margin = new Padding(0, 0, 0, 8),
        });
        card.Controls.Add(body);
        card.Paint += (_, e) =>
        {
            var p = ThemeManager.Current;
            using var pen = new Pen(p.Border);
            e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
            if (accent)
            {
                using var stripe = new SolidBrush(p.IsDark ? UiColors.ImmersiveAccent : p.Accent);
                e.Graphics.FillRectangle(stripe, 1, 1, TouchUi.Px(card, 4), card.Height - 2);
            }
        };
        card.Resize += (_, _) => card.Invalidate();
        return card;
    }

    /// <summary>
    /// Finestra stretta (schermo piccolo): le due colonne non ci stanno e diventano una, con «Schermi» subito dopo
    /// «Connessione», così si vede ancora senza scorrere molto.
    /// </summary>
    private void FitColumns()
    {
        if (_wideWidth <= 0)
            return;
        bool narrow = _scroll.ClientSize.Width < _wideWidth;
        if (narrow != _narrow)
            SetNarrow(narrow);
    }

    internal bool IsNarrowLayout => _narrow;

    private void SetNarrow(bool narrow)
    {
        RememberOrder();
        _narrow = narrow;
        SuspendLayout();
        var leftCards = new List<Control>(_left.Controls.Cast<Control>());
        var rightCards = new List<Control>(_right.Controls.Cast<Control>());
        var all = leftCards.Concat(rightCards).ToList();
        _left.Controls.Clear();
        _right.Controls.Clear();
        // Ordine fisso: a sinistra connessione, accesso, elenco; a destra schermi, immagine, risorse.
        var left = all.Where(c => IsLeftCard(c)).OrderBy(LeftOrder).ToList();
        var right = all.Where(c => !IsLeftCard(c)).OrderBy(RightOrder).ToList();
        if (narrow)
        {
            var single = new List<Control> { _cardConnection, _cardScreens };
            single.AddRange(left.Where(c => c != _cardConnection));
            single.AddRange(right.Where(c => c != _cardScreens));
            _left.Controls.AddRange(single.ToArray());
        }
        else
        {
            _left.Controls.AddRange(left.ToArray());
            _right.Controls.AddRange(right.ToArray());
        }
        _right.Visible = !narrow;
        _left.Margin = narrow ? Padding.Empty : new Padding(0, 0, 12, 0);
        _headerNote.Text = narrow
            ? "Connessione, schermi, accesso e immagine. Le modifiche valgono dalla prossima connessione."
            : "Indirizzo e accesso a sinistra; schermi, immagine e risorse a destra. Le modifiche valgono dalla prossima connessione.";
        EqualizeCards();
        _headerNote.MaximumSize = new Size(narrow ? Math.Max(200, _left.GetPreferredSize(Size.Empty).Width - 8) : 560, 0);
        ResumeLayout(true);
    }

    private readonly List<Control> _leftOrder = [];
    private readonly List<Control> _rightOrder = [];

    private bool IsLeftCard(Control c)
    {
        RememberOrder();
        return _leftOrder.Contains(c);
    }

    private int LeftOrder(Control c) => _leftOrder.IndexOf(c);
    private int RightOrder(Control c) => _rightOrder.IndexOf(c);

    /// <summary>L'ordine di costruzione delle due colonne, letto una volta sola (prima di ogni spostamento).</summary>
    private void RememberOrder()
    {
        if (_leftOrder.Count > 0)
            return;
        _leftOrder.AddRange(_left.Controls.Cast<Control>());
        _rightOrder.AddRange(_right.Controls.Cast<Control>());
    }

    /// <summary>I riquadri della stessa colonna larghi uguale, così i bordi sono allineati.</summary>
    private void EqualizeCards()
    {
        foreach (var column in new[] { _left, _right })
        {
            var cards = column.Controls.OfType<FlowLayoutPanel>().ToList();
            // Prima le etichette a sinistra, larghe uguale in tutta la colonna: i campi partono dalla stessa riga verticale.
            var labels = cards.SelectMany(c => c.Controls.OfType<TableLayoutPanel>()).SelectMany(t => t.Controls.OfType<Label>())
                .Where(l => l.Name == "fieldLabel").ToList();
            foreach (var l in labels)
                l.MinimumSize = Size.Empty;
            int labelWidth = labels.Select(l => l.GetPreferredSize(Size.Empty).Width).DefaultIfEmpty(0).Max();
            foreach (var l in labels)
                l.MinimumSize = new Size(labelWidth, 0);
            // Poi i riquadri, larghi quanto il più largo.
            foreach (var c in cards)
                c.MinimumSize = Size.Empty;
            column.PerformLayout();
            int width = cards.Select(c => c.GetPreferredSize(Size.Empty).Width).DefaultIfEmpty(0).Max();
            foreach (var c in cards)
                c.MinimumSize = new Size(width, 0);
        }
    }

    private static Label Note(string text, int width) =>
        new() { Text = text, AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(width, 0), Margin = new Padding(0, 2, 3, 6) };

    /// <summary>Spiegazione sotto una delle tre scelte degli schermi, rientrata come il testo del pulsante.</summary>
    private static Label OptionNote(string text) =>
        new() { Text = text, AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(360, 0), Margin = new Padding(20, 0, 3, 8) };

    internal RadioButton MonitorSingle => _monitorSingle;
    internal RadioButton MonitorAll => _monitorAll;
    internal RadioButton MonitorSelected => _monitorSelected;
    internal IReadOnlyList<CheckBox> MonitorBoxes => _monitorList.Controls.OfType<CheckBox>().ToList();

    /// <summary>Messaggio d'errore se «Scegli quali schermi» è attivo ma nessuna casella è spuntata, altrimenti null.</summary>
    internal string? MonitorError =>
        _monitorSelected.Checked && !MonitorBoxes.Any(b => b.Checked)
            ? "Hai scelto «Solo gli schermi scelti» ma nessuna casella è spuntata: spunta almeno uno schermo, oppure scegli «Un solo schermo» o «Tutti gli schermi»."
            : null;

    private void SaveMonitors()
    {
        _target.MonitorMode = _monitorSelected.Checked ? MonitorMode.Selected
            : _monitorAll.Checked ? MonitorMode.All : MonitorMode.Single;
        if (_target.MonitorMode != MonitorMode.Selected)
            return; // la scelta precedente resta memorizzata
        var chosen = MonitorBoxes.Where(b => b.Checked).Select(b => (MonitorChoice)b.Tag!)
            .GroupBy(m => m.Index).Select(g => g.First()).OrderBy(m => m.Index).ToList();
        _target.SelectedMonitors = chosen.Select(m => m.Index).ToArray();
        _target.SelectedMonitorDevices = chosen.Select(m => m.Device).ToArray();
    }

    /// <summary>Posizione del profilo nell'elenco ordinato, -1 se assente.</summary>
    private int IndexOfProfile(Guid? id) => id is Guid g ? _profiles.ToList().FindIndex(p => p.Id == g) : -1;

    private CredentialProfile? ChosenProfile =>
        _credentials.SelectedIndex > 0 ? _profiles[_credentials.SelectedIndex - 1] : null;

    private void UpdateCredentialFields()
    {
        bool own = ChosenProfile is null;
        _user.Enabled = _domain.Enabled = _password.Enabled = _showPassword.Enabled = own;
        if (ChosenProfile is { } p)
        {
            _user.PlaceholderText = p.Username;
            _domain.PlaceholderText = p.Domain;
            _password.PlaceholderText = p.HasPassword ? "(dal profilo)" : "(il profilo non ha password)";
        }
        else
        {
            _user.PlaceholderText = _domain.PlaceholderText = "";
            _password.PlaceholderText = _target.Password is null && !string.IsNullOrEmpty(_target.ProtectedPassword)
                ? "(password salvata non leggibile da questo utente)" : "";
        }
    }

    private void UpdateGatewayFields() =>
        _gatewayHost.Enabled = _gatewayCredentials.Enabled = _useGateway.Checked;

    /// <summary>Un «?» con la spiegazione nel suggerimento (e in un messaggio al clic).</summary>
    private Label Help(string text)
    {
        var mark = new Label
        {
            Text = "?", AutoSize = true, ForeColor = SystemColors.HotTrack, Cursor = Cursors.Help,
            Font = new Font(Font, FontStyle.Bold), Margin = new Padding(6, 6, 3, 0),
        };
        _tips.SetToolTip(mark, text);
        mark.Click += (_, _) => MessageBox.Show(this, text, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        return mark;
    }

    private void SetColor(string? color)
    {
        _chosenColor = RdpConnection.NormalizeColor(color);
        _colorSwatch.BackColor = ToColor(_chosenColor) ?? SystemColors.Control;
        _noColor.Enabled = _chosenColor is not null;
    }

    internal static Color? ToColor(string? hex) =>
        RdpConnection.NormalizeColor(hex) is { } h ? ColorTranslator.FromHtml(h) : null;

    private void OnOk(object? sender, EventArgs e)
    {
        var (host, port) = RdpFile.SplitAddress(_host.Text);
        if (string.IsNullOrWhiteSpace(host))
        {
            MessageBox.Show(this, "Indica l'host (nome o indirizzo del PC remoto).", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DialogResult = DialogResult.None;
            _host.Focus();
            return;
        }

        if (_useGateway.Checked && _gatewayHost.Text.Trim().Length == 0)
        {
            MessageBox.Show(this, "Indica l'host del gateway, oppure togli la spunta «Passa da un Remote Desktop Gateway».", Text,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DialogResult = DialogResult.None;
            _gatewayHost.Focus();
            return;
        }

        if (MonitorError is { } monitorError)
        {
            MessageBox.Show(this, monitorError, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DialogResult = DialogResult.None;
            _monitorSelected.Focus();
            return;
        }

        string mac = "";
        if (_mac.Text.Trim().Length > 0 && !WakeOnLan.TryNormalizeMac(_mac.Text, out mac))
        {
            MessageBox.Show(this, "Indirizzo MAC non valido. Usa la forma AA:BB:CC:DD:EE:FF (oppure lascia vuoto).", Text,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            DialogResult = DialogResult.None;
            _mac.Focus();
            return;
        }

        _target.Host = host.Trim();
        _target.Port = port ?? (int)_port.Value;
        _target.Name = string.IsNullOrWhiteSpace(_name.Text) ? _target.Host : _name.Text.Trim();
        _target.Username = _user.Text.Trim();
        _target.Domain = _domain.Text.Trim();
        if (_password.Text != _originalPassword)
        {
            _target.Password = _password.Text.Length > 0 ? _password.Text : null;
            _target.ProtectedPassword = null;
        }
        _target.Group = RdpConnection.NormalizeGroup(_group.Text);
        _target.ResolutionMode = _fit.Checked ? ResolutionMode.FitToWindow : ResolutionMode.Fixed;
        _target.InheritFolderResolution = _inheritResolution.Checked;
        _target.DesktopWidth = (int)_width.Value;
        _target.DesktopHeight = (int)_height.Value;
        _target.RedirectClipboard = _clipboard.Checked;
        _target.RedirectDrives = _drives.Checked;
        _target.RedirectPrinters = _printers.Checked;
        _target.RedirectMicrophone = _microphone.Checked;
        _target.AudioMode = AudioChoices[Math.Max(0, _audio.SelectedIndex)].Mode;
        SaveMonitors();
        _target.Quality = QualityChoices[Math.Max(0, _quality.SelectedIndex)].Profile;
        _target.KeepAlive = _keepAlive.Checked;
        _target.AutoReconnect = _autoReconnect.Checked;
        _target.AutoReconnectMaxAttempts = (int)_attempts.Value;
        _target.IsFavorite = _favorite.Checked;
        _target.Label = _label.Text.Trim();
        _target.Color = _chosenColor;
        _target.MacAddress = mac;
        _target.CredentialProfileId = ChosenProfile?.Id;
        _target.UseGateway = _useGateway.Checked;
        _target.GatewayHost = _gatewayHost.Text.Trim();
        if (!_gatewayCredentialsTouched)
        {
            // Menu non toccato: resta com'era (es. «credenziali diverse da chiedere» importato da un .rdp).
        }
        else if (_gatewayCredentials.SelectedIndex > 0)
        {
            _target.GatewayCredentials = GatewayCredentialsSource.Profile;
            _target.GatewayProfileId = _profiles[_gatewayCredentials.SelectedIndex - 1].Id;
        }
        else
        {
            _target.GatewayCredentials = GatewayCredentialsSource.SameAsConnection;
            _target.GatewayProfileId = null;
        }

    }
}
