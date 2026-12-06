using RdpManager.Core;

namespace RdpManager.UI;

/// <summary>Cosa mostra la striscia dell'aggiornamento.</summary>
internal enum UpdateBarState
{
    Hidden,
    /// <summary>Versione scaricata e verificata: «Aggiorna ora», «Alla chiusura», «Più tardi».</summary>
    Offer,
    /// <summary>Sessioni aperte: si chiede se chiuderle (si riaprono dopo l'aggiornamento).</summary>
    Confirm,
    /// <summary>Un passo dell'aggiornamento in corso, con l'icona che lavora e senza pulsanti.</summary>
    Working,
    /// <summary>Verde: appena aggiornata («Fatto!»), si chiude da sola.</summary>
    Done,
    /// <summary>Rossa: aggiornamento non riuscito, resta finché non si preme OK.</summary>
    Failed,
}

/// <summary>
/// La striscia dell'aggiornamento in alto nella finestra principale (dalla 1.23.0, al posto della finestra separata
/// «Aggiornamento di RdpManager»): icona animata, testo, «Cosa c'è di nuovo» e i pulsanti dello stato. Colori del tema
/// (riquadro informativo, buono o cattivo), disposizione fatta a mano: se lo spazio non basta i pulsanti vanno a capo.
/// </summary>
internal sealed class UpdateBar : Panel
{
    private readonly UpdateAnimation _icon = new();
    private readonly Label _text = new() { AutoSize = false, UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft };
    private readonly LinkLabel _news = new() { AutoSize = true, UseMnemonic = false, Text = UpdateTexts.WhatsNew, TabStop = true };
    private readonly LinkLabel _logs = new() { AutoSize = true, UseMnemonic = false, Text = "Apri i log", TabStop = true };
    private readonly Button _now = NewButton("Aggiorna ora");
    private readonly Button _onExit = NewButton("Alla chiusura");
    private readonly Button _later = NewButton("Più tardi");
    private readonly Button _confirm = NewButton("Aggiorna ora");
    private readonly Button _cancel = NewButton("Annulla");
    private readonly Button _ok = NewButton("OK");
    private readonly ToolTip _tips = new();
    private readonly System.Windows.Forms.Timer _autoHide = new();
    private ThemePalette _palette = ThemeManager.Current;
    private bool _suppressed, _arranging;
    private Font? _bold;

    public UpdateBar()
    {
        Dock = DockStyle.Top;
        Visible = false;
        Height = 44;
        AccessibleName = "Aggiornamento di RdpManager";
        AccessibleRole = AccessibleRole.Alert;
        DoubleBuffered = true;
        ThemeManager.Exclude(this); // colori dello stato, non quelli del tema di base (vedi ApplyTheme)
        Controls.AddRange([_icon, _text, _news, _logs, _now, _onExit, _later, _confirm, _cancel, _ok]);
        foreach (var b in AllButtons)
            b.Visible = false;
        _news.Visible = _logs.Visible = false;

        _tips.SetToolTip(_now, "Chiude RdpManager, installa e lo riapre con le stesse sessioni");
        _tips.SetToolTip(_onExit, "Installa quando chiudi RdpManager, senza riaprirlo");
        _tips.SetToolTip(_later, "Te lo ripropone tra 24 ore o al prossimo avvio");
        _tips.SetToolTip(_confirm, "Chiude le sessioni, installa e riapre RdpManager con le stesse sessioni");

        _now.Click += (_, _) => Chosen?.Invoke(this, UpdateChoice.Now);
        _onExit.Click += (_, _) => Chosen?.Invoke(this, UpdateChoice.OnExit);
        _later.Click += (_, _) => Chosen?.Invoke(this, UpdateChoice.Later);
        _confirm.Click += (_, _) => Confirmed?.Invoke(this, true);
        _cancel.Click += (_, _) => Confirmed?.Invoke(this, false);
        _ok.Click += (_, _) => Dismiss();
        _news.LinkClicked += (_, _) => WhatsNewClicked?.Invoke(this, EventArgs.Empty);
        _logs.LinkClicked += (_, _) => LogsClicked?.Invoke(this, EventArgs.Empty);
        _autoHide.Tick += (_, _) =>
        {
            // Si chiude da sola solo dopo essere stata vista (non mentre la finestra è nell'area di notifica o bloccata).
            if (Visible)
                Dismiss();
        };
    }

    /// <summary>Scelta fatta con uno dei tre pulsanti dell'offerta.</summary>
    public event EventHandler<UpdateChoice>? Chosen;

    /// <summary>Risposta alla conferma con le sessioni aperte (vero = aggiorna).</summary>
    public event EventHandler<bool>? Confirmed;

    public event EventHandler? WhatsNewClicked;
    public event EventHandler? LogsClicked;

    /// <summary>«OK» sulla striscia verde o rossa, o la striscia verde che si chiude da sola.</summary>
    public event EventHandler? Dismissed;

    /// <summary>Il testo della striscia è cambiato (le prove seguono così i passi).</summary>
    public event EventHandler? MessageChanged;

    public UpdateBarState State { get; private set; } = UpdateBarState.Hidden;

    public string Message => _text.Text;

    internal UpdateAnimation Animation => _icon;
    internal bool WhatsNewVisible => _news.Visible;

    /// <summary>Dopo quanto la striscia verde si chiude da sola.</summary>
    internal int AutoHideMilliseconds { get; set; } = 30_000;

    /// <summary>Vero a schermo intero: la striscia non si vede (non sposta le sessioni) ma tiene lo stato e ricompare dopo.</summary>
    public bool Suppressed
    {
        get => _suppressed;
        set
        {
            _suppressed = value;
            RefreshVisible();
        }
    }

    private IEnumerable<Button> AllButtons => [_now, _onExit, _later, _confirm, _cancel, _ok];

    private static Button NewButton(string text) => new()
    {
        Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, UseMnemonic = false, Padding = new Padding(6, 0, 6, 0),
    };

    /// <param name="note">Perché la striscia è tornata all'offerta (null = offerta normale, in grassetto).</param>
    public void ShowOffer(Version available, string? details, string? note = null)
    {
        var text = note is null ? UpdateTexts.Offer(available) : $"{UpdateTexts.Offer(available)}. {note}";
        Display(UpdateBarState.Offer, text, UpdateAnimationMode.Offer, news: true, logs: false, bold: note is null, _now, _onExit, _later);
        _tips.SetToolTip(_text, details);
    }

    public void ShowConfirm(string question) =>
        Display(UpdateBarState.Confirm, question, UpdateAnimationMode.Still, news: false, logs: false, bold: false, _confirm, _cancel);

    public void ShowWorking(string step) =>
        Display(UpdateBarState.Working, step, UpdateAnimationMode.Working, news: false, logs: false, bold: false);

    public void ShowDone(Version current)
    {
        Display(UpdateBarState.Done, UpdateTexts.JustUpdated(current), UpdateAnimationMode.Done, news: true, logs: false, bold: true, _ok);
        _autoHide.Interval = Math.Max(1, AutoHideMilliseconds);
        _autoHide.Start();
    }

    /// <summary>Errore del programma di aggiornamento: il testo intero in un solo paragrafo (va a capo da solo).</summary>
    public void ShowFailed(string message) =>
        Display(UpdateBarState.Failed, OneParagraph(message), UpdateAnimationMode.Failed, news: false, logs: true, bold: false, _ok);

    public void HideBar()
    {
        _autoHide.Stop();
        State = UpdateBarState.Hidden;
        _icon.Mode = UpdateAnimationMode.Still;
        RefreshVisible();
    }

    private void Dismiss()
    {
        HideBar();
        Dismissed?.Invoke(this, EventArgs.Empty);
    }

    internal static string OneParagraph(string text) =>
        string.Join(" ", text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private void Display(UpdateBarState state, string message, UpdateAnimationMode mode, bool news, bool logs, bool bold, params Button[] buttons)
    {
        _autoHide.Stop();
        State = state;
        foreach (var b in AllButtons)
            b.Visible = buttons.Contains(b);
        _news.Visible = news;
        _logs.Visible = logs;
        _tips.SetToolTip(_text, null);
        if (bold)
            _text.Font = _bold ??= new Font(Font, FontStyle.Bold);
        else
            _text.ResetFont(); // quello della finestra (segue i cambi di carattere e di dpi)
        bool changed = _text.Text != message;
        _text.Text = message;
        _icon.Mode = mode;
        Recolor();
        RefreshVisible();
        PerformLayout();
        if (changed)
            MessageChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshVisible()
    {
        Visible = State != UpdateBarState.Hidden && !_suppressed;
        if (Visible)
            PerformLayout();
    }

    /// <summary>Colori del tema (chiamato a ogni cambio di tema): pulsanti come nel resto dell'app, fondo secondo lo stato.</summary>
    public void ApplyTheme(ThemePalette palette)
    {
        _palette = palette;
        foreach (var b in AllButtons)
            ThemeManager.Apply(b);
        Recolor();
    }

    /// <summary>Lato minimo dei pulsanti (bersagli da dito, come nel resto della finestra).</summary>
    public void SetTouchTarget(int min)
    {
        foreach (var b in AllButtons)
            b.MinimumSize = new Size(Math.Max(min, LogicalToDeviceUnits(72)), min);
        PerformLayout();
    }

    private void Recolor()
    {
        var p = _palette;
        var (back, fore) = State switch
        {
            UpdateBarState.Done => (p.GoodBack, p.GoodText),
            UpdateBarState.Failed => (p.BadBack, p.BadText),
            _ => (p.InfoBack, p.InfoText),
        };
        BackColor = back;
        ForeColor = fore;
        _icon.BackColor = back;
        _icon.AccentColor = p.Accent;
        _text.BackColor = back;
        _text.ForeColor = fore;
        foreach (var link in new[] { _news, _logs })
        {
            link.BackColor = back;
            link.LinkColor = link.VisitedLinkColor = p.Accent;
            link.ActiveLinkColor = fore;
        }
        // Il pulsante principale (aggiorna) pieno col colore della selezione nel tema scuro, come nei dialoghi.
        foreach (var primary in new[] { _now, _confirm })
        {
            if (!p.IsDark)
                continue;
            primary.BackColor = p.Highlight;
            primary.ForeColor = p.HighlightText;
            primary.FlatAppearance.BorderColor = p.Highlight;
        }
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        // Linea sottile in fondo che separa la striscia dal contenuto.
        using var pen = new Pen(_palette.Border);
        e.Graphics.DrawLine(pen, 0, Height - 1, Width, Height - 1);
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        var old = _bold;
        _bold = null;
        // Il grassetto in uso si sostituisce prima di eliminarlo (il testo non deve mai restare con un carattere eliminato).
        if (old is not null && ReferenceEquals(_text.Font, old))
            _text.Font = _bold = new Font(Font, FontStyle.Bold);
        old?.Dispose();
        PerformLayout();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        // La striscia verde resta il suo tempo intero da quando si vede (non sparisce appena sbloccata o riaperta dall'area di notifica).
        if (State == UpdateBarState.Done && Visible)
        {
            _autoHide.Stop();
            _autoHide.Start();
        }
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (_arranging || State == UpdateBarState.Hidden)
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

    private static readonly TextFormatFlags MeasureFlags = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl;

    /// <summary>
    /// Icona a sinistra, pulsanti a destra (nell'ordine in cui compaiono), collegamenti prima dei pulsanti e il testo nello
    /// spazio che resta, a capo se serve. Se per il testo resta troppo poco, collegamenti e pulsanti vanno sulla riga sotto.
    /// </summary>
    private void Arrange()
    {
        int padX = LogicalToDeviceUnits(12), padY = LogicalToDeviceUnits(6), gap = LogicalToDeviceUnits(8);
        int iconSide = LogicalToDeviceUnits(32);
        int width = ClientSize.Width;
        var items = new List<Control>();
        items.AddRange(new Control[] { _news, _logs }.Where(c => c.Visible));
        items.AddRange(AllButtons.Where(b => b.Visible));
        var sizes = items.ToDictionary(c => c, c => c.GetPreferredSize(Size.Empty));
        int itemsWidth = items.Sum(c => sizes[c].Width) + gap * Math.Max(0, items.Count - 1);
        int itemsHeight = items.Count == 0 ? 0 : items.Max(c => sizes[c].Height);
        int textLeft = padX + iconSide + gap;
        int minText = LogicalToDeviceUnits(200);
        bool oneRow = items.Count == 0 || width - padX - itemsWidth - gap - textLeft >= minText;
        int textWidth = Math.Max(LogicalToDeviceUnits(80), (oneRow ? width - padX - (items.Count == 0 ? 0 : itemsWidth + gap) : width - padX) - textLeft);
        int textHeight = TextRenderer.MeasureText(_text.Text, _text.Font, new Size(textWidth, int.MaxValue / 2), MeasureFlags).Height + LogicalToDeviceUnits(2);

        int row1 = Math.Max(iconSide, oneRow ? Math.Max(textHeight, itemsHeight) : textHeight);
        int total = padY + row1 + padY + (oneRow ? 0 : itemsHeight + padY);
        if (Height != total)
            Height = total;

        _icon.Bounds = new Rectangle(padX, padY + (row1 - iconSide) / 2, iconSide, iconSide);
        _text.Bounds = new Rectangle(textLeft, padY + (row1 - textHeight) / 2, textWidth, textHeight);
        int x = width - padX - itemsWidth;
        int rowTop = oneRow ? padY : padY + row1 + padY;
        int rowHeight = oneRow ? row1 : itemsHeight;
        foreach (var c in items)
        {
            var s = sizes[c];
            c.Bounds = new Rectangle(Math.Max(oneRow ? textLeft + textWidth + gap : padX, x), rowTop + (rowHeight - s.Height) / 2, s.Width, s.Height);
            x += s.Width + gap;
        }
    }

    // ---------- per le prove ----------

    internal void ClickWhatsNewForTests() => WhatsNewClicked?.Invoke(this, EventArgs.Empty);

    internal void ClickLogsForTests() => LogsClicked?.Invoke(this, EventArgs.Empty);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _autoHide.Dispose();
            _tips.Dispose();
            _bold?.Dispose();
        }
        base.Dispose(disposing);
    }
}
