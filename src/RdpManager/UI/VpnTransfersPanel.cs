using RdpManager.Core;

namespace RdpManager.UI;

/// <summary>
/// «Trasferimenti» nella Plancia: i file che vanno e vengono dagli altri PC (<see cref="VpnTransferManager"/>). Per ognuno
/// nome e PC, barra, quanto, velocità e tempo che manca, e i pulsanti «Pausa», «Riprendi» e «Annulla». Un trasferimento
/// finito sparisce (il messaggio lo dà chi possiede il gestore). Senza trasferimenti il riquadro non si vede.
/// </summary>
internal sealed class VpnTransfersPanel : Panel
{
    /// <summary>Righe visibili senza scorrere.</summary>
    private const int VisibleRows = 3;

    private readonly VpnTransferManager _manager;
    private readonly Func<DateTimeOffset> _now;
    private readonly Label _title = new() { Text = VpnTransferText.Title, AutoSize = true, Dock = DockStyle.Top, Padding = new Padding(0, 6, 0, 4) };
    private readonly FlowLayoutPanel _rows = new()
    {
        Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
    };
    private readonly Dictionary<string, Row> _byKey = [];
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 1000 };
    private readonly SynchronizationContext? _ui;

    public VpnTransfersPanel(VpnTransferManager manager, Func<DateTimeOffset>? now = null)
    {
        _manager = manager;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        Dock = DockStyle.Bottom;
        Visible = false;
        _title.Font = new Font(_title.Font, FontStyle.Bold);
        Controls.Add(_rows);
        Controls.Add(_title);
        _rows.Resize += (_, _) => FitWidths();
        _tick.Tick += (_, _) => UpdateAll();
        // Il riquadro nascosto non ha ancora una finestra sua (BeginInvoke non va): si passa dal contesto del thread.
        _ui = SynchronizationContext.Current;
        _manager.Changed += OnChanged;
        _manager.Removed += OnRemoved;
        Sync();
    }

    /// <summary>Le righe mostrate (per le prove).</summary>
    internal IReadOnlyList<Row> Rows => [.. _rows.Controls.OfType<Row>()];

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _manager.Changed -= OnChanged;
            _manager.Removed -= OnRemoved;
            _tick.Dispose();
        }
        base.Dispose(disposing);
    }

    private void OnChanged(VpnTransfer t) => Post(() =>
    {
        if (_byKey.TryGetValue(t.Key, out var row))
            row.UpdateFrom(_now());
        else
            Sync();
    });

    private void OnRemoved(VpnTransfer t) => Post(Sync);

    /// <summary>Gli eventi arrivano da altri thread: si passa a quello della finestra.</summary>
    private void Post(Action action)
    {
        if (IsDisposed)
            return;
        void Run()
        {
            if (!IsDisposed)
                action();
        }
        try
        {
            if (_ui is not null)
                _ui.Post(_ => Run(), null);
            else if (IsHandleCreated)
                BeginInvoke(Run);
        }
        catch (InvalidOperationException)
        {
            // finestra in chiusura
        }
    }

    /// <summary>Righe uguali all'elenco del gestore: aggiunge le nuove, toglie le finite.</summary>
    internal void Sync()
    {
        var transfers = _manager.Transfers;
        var keys = transfers.Select(t => t.Key).ToHashSet();
        _rows.SuspendLayout();
        foreach (var gone in _byKey.Where(kv => !keys.Contains(kv.Key)).ToList())
        {
            _byKey.Remove(gone.Key);
            _rows.Controls.Remove(gone.Value);
            gone.Value.Dispose();
        }
        foreach (var t in transfers.Where(t => !_byKey.ContainsKey(t.Key)))
        {
            var row = new Row(t, _manager);
            _byKey[t.Key] = row;
            _rows.Controls.Add(row);
        }
        _rows.ResumeLayout();
        UpdateAll();
        Visible = _byKey.Count > 0;
        if (Visible)
            _tick.Start();
        else
            _tick.Stop();
        FitHeight();
        FitWidths();
    }

    private void UpdateAll()
    {
        var now = _now();
        foreach (var row in _byKey.Values)
            row.UpdateFrom(now);
    }

    private void FitHeight()
    {
        var rowHeight = _byKey.Values.Select(r => r.Height + r.Margin.Vertical).DefaultIfEmpty(0).Max();
        Height = _title.Height + Math.Min(_byKey.Count, VisibleRows) * rowHeight + Padding.Vertical + 4;
    }

    private void FitWidths()
    {
        var width = Math.Max(200, _rows.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 6);
        foreach (var row in _byKey.Values)
            row.Fit(width);
        FitHeight();
    }

    /// <summary>Una riga: testo e barra a sinistra, pulsanti a destra.</summary>
    internal sealed class Row : TableLayoutPanel
    {
        private readonly VpnTransfer _t;
        private readonly Label _name = new() { AutoSize = true, Margin = new Padding(3, 3, 3, 2) };
        private readonly ProgressBar _bar = new() { Anchor = AnchorStyles.Left | AnchorStyles.Right, Height = 14, Minimum = 0, Maximum = 100, Margin = new Padding(3, 0, 3, 2) };
        private readonly Label _status = new() { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 0, 3, 4) };

        public Row(VpnTransfer t, VpnTransferManager manager)
        {
            _t = t;
            ColumnCount = 2;
            RowCount = 3;
            Margin = new Padding(0, 0, 0, 4);
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Pause.Click += (_, _) => manager.Pause(_t);
            Resume.Click += (_, _) => manager.Resume(_t);
            Cancel.Text = VpnTransferText.CancelText(t); // «Rifiuta» per un file in arrivo
            Cancel.Click += async (_, _) =>
            {
                Cancel.Enabled = Pause.Enabled = Resume.Enabled = false;
                await manager.CancelAsync(_t);
            };
            var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0), Anchor = AnchorStyles.Right };
            buttons.Controls.AddRange([Pause, Resume, Cancel]);
            Controls.Add(_name, 0, 0);
            Controls.Add(_bar, 0, 1);
            Controls.Add(_status, 0, 2);
            Controls.Add(buttons, 1, 0);
            SetRowSpan(buttons, 3);
            UpdateFrom(DateTimeOffset.UtcNow);
        }

        public Button Pause { get; } = DialogStyle.Button("Pausa");
        public Button Resume { get; } = DialogStyle.Button("Riprendi");
        public Button Cancel { get; } = DialogStyle.Button("Annulla");
        public string NameText => _name.Text;
        public string StatusText => _status.Text;
        public int Percent => _bar.Value;

        public void UpdateFrom(DateTimeOffset now)
        {
            _name.Text = $"«{_t.Name}» {VpnTransferText.PeerText(_t)}";
            _bar.Value = VpnTransferText.Percent(_t);
            _status.Text = VpnTransferText.Status(_t, now);
            Pause.Visible = !_t.CanResume;
            Pause.Enabled = _t.CanPause;
            Resume.Visible = _t.CanResume;
        }

        /// <summary>Larghezza data dal riquadro; l'altezza segue il testo (che va a capo se serve).</summary>
        public void Fit(int width)
        {
            var text = Math.Max(120, width - Controls.OfType<FlowLayoutPanel>().Sum(b => b.PreferredSize.Width) - 12);
            _name.MaximumSize = _status.MaximumSize = new Size(text, 0);
            Width = width;
            Height = GetPreferredSize(new Size(width, 0)).Height;
        }
    }
}
