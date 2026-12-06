using RdpManager.Core;

namespace RdpManager.UI;

/// <summary>
/// «Cambia password…» dell'account di sincronizzazione. La password nuova deve essere scritta due volte uguale (stesse regole
/// minime della registrazione). Con <c>knownCurrentPassword</c> (la provvisoria dell'amministratore, appena usata per
/// accedere) la password attuale non si chiede e la finestra si chiama «Scegli la tua password». Il dialogo si chiude
/// (OK) solo quando il server ha accettato il cambio; se il server rifiuta, il motivo compare in rosso e si può correggere.
/// </summary>
internal sealed class ChangePasswordDialog : TouchForm
{
    /// <summary>Testo quando la rete cade durante il cambio: il server potrebbe averlo già eseguito.</summary>
    internal const string UnknownOutcomeMessage =
        "Non so se il server ha ricevuto il cambio. Se la password vecchia non funziona più, accedi con quella nuova.";

    private readonly SyncService _sync;
    private readonly ISyncDocumentAccess _access;
    private readonly string? _known;
    private readonly TextBox _current = new() { Width = 340, UseSystemPasswordChar = true };
    private readonly Label _currentLabel = new() { Text = "Password attuale", AutoSize = true, Margin = new Padding(3, 8, 3, 0) };
    private readonly TextBox _new = new() { Width = 340, UseSystemPasswordChar = true };
    private readonly TextBox _repeat = new() { Width = 340, UseSystemPasswordChar = true };
    private readonly Label _error = new()
    {
        AutoSize = true, ForeColor = Color.Firebrick, MaximumSize = new Size(360, 0), Margin = new Padding(3, 8, 3, 0), Visible = false,
    };
    private readonly Button _ok;
    private readonly Button _cancel = DialogStyle.Button("Annulla", DialogResult.Cancel);
    private bool _busy;

    public ChangePasswordDialog(SyncService sync, ISyncDocumentAccess access, string? knownCurrentPassword)
    {
        _sync = sync;
        _access = access;
        _known = knownCurrentPassword;
        bool choose = knownCurrentPassword is not null;
        _ok = DialogStyle.Button(choose ? "Scegli password" : "Cambia password");
        DialogStyle.Setup(this, choose ? "Scegli la tua password" : "Cambia password");
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Fill };
        layout.Controls.Add(DialogStyle.Note(choose
            ? "Hai fatto l'accesso con una password provvisoria. Scegli una password tua: la conosci solo tu."
            : "La password nuova vale per l'account su tutti i tuoi PC: dopo il cambio gli altri PC devono accedere con quella nuova.", 360));
        layout.Controls.Add(_currentLabel);
        layout.Controls.Add(_current);
        layout.Controls.Add(new Label { Text = "Password nuova", AutoSize = true, Margin = new Padding(3, 8, 3, 0) });
        layout.Controls.Add(_new);
        layout.Controls.Add(new Label { Text = "Ripeti la password nuova", AutoSize = true, Margin = new Padding(3, 8, 3, 0) });
        layout.Controls.Add(_repeat);
        layout.Controls.Add(DialogStyle.Note(
            "I dati sono cifrati con la password dell'account: il server non la conosce e, se la perdi, non si recupera.", 360));
        layout.Controls.Add(_error);
        Controls.Add(layout);
        Controls.Add(DialogStyle.Buttons(_cancel, _ok));
        AcceptButton = _ok;
        CancelButton = _cancel;

        _currentLabel.Visible = _current.Visible = !choose;
        void Clear(object? s, EventArgs e) => _error.Visible = false;
        _current.TextChanged += Clear;
        _new.TextChanged += Clear;
        _repeat.TextChanged += Clear;
        _ok.Click += async (_, _) => await ConfirmAsync();
        // Mentre il server lavora non si chiude: interrompere a metà lascerebbe l'esito incerto.
        FormClosing += (_, e) =>
        {
            if (_busy)
                e.Cancel = true;
        };
        ThemeManager.Apply(this);
    }

    /// <summary>Per le prove: la casella della password attuale è visibile?</summary>
    internal bool CurrentPasswordVisible => _current.Visible;

    /// <summary>Messaggio sotto i campi (vuoto = nessuno).</summary>
    internal string ErrorText => _error.Visible ? _error.Text : "";

    internal void Fill(string? current, string newPassword, string repeat)
    {
        _current.Text = current ?? "";
        _new.Text = newPassword;
        _repeat.Text = repeat;
    }

    /// <summary>Il motivo per cui i campi non vanno bene, o <c>null</c>.</summary>
    internal string? Problem()
    {
        if (_known is null && string.IsNullOrEmpty(_current.Text))
            return "Scrivi la password attuale.";
        return SyncService.NewPasswordProblem(_new.Text, _repeat.Text);
    }

    /// <summary>Come si dice all'utente il fallimento del cambio.</summary>
    internal static string Explain(Exception ex) => ex switch
    {
        SyncUnreachableException => UnknownOutcomeMessage,
        SyncServerException { Code: "too_many_attempts", RetryAfterSeconds: { } s } =>
            $"Troppi tentativi sbagliati: riprova fra {Math.Max(1, (s + 59) / 60)} minuti.",
        _ => ex.Message,
    };

    /// <summary>OK: controlla i campi, cambia la password e chiude solo se il server l'ha accettata.</summary>
    internal async Task ConfirmAsync()
    {
        if (_busy)
            return;
        if (Problem() is { } problem)
        {
            ShowError(problem);
            return;
        }
        _busy = true;
        _ok.Enabled = _cancel.Enabled = _current.Enabled = _new.Enabled = _repeat.Enabled = false;
        UseWaitCursor = true;
        _error.ForeColor = SystemColors.GrayText;
        _error.Text = "Cambio la password…";
        _error.Visible = true;
        bool done = false;
        try
        {
            await _sync.ChangePasswordAsync(_access, _known ?? _current.Text, _new.Text);
            done = true;
        }
        catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or ArgumentException
                                       or InvalidOperationException or HttpRequestException or IOException)
        {
            if (!IsDisposed)
                ShowError(Explain(ex));
        }
        finally
        {
            _busy = false;
            if (!IsDisposed)
            {
                UseWaitCursor = false;
                _ok.Enabled = _cancel.Enabled = _current.Enabled = _new.Enabled = _repeat.Enabled = true;
            }
        }
        if (done && !IsDisposed)
        {
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    private void ShowError(string text)
    {
        _error.ForeColor = Color.Firebrick;
        _error.Text = text;
        _error.Visible = true;
    }
}
