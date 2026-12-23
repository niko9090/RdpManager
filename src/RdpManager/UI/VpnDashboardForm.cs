using RdpManager.Core;

namespace RdpManager.UI;

/// <summary>
/// Menu «Plancia»: i PC della VPN con il riepilogo «N di M in linea», la ricerca, il nome scelto dall'utente (e il nome
/// vero del PC), IP, stato (cerchio verde o grigio) e ultimo contatto: gli stessi dati della pagina web /vpn del server.
/// Si aggiorna da sola ogni 30 secondi finché è aperta. Da ogni PC si apre il desktop remoto, si inviano file e lo si
/// rinomina: i PC del proprio account cambiano nome sul server (lo vedono tutti i PC dell'account), per quelli degli altri
/// si sceglie il nome da mostrare, che è il nome della connessione nella cartella marshmelloVPN, sincronizzato con gli altri PC.
/// Con il gestore dei trasferimenti, sotto l'elenco c'è «Trasferimenti» (<see cref="VpnTransfersPanel"/>): i file inviati e
/// ricevuti, a pezzi, con pausa, ripresa e annulla. «Amministrazione» apre nel browser la plancia web del server con
/// l'accesso già fatto (<see cref="VpnWebAdmin"/>); senza account o con la VPN spenta è spento, e il suggerimento dice perché.
/// L'elenco si vede solo con la VPN accesa: spenta, al suo posto c'è il messaggio, e sotto la riga della VPN di questo PC
/// col pulsante per accenderla.
/// </summary>
internal sealed class VpnDashboardForm : TouchForm
{
    private readonly Func<bool> _signedIn;
    private readonly Func<CancellationToken, Task<IReadOnlyList<VpnDashboardDevice>>> _load;
    private readonly Action<string, string> _open;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<string, string, CancellationToken, Task>? _sendFile;
    private readonly Func<IReadOnlyDictionary<string, string>> _names;
    private readonly Func<VpnDashboardRow, string, bool>? _rename;
    private readonly VpnTransferManager? _transfers;

    private readonly ListView _list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false,
        BorderStyle = BorderStyle.None,
    };
    private readonly Label _summary = new() { AutoSize = true, Font = new Font(SystemFonts.MessageBoxFont!.FontFamily, 12f, FontStyle.Bold), Margin = new Padding(0, 6, 0, 0) };
    private readonly TextBox _search = new() { Width = 260, PlaceholderText = "Cerca per nome, IP o proprietario" };
    private readonly Label _message = new() { Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(820, 0), Padding = new Padding(0, 4, 0, 8) };
    private readonly Button _refresh = DialogStyle.Button("Aggiorna");
    private readonly Button _admin = DialogStyle.Button(VpnWebAdmin.ButtonText);
    private readonly ToolTip _tips = new();
    private bool _openingAdmin;
    private bool _adminHintShown;
    private readonly Button _renameButton = DialogStyle.Button("Rinomina…");
    private readonly Button _openRdp = DialogStyle.Button("Apri desktop remoto");
    private readonly Button _sendFileButton = DialogStyle.Button("Invia file…");
    private readonly Button _close = DialogStyle.Button("Chiudi", DialogResult.Cancel);
    private readonly ToolStripMenuItem _miOpen = new("Apri desktop remoto");
    private readonly ToolStripMenuItem _miRename = new("Rinomina…");
    private readonly ToolStripMenuItem _miReset = new("Torna al nome originale");
    private readonly ToolStripMenuItem _miSend = new("Invia file…");
    private readonly ToolStripMenuItem _miCopy = new("Copia l'indirizzo IP");
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = VpnDashboardModel.RefreshSeconds * 1000 };
    private readonly CancellationTokenSource _cts = new();
    private bool _loading;
    private Font? _bold;

    public VpnDashboardView Current { get; private set; } = VpnDashboardModel.NotSignedIn();

    /// <summary>
    /// Riga sulla VPN di questo PC (marshmelloVPN collegata / da installare / tunnel integrato) con il pulsante adatto;
    /// null = niente riga (prove). Si rilegge a ogni aggiornamento della Plancia.
    /// </summary>
    internal Func<(string Text, string Button, Action Click)>? LocalVpn { get; init; }

    /// <summary>Vero per i PC del proprio account (il proprietario è nell'elenco); null = nessuno.</summary>
    internal Func<VpnDashboardRow, bool>? IsOwn { get; init; }

    /// <summary>
    /// «Rinomina…» per i PC del proprio account: cambia il nome sul server (lo vedono tutti i PC dell'account); null = solo il
    /// nome locale anche per loro. Un'eccezione è un rifiuto, che il dialogo spiega.
    /// </summary>
    internal Func<VpnDashboardRow, string, CancellationToken, Task>? RenameOnServer { get; init; }

    /// <summary>«Amministrazione»: apre la plancia web del server nel browser e dice com'è andata; null = niente pulsante.</summary>
    internal Func<CancellationToken, Task<VpnWebAdminResult>>? OpenAdmin { get; init; }

    /// <summary>
    /// Una scheda di questo PC è nella VPN adesso (<see cref="SyncService.VpnUp"/>): «Amministrazione» lo guarda dal vivo,
    /// non dall'ultimo elenco. Senza, il pulsante resta spento.
    /// </summary>
    internal Func<bool> VpnUp { get; init; } = () => false;

    /// <summary>Il suggerimento del pulsante «Amministrazione» (spiega perché è spento senza account).</summary>
    internal string AdminHint => _tips.GetToolTip(_admin) ?? "";

    private readonly Label _localVpnText = new() { AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 8, 8, 0) };
    private readonly Button _localVpnButton = DialogStyle.Button("Apri marshmelloVPN");
    private Action? _localVpnClick;

    private void UpdateLocalVpn()
    {
        if (LocalVpn is null)
            return;
        try
        {
            var (text, button, click) = LocalVpn();
            _localVpnText.Text = text;
            _localVpnButton.Text = button;
            _localVpnClick = click;
            _localVpnText.Parent!.Visible = true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _localVpnText.Parent!.Visible = false;
        }
    }

    public VpnDashboardForm(Func<bool> signedIn, Func<CancellationToken, Task<IReadOnlyList<VpnDashboardDevice>>> load,
        Action<string, string> open, Func<DateTimeOffset>? now = null, Func<string, string, CancellationToken, Task>? sendFile = null,
        Func<IReadOnlyDictionary<string, string>>? names = null, Func<VpnDashboardRow, string, bool>? rename = null,
        VpnTransferManager? transfers = null)
    {
        _signedIn = signedIn;
        _load = load;
        _open = open;
        _transfers = transfers;
        _sendFile = sendFile ?? (transfers is null ? null : (_, _, _) => Task.CompletedTask);
        _names = names ?? (() => new Dictionary<string, string>());
        _rename = rename;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        DialogStyle.Setup(this, "Plancia marshmelloVPN", resizable: true);
        ShowInTaskbar = true;
        Size = new Size(900, 540);
        MinimumSize = new Size(620, 320);

        foreach (var (text, width) in new[] { ("Nome", 220), ("Nome del PC", 170), ("IP nella VPN", 120), ("Stato", 100), ("Ultimo contatto", 150) })
            _list.Columns.Add(text, width);
        _list.SmallImageList = StatusImages();

        _sendFileButton.Visible = _sendFile is not null;
        _miSend.Visible = _sendFile is not null;
        _list.ContextMenuStrip = new ContextMenuStrip();
        _list.ContextMenuStrip.Items.AddRange([_miOpen, _miRename, _miReset, _miSend, new ToolStripSeparator(), _miCopy]);
        _list.ContextMenuStrip.Opening += (_, e) => e.Cancel = SelectedRow is null;
        _list.SelectedIndexChanged += (_, _) => UpdateButtons();
        _list.DoubleClick += (_, _) => OpenSelected();
        _list.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.F2) await RenameAsync();
            else if (e.KeyCode == Keys.Enter) OpenSelected();
        };
        _openRdp.Click += (_, _) => OpenSelected();
        _miOpen.Click += (_, _) => OpenSelected();
        _renameButton.Click += async (_, _) => await RenameAsync();
        _miRename.Click += async (_, _) => await RenameAsync();
        _miReset.Click += (_, _) => { if (SelectedRow is { } row) ApplyName(row, ""); };
        _miCopy.Click += (_, _) => { if (SelectedRow is { } row) Clipboard.SetText(row.Address); };
        _sendFileButton.Click += async (_, _) => await SendFileAsync();
        _miSend.Click += async (_, _) => await SendFileAsync();
        _refresh.Click += async (_, _) => await RefreshAsync();
        _admin.Click += async (_, _) => await OpenAdminAsync();
        _close.Click += (_, _) => Close();
        _search.TextChanged += (_, _) => Fill();

        // In cima: riepilogo a sinistra, ricerca a destra.
        var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Padding = new Padding(0, 0, 0, 6) };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.Controls.Add(_summary, 0, 0);
        top.Controls.Add(_search, 1, 0);

        // Da destra a sinistra: «Amministrazione» accanto ad «Aggiorna», i comandi che riguardano tutti i PC.
        var buttons = DialogStyle.Buttons(_refresh, _admin, _renameButton, _sendFileButton, _openRdp, _close);
        buttons.Dock = DockStyle.Bottom;
        // Un pulsante spento non riceve il mouse (va al pannello) e il suo suggerimento non si vedrebbe: lo mostra il pannello.
        buttons.MouseMove += (_, e) => ShowDisabledAdminHint(buttons, e.Location);
        buttons.MouseLeave += (_, _) => HideDisabledAdminHint(buttons);
        // Sotto i pulsanti della Plancia: la VPN di questo PC (si mostra solo se MainForm collega LocalVpn).
        var local = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, WrapContents = false, Visible = false, Padding = new Padding(0, 4, 0, 0) };
        local.Controls.Add(_localVpnText);
        local.Controls.Add(_localVpnButton);
        _localVpnButton.Click += (_, _) => _localVpnClick?.Invoke();
        Controls.Add(_list);
        Controls.Add(_message);
        Controls.Add(top);
        if (transfers is not null)
            Controls.Add(TransfersPanel = new VpnTransfersPanel(transfers, _now));
        Controls.Add(local);
        Controls.Add(buttons);
        CancelButton = _close;
        UpdateButtons();

        _timer.Tick += async (_, _) => await RefreshAsync();
        Shown += async (_, _) =>
        {
            await RefreshAsync();
            _timer.Start();
        };
        FormClosed += (_, _) =>
        {
            _timer.Stop();
            _timer.Dispose();
            _tips.Dispose();
            _cts.Cancel();
        };
    }

    /// <summary>Cerchi dello stato: 0 = in linea (verde), 1 = non in linea (grigio).</summary>
    private static ImageList StatusImages()
    {
        var images = new ImageList { ImageSize = new Size(16, 16), ColorDepth = ColorDepth.Depth32Bit };
        foreach (var color in new[] { UiColors.Connected, UiColors.Unreachable })
        {
            var bmp = new Bitmap(16, 16);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using var brush = new SolidBrush(color);
                g.FillEllipse(brush, 3, 3, 10, 10);
            }
            images.Images.Add(bmp);
        }
        return images;
    }

    /// <summary>Gli indirizzi di questo PC nella VPN, per riconoscerlo nell'elenco (le prove ne danno di finti).</summary>
    internal Func<IReadOnlyCollection<string>> ThisPcAddresses { get; set; } = VpnThisDevice.VpnAddresses;

    private VpnDashboardRow? SelectedRow => _list.SelectedItems.Count == 1 ? _list.SelectedItems[0].Tag as VpnDashboardRow : null;

    private void UpdateButtons()
    {
        var row = SelectedRow;
        // questo PC: niente desktop remoto né file verso sé stesso (restano rinomina e copia)
        _openRdp.Enabled = _miOpen.Enabled = row is not null && !row.IsThisPc && VpnDashboardView.CanOpen(row);
        _sendFileButton.Enabled = _miSend.Enabled = row is not null && !row.IsThisPc && !_sending;
        _renameButton.Enabled = _miRename.Enabled = row is not null && (RenamesOnServer(row) || (_rename is not null && row.Key.Length > 0));
        _miReset.Enabled = _rename is not null && row is { IsRenamed: true };
        _miCopy.Enabled = row is { Address.Length: > 0 };
        UpdateAdmin();
    }

    /// <summary>
    /// «Amministrazione»: c'è se MainForm la collega, si usa solo con l'account, con una scheda di questo PC nella VPN
    /// (<see cref="VpnUp"/>, guardata adesso) e non mentre si sta aprendo. Con la VPN su e il server che non risponde
    /// resta acceso.
    /// </summary>
    private void UpdateAdmin()
    {
        var signedIn = _signedIn();
        var vpnUp = VpnUp();
        _admin.Visible = OpenAdmin is not null;
        _admin.Enabled = OpenAdmin is not null && VpnWebAdmin.CanOpen(signedIn, vpnUp) && !_openingAdmin;
        _tips.SetToolTip(_admin, VpnWebAdmin.Hint(signedIn, vpnUp));
    }

    private void ShowDisabledAdminHint(Control panel, Point at)
    {
        if (_admin.Visible && !_admin.Enabled && _admin.Bounds.Contains(at))
        {
            if (_adminHintShown)
                return;
            _tips.Show(AdminHint, panel, at.X, at.Y + 20, 5000);
            _adminHintShown = true;
        }
        else
        {
            HideDisabledAdminHint(panel);
        }
    }

    private void HideDisabledAdminHint(Control panel)
    {
        if (!_adminHintShown)
            return;
        _tips.Hide(panel);
        _adminHintShown = false;
    }

    /// <summary>«Amministrazione»: la plancia web si apre nel browser; l'esito (anche un errore) va sotto l'elenco.</summary>
    private async Task OpenAdminAsync()
    {
        if (OpenAdmin is null || _openingAdmin || !VpnWebAdmin.CanOpen(_signedIn(), VpnUp()))
        {
            UpdateAdmin();
            return;
        }
        _openingAdmin = true;
        UpdateAdmin();
        try
        {
            var result = await OpenAdmin(_cts.Token);
            if (!IsDisposed && result.Message.Length > 0)
                ShowTransferNotice(result.Message, result.IsError);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
        }
        finally
        {
            _openingAdmin = false;
            if (!IsDisposed)
                UpdateAdmin();
        }
    }

    private void OpenSelected()
    {
        // Il nome del PC nella VPN, non quello mostrato: serve a trovare la connessione salvata per quel PC.
        if (SelectedRow is { IsThisPc: false } row && VpnDashboardView.CanOpen(row))
            _open(row.Device, row.Address);
    }

    /// <summary>Il PC è del proprio account e «Rinomina…» va sul server.</summary>
    private bool RenamesOnServer(VpnDashboardRow row) =>
        RenameOnServer is not null && row.DeviceName.Length > 0 && IsOwn?.Invoke(row) == true;

    /// <summary>
    /// «Rinomina…» (anche F2). PC del proprio account: il nome cambia sul server, per tutto l'account. PC degli altri: il nome
    /// da mostrare solo per questo account (vuoto = il nome originale).
    /// </summary>
    private async Task RenameAsync()
    {
        if (SelectedRow is not { } row)
            return;
        if (RenamesOnServer(row))
        {
            await RenameOnServerAsync(row);
            return;
        }
        if (_rename is null || row.Key.Length == 0)
            return;
        var name = TextPromptDialog.Ask(this, "Rinomina PC", $"Nome da mostrare per «{row.Device}» (vuoto = nome originale):", row.Name);
        if (name is not null)
            ApplyName(row, name);
    }

    private async Task RenameOnServerAsync(VpnDashboardRow row)
    {
        string newName;
        using (var dlg = new VpnRenameDialog(row, (name, ct) => RenameOnServer!(row, name, ct)))
        {
            if (dlg.ShowDialog(this) != DialogResult.OK || IsDisposed)
                return;
            newName = dlg.NewName;
        }
        // Subito il nome nuovo nell'elenco (l'indirizzo non cambia, la selezione resta), poi l'elenco si rilegge dal server.
        Current = VpnDashboardModel.WithNames(VpnDashboardModel.WithRenamedDevice(Current, row.Device, newName), _names());
        Fill(row.Address);
        await RefreshAsync();
        if (IsDisposed || Current.Status != VpnDashboardStatus.Ok)
            return;
        _message.ForeColor = SystemColors.ControlText;
        _message.Text = $"«{row.Device}» ora si chiama «{newName}» per tutto l'account.";
        _message.Visible = true;
    }

    private void ApplyName(VpnDashboardRow row, string name)
    {
        if (_rename is null || !_rename(row, name))
            return;
        Current = VpnDashboardModel.WithNames(Current, _names());
        Fill(row.Address);
    }

    private bool _sending;

    /// <summary>«Trasferimenti» (null senza gestore).</summary>
    internal VpnTransfersPanel? TransfersPanel { get; }

    /// <summary>Un messaggio dei trasferimenti (inviato, salvato, errore) sotto l'elenco, mentre la Plancia è aperta.</summary>
    internal void ShowTransferNotice(string text, bool error = false)
    {
        if (IsDisposed)
            return;
        _message.ForeColor = error ? Color.Firebrick : SystemColors.ControlText;
        _message.Text = text;
        _message.Visible = true;
    }

    /// <summary>Per le prove: «Invia file…» col file già scelto.</summary>
    internal Func<string, string?>? PickFileForTests { get; set; }

    /// <summary>
    /// «Invia file…»: sceglie il file e lo manda al PC selezionato. Con i trasferimenti comincia l'invio a pezzi e
    /// l'avanzamento è in «Trasferimenti»; senza, aspetta la fine e dice com'è andata sotto l'elenco.
    /// </summary>
    private async Task SendFileAsync()
    {
        if (_sendFile is null || _sending || SelectedRow is not { } row)
            return;
        string path;
        if (PickFileForTests is { } pick)
        {
            if (pick(row.Name) is not { } chosen)
                return;
            path = chosen;
        }
        else
        {
            using var dlg = new OpenFileDialog { Title = $"Invia a {row.Name}", CheckFileExists = true };
            if (dlg.ShowDialog(this) != DialogResult.OK)
                return;
            path = dlg.FileName;
        }
        if (_transfers is not null)
        {
            try
            {
                _transfers.Send(row.Device, row.Name, path);
                ShowTransferNotice(VpnTransferText.SendStarted(row.Name, Path.GetFileName(path)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ShowTransferNotice(VpnFileModel.SendError(ex), error: true);
            }
            return;
        }
        _sending = true;
        UpdateButtons();
        _message.ForeColor = SystemColors.ControlText;
        _message.Text = $"Invio di «{Path.GetFileName(path)}» a {row.Name}…";
        try
        {
            await _sendFile(row.Device, path, _cts.Token);
            if (!IsDisposed)
                _message.Text = VpnFileModel.SentText(row.Name, Path.GetFileName(path));
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or InvalidOperationException
                                       or HttpRequestException or IOException or UnauthorizedAccessException)
        {
            if (!IsDisposed)
            {
                _message.ForeColor = Color.Firebrick;
                _message.Text = VpnFileModel.SendError(ex);
            }
        }
        finally
        {
            _sending = false;
            if (!IsDisposed)
                UpdateButtons();
        }
    }

    public async Task RefreshAsync()
    {
        if (_loading || IsDisposed)
            return;
        UpdateLocalVpn();
        _loading = true;
        _refresh.Enabled = false;
        try
        {
            VpnDashboardView view;
            if (!_signedIn())
            {
                view = VpnDashboardModel.NotSignedIn();
            }
            else
            {
                try
                {
                    view = VpnDashboardModel.MarkThisPc(VpnDashboardModel.FromDevices(await _load(_cts.Token), _now(), _names()), ThisPcAddresses());
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is VpnListNeedsVpnException or SyncServerException or SyncUnreachableException
                                               or InvalidOperationException or HttpRequestException or IOException)
                {
                    view = VpnDashboardModel.FromError(ex);
                }
            }
            if (!IsDisposed)
                Show(view);
        }
        finally
        {
            _loading = false;
            if (!IsDisposed)
                _refresh.Enabled = true;
        }
    }

    private void Show(VpnDashboardView view)
    {
        Current = view;
        Fill();
        _message.Text = view.Message;
        _message.Visible = view.Message.Length > 0;
        // «Solo con la VPN accesa» non è un errore: lo si accende col pulsante della VPN di questo PC, qui sotto.
        _message.ForeColor = view.Status is VpnDashboardStatus.Ok or VpnDashboardStatus.Empty or VpnDashboardStatus.VpnOff
            ? SystemColors.ControlText
            : Color.Firebrick;
    }

    /// <summary>Riempie l'elenco con le righe che passano la ricerca, mantenendo la selezione.</summary>
    private void Fill(string? select = null)
    {
        var selected = select ?? SelectedRow?.Address;
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var row in Current.Rows.Where(r => VpnDashboardModel.Matches(r, _search.Text)))
        {
            var item = new ListViewItem([row.IsThisPc ? row.Name + "  (questo PC)" : row.Name, row.IsRenamed ? row.DeviceName : "", row.Address, row.StateText, row.LastContactText])
            {
                Tag = row, ImageIndex = row.Connected ? 0 : 1, ToolTipText = row.Owner is { } o ? "Proprietario: " + o : "",
            };
            item.Font = _bold ??= new Font(_list.Font, FontStyle.Bold);
            item.UseItemStyleForSubItems = false;
            for (int i = 1; i < item.SubItems.Count; i++)
                item.SubItems[i].ForeColor = row.Connected ? _list.ForeColor : SystemColors.GrayText;
            if (!row.Connected)
                item.ForeColor = SystemColors.GrayText;
            item.Selected = row.Address == selected;
            _list.Items.Add(item);
        }
        _list.EndUpdate();
        _list.ShowItemToolTips = true;
        _summary.Text = VpnDashboardModel.Summary(Current);
        UpdateButtons();
    }
}
