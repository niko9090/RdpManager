using RdpManager.Core;

namespace RdpManager.UI;

/// <summary>Account di sincronizzazione: accesso (server, utente, password), stato, «Sincronizza ora», esci.</summary>
internal sealed class SyncAccountDialog : TouchForm
{
    private readonly SyncService _sync;
    private readonly Func<Task<SyncOutcome>> _syncNow;
    private readonly Func<SyncOutcome?> _lastOutcome;
    private readonly TextBox _server = new() { Width = 360 };
    private readonly TextBox _user = new() { Width = 360 };
    private readonly TextBox _password = new() { Width = 360, UseSystemPasswordChar = true };
    private readonly Label _passwordLabel = new() { Text = "Password dell'account", AutoSize = true, Margin = new Padding(3, 8, 3, 0) };
    private readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(380, 0), Margin = new Padding(3, 12, 3, 3) };
    private readonly Button _signIn = new() { Text = "Accedi", AutoSize = true };
    private readonly Button _create = new() { Text = "Registrati", AutoSize = true };
    private readonly Button _syncButton = new() { Text = "Sincronizza ora", AutoSize = true };
    private readonly Button _signOut = new() { Text = "Esci dall'account", AutoSize = true };
    private readonly Button _changePassword = new() { Text = "Cambia password…", AutoSize = true };
    private readonly Func<IWin32Window, string?, bool>? _changePasswordFlow;
    private readonly FlowLayoutPanel _temporaryBanner = new()
    {
        AutoSize = true, MaximumSize = new Size(380, 0), WrapContents = true, Visible = false, Padding = new Padding(6),
        Margin = new Padding(3, 10, 3, 0), BackColor = Color.FromArgb(255, 244, 191),
    };
    private readonly Button _chooseOwn = new() { Text = "Scegli la tua password…", AutoSize = true };
    private readonly Func<Task<string>>? _afterSignIn;
    private readonly Func<string, Task>? _importFile;
    private readonly Button _import = new() { Text = "Importa configurazione…", AutoSize = true };
    private string? _registrationCode;
    private bool _busy;

    public SyncAccountDialog(SyncService sync, Func<Task<SyncOutcome>> syncNow, Func<SyncOutcome?> lastOutcome,
        Func<Task<string>>? afterSignIn = null, Func<string, Task>? importFile = null,
        Func<IWin32Window, string?, bool>? changePassword = null)
    {
        _changePasswordFlow = changePassword;
        _importFile = importFile;
        _afterSignIn = afterSignIn;
        _sync = sync;
        _syncNow = syncNow;
        _lastOutcome = lastOutcome;

        Text = "Account e sincronizzazione";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(10);
        Font = SystemFonts.MessageBoxFont ?? Font;

        var close = new Button { Text = "Chiudi", DialogResult = DialogResult.Cancel, AutoSize = true };
        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Dock = DockStyle.Fill };
        void Row(string label, Control c)
        {
            layout.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(3, 8, 3, 0) });
            layout.Controls.Add(c);
        }
        layout.Controls.Add(new Label
        {
            Text = "Con lo stesso account, tutti i tuoi PC vedono le stesse connessioni, cartelle e profili di credenziali.\n"
                   + "I dati sono cifrati su questo PC con la password dell'account: il server non li legge e,\n"
                   + "se perdi la password, non si recuperano.",
            AutoSize = true,
        });
        Row("Indirizzo del server (quello del tuo server, per esempio https://vpn.example.com:8443)", _server);
        Row("Nome utente", _user);
        layout.Controls.Add(_passwordLabel);
        layout.Controls.Add(_password);
        var buttons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 10, 0, 0) };
        buttons.Controls.AddRange([_signIn, _create, _syncButton, _changePassword, _signOut, _import]);
        layout.Controls.Add(buttons);
        _temporaryBanner.Controls.Add(new Label
        {
            Text = "Stai usando una password provvisoria: sceglierne una tua", AutoSize = true, MaximumSize = new Size(360, 0),
            ForeColor = Color.Black, Margin = new Padding(0, 0, 0, 4),
        });
        _temporaryBanner.Controls.Add(_chooseOwn);
        layout.Controls.Add(_temporaryBanner);
        layout.Controls.Add(_status);
        var bottom = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Right };
        bottom.Controls.Add(close);
        layout.Controls.Add(bottom);
        Controls.Add(layout);
        CancelButton = close;
        AcceptButton = _signIn;

        _signIn.Click += async (_, _) => await SignInAsync(create: false);
        _create.Click += async (_, _) => await SignInAsync(create: true);
        _syncButton.Click += async (_, _) => await SyncNowAsync();
        _signOut.Click += async (_, _) => await SignOutAsync();
        _changePassword.Click += (_, _) => ChangePassword(null);
        _chooseOwn.Click += (_, _) => ChangePassword(SavedPassword());
        _import.Click += (_, _) => ImportConfig();

        _server.Text = sync.State.ServerUrl;
        _user.Text = sync.State.Username;
        if (!sync.SignedIn && ClientConfig.FindDefault() is { } found)
            Apply(found);
        Refresh_();
    }

    private void Refresh_()
    {
        bool inside = _sync.SignedIn;
        _server.Enabled = _user.Enabled = !inside && !_busy;
        _password.Visible = _passwordLabel.Visible = !inside;
        _password.Enabled = !_busy;
        _signIn.Visible = _create.Visible = _import.Visible = !inside;
        _syncButton.Visible = _signOut.Visible = inside;
        _changePassword.Visible = inside && _changePasswordFlow is not null;
        _temporaryBanner.Visible = inside && _changePasswordFlow is not null && _sync.State.MustChangePassword;
        _signIn.Enabled = _create.Enabled = _import.Enabled = _syncButton.Enabled = _signOut.Enabled = !_busy;
        _changePassword.Enabled = _chooseOwn.Enabled = !_busy;
        AcceptButton = inside ? _syncButton : _signIn;
        if (_busy)
            return;
        if (!inside)
        {
            _status.Text = "Non hai fatto l'accesso: la sincronizzazione è spenta.";
            return;
        }
        var text = $"Collegato come «{_sync.State.Username}» su {_sync.State.ServerUrl}.";
        if (_sync.State.LastSyncUtc is { } last)
            text += $"\nUltima sincronizzazione: {last.ToLocalTime():dd/MM/yyyy HH:mm:ss}.";
        if (_lastOutcome() is { Ok: false } bad)
            text += "\n" + bad.Message;
        _status.Text = text;
    }

    private void SetBusy(bool busy, string? text = null)
    {
        _busy = busy;
        UseWaitCursor = busy;
        Refresh_();
        if (busy && text is not null)
            _status.Text = text;
    }

    private static string Explain(Exception ex) => ex switch
    {
        SyncUnreachableException { ServerDown: true } => "Il server è spento o si sta riavviando: riprova fra qualche minuto.",
        SyncUnreachableException => "Il server non risponde. Controlla l'indirizzo e che la VPN sia accesa.",
        SyncServerException { Code: "invalid_credentials" } => "Utente o password sbagliati.",
        SyncServerException { Code: "too_many_attempts", RetryAfterSeconds: { } s } =>
            $"Troppi tentativi sbagliati: riprova fra {Math.Max(1, (s + 59) / 60)} minuti.",
        SyncServerException { Code: "invalid_registration_code" } => "La password del server non è giusta. Controlla di averla scritta uguale (maiuscole e simboli compresi) o chiedila a chi gestisce il server.",
        SyncServerException { Code: "account_exists" } => "Esiste già un account con questo nome: usa «Accedi».",
        SyncServerException { Code: "registration_disabled" } => "Questo server non accetta registrazioni dall'app: chiedi a chi lo gestisce.",
        SyncServerException s => s.Message,
        _ => ex.Message,
    };

    private async Task SignInAsync(bool create)
    {
        if (_busy)
            return;
        SetBusy(true, create ? "Creo l'account…" : "Accedo…");
        try
        {
            if (create)
                await RegisterAsync();
            var typed = _password.Text;
            var signedIn = await _sync.SignInAsync(_server.Text, _user.Text, typed);
            _password.Clear();
            // Password provvisoria dell'amministratore: si sceglie subito la propria (la provvisoria è appena stata usata,
            // non si richiede). Se si annulla, resta la riga gialla con il pulsante.
            if (signedIn.MustChangePassword && _changePasswordFlow is not null)
            {
                SetBusy(false);
                ChangePassword(typed);
                SetBusy(true, "Sincronizzo…");
            }
            SetBusy(true, "Sincronizzo…");
            var outcome = await _syncNow();
            SetBusy(false);
            if (!outcome.Ok)
                _status.Text += "\n" + outcome.Message;
        }
        catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or ArgumentException)
        {
            SetBusy(false);
            _status.Text = Explain(ex);
        }
    }

    /// <summary>
    /// Registrazione con codice (o senza, se il server è aperto). Usa il codice del file di configurazione; se il server
    /// ne vuole uno e non c'è (o è sbagliato) lo chiede all'utente.
    /// </summary>
    private async Task RegisterAsync()
    {
        while (true)
        {
            try
            {
                await _sync.RegisterAsync(_server.Text, _user.Text, _password.Text, _registrationCode);
                return;
            }
            catch (SyncServerException ex) when (ex.Code == "invalid_registration_code")
            {
                SetBusy(false);
                var code = TextPromptDialog.Ask(this, "Registrazione",
                    "Password del server (te la dà chi gestisce il server).\nServe solo la prima volta, per creare il tuo account:", secret: true);
                if (string.IsNullOrWhiteSpace(code))
                    throw new ArgumentException("Registrazione annullata: serve la password del server.");
                _registrationCode = code.Trim();
                SetBusy(true, "Creo l'account…");
            }
        }
    }

    private async void ImportConfig()
    {
        if (_busy)
            return;
        using var open = new OpenFileDialog
        {
            Title = "Importa configurazione",
            Filter = "File di configurazione (*.rdpmconfig;*.json;*.conf)|*.rdpmconfig;*.json;*.conf|Tutti i file (*.*)|*.*",
        };
        if (open.ShowDialog(this) != DialogResult.OK)
            return;
        var path = open.FileName;
        // .rdpmconfig e .conf: import completo (server, VPN, registrazione del PC, accensione), come «Carica file di configurazione».
        if (_importFile is not null && !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            SetBusy(true, "Carico il file di configurazione…");
            try { await _importFile(path); }
            finally { SetBusy(false); }
            _server.Text = _sync.State.ServerUrl.Length > 0 ? _sync.State.ServerUrl : _server.Text;
            if (ClientConfig.FindDefault(exeFolder: "") is { } saved)
                Apply(saved);
            return;
        }
        try
        {
            Apply(ClientConfig.Load(path));
            _status.Text = "Configurazione importata: ora scrivi nome utente e password e premi «Registrati» (o «Accedi»).";
        }
        catch (Exception ex) when (ex is FormatException or FileNotFoundException)
        {
            _status.Text = "Configurazione non importata: " + ex.Message;
        }
    }

    private void Apply(ClientConfig config)
    {
        if (config.ServerUrl.Length > 0)
            _server.Text = config.ServerUrl;
        if (config.RegistrationCode.Length > 0)
            _registrationCode = config.RegistrationCode;
    }

    /// <summary>La password dell'account ricordata su questo PC (per «Scegli la tua password» dopo la provvisoria).</summary>
    private string? SavedPassword() =>
        PasswordProtector.TryUnprotect(_sync.State.ProtectedPassword, out var saved) ? saved : null;

    private void ChangePassword(string? knownCurrent)
    {
        if (_busy || _changePasswordFlow is null)
            return;
        if (_changePasswordFlow(this, knownCurrent))
            _status.Text = "Password cambiata. Gli altri PC dell'account devono accedere con quella nuova.";
        Refresh_();
    }

    private async Task SyncNowAsync()
    {
        if (_busy)
            return;
        SetBusy(true, "Sincronizzo…");
        var outcome = await _syncNow();
        SetBusy(false);
        _status.Text += "\n" + outcome.Message;
    }

    private async Task SignOutAsync()
    {
        if (_busy)
            return;
        if (MessageBox.Show(this, "Uscire dall'account? Le connessioni di questo PC restano dove sono, ma non si sincronizzano più.",
                "Account", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        SetBusy(true, "Esco…");
        await _sync.SignOutAsync();
        SetBusy(false);
    }
}
