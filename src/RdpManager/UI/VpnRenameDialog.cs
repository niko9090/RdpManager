using RdpManager.Core;

namespace RdpManager.UI;

/// <summary>
/// «Rinomina…» della Plancia per un PC del proprio account: il nome nuovo va sul server, quindi lo vedono tutti i PC
/// dell'account. Il nome si controlla subito con le regole del server; se il server lo rifiuta (nome già usato, PC non
/// dell'account, server spento…) il motivo compare in rosso nel dialogo, che resta aperto per correggere e riprovare.
/// </summary>
internal sealed class VpnRenameDialog : TouchForm
{
    private readonly Func<string, CancellationToken, Task> _rename;
    private readonly TextBox _name = new() { Width = 340, MaxLength = VpnDashboardModel.MaxDeviceNameLength };
    private readonly Label _error = new()
    {
        AutoSize = true, ForeColor = Color.Firebrick, MaximumSize = new Size(360, 0), Margin = new Padding(3, 6, 3, 0), Visible = false,
    };
    private readonly Button _ok = DialogStyle.Button("Rinomina");
    private readonly Button _cancel = DialogStyle.Button("Annulla", DialogResult.Cancel);
    private readonly CancellationTokenSource _cts = new();
    private bool _busy;

    /// <summary>Il nome accettato dal server, senza spazi ai lati (vuoto finché il server non l'ha accettato).</summary>
    public string NewName { get; private set; } = "";

    /// <param name="rename">Rinomina sul server; un'eccezione è un rifiuto da spiegare (<see cref="VpnDashboardModel.RenameError"/>).</param>
    public VpnRenameDialog(VpnDashboardRow row, Func<string, CancellationToken, Task> rename)
    {
        _rename = rename;
        DialogStyle.Setup(this, "Rinomina PC");
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Fill };
        layout.Controls.Add(new Label { Text = $"Nuovo nome di «{row.Device}» nella VPN:", AutoSize = true, MaximumSize = new Size(360, 0) });
        layout.Controls.Add(_name);
        layout.Controls.Add(DialogStyle.Note(
            "Il nome cambia per tutto l'account: lo vedono gli altri PC, la cartella marshmelloVPN e marshmelloVPN. "
            + "Lettere senza accenti, cifre, spazi e i segni . _ - (al massimo 64 caratteri).", 360));
        layout.Controls.Add(_error);
        Controls.Add(layout);
        Controls.Add(DialogStyle.Buttons(_cancel, _ok));
        AcceptButton = _ok;
        CancelButton = _cancel;

        // Si parte dal nome che l'utente vede (se va bene anche per la VPN), altrimenti da quello del PC.
        _name.Text = VpnDashboardModel.DeviceNameProblem(row.Name) is null ? row.Name : row.Device;
        _name.TextChanged += (_, _) => _error.Visible = false;
        _ok.Click += async (_, _) => await ConfirmAsync();
        // Chiuso mentre il server risponde: la risposta non serve più (se il nome è già cambiato, la cartella lo segue da sola).
        FormClosing += (_, _) =>
        {
            if (_busy && DialogResult != DialogResult.OK)
                _cts.Cancel();
        };
        ThemeManager.Apply(this);
    }

    /// <summary>Messaggio in rosso sotto il nome (vuoto = nessuno).</summary>
    internal string ErrorText => _error.Visible ? _error.Text : "";

    /// <summary>OK: controlla il nome, lo manda al server e chiude solo se il server l'ha accettato.</summary>
    internal async Task ConfirmAsync()
    {
        if (_busy)
            return;
        var name = _name.Text.Trim();
        if (VpnDashboardModel.DeviceNameProblem(name) is { } problem)
        {
            ShowError(problem);
            return;
        }
        _busy = true;
        _ok.Enabled = _name.Enabled = false;
        _error.ForeColor = SystemColors.GrayText;
        _error.Text = "Rinomina in corso…";
        _error.Visible = true;
        try
        {
            await _rename(name, _cts.Token);
            NewName = name;
            if (IsDisposed)
                return;
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or InvalidOperationException
                                       or HttpRequestException or IOException)
        {
            if (!IsDisposed)
                ShowError(VpnDashboardModel.RenameError(ex, name));
        }
        finally
        {
            _busy = false;
            if (!IsDisposed)
            {
                _ok.Enabled = _name.Enabled = true;
                if (DialogResult != DialogResult.OK)
                    _name.Focus();
            }
        }
    }

    private void ShowError(string text)
    {
        _error.ForeColor = Color.Firebrick;
        _error.Text = text;
        _error.Visible = true;
    }
}
