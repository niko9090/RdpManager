using RdpManager.Core;
using RdpManager.Vpn;

namespace RdpManager.UI;

/// <summary>
/// Passaggio del tunnel integrato a marshmelloVPN (1.21): controllo all'avvio e ogni qualche ora, voce del menu che
/// cambia a seconda di cosa c'è sul PC, pulsante «Passa a marshmelloVPN» nella vecchia finestra.
/// </summary>
public sealed partial class MainForm
{
    private ToolStripMenuItem _miVpn = null!;
    private readonly ToolStripMenuItem _miVpnState = new() { Enabled = false, Visible = false };
    private readonly System.Windows.Forms.Timer _vpnTransitionTimer = new() { Interval = (int)VpnMigrationTrigger.CheckInterval.TotalMilliseconds };
    private bool _vpnTransitionRunning;

    private static string RdpManagerProgramData =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RdpManager");

    private static void VpnLog(string line) => AppLog.Default?.Info(line);

    /// <summary>La prima volta che il tunnel integrato è stato visto non sano (file dell'utente: la cartella della VPN non è scrivibile).</summary>
    private static string UnhealthyMarkPath => Path.Combine(AppPaths.DataFolder, "vpn-vecchio-non-sano.txt");

    /// <summary>Solo nel programma vero (non nelle prove): il controllo tocca i servizi di Windows.</summary>
    private void InitMarshmelloVpn()
    {
        if (!_backgroundChecks)
            return;
        _vpnTransitionTimer.Tick += async (_, _) => await RunVpnTransitionAsync();
        _vpnTransitionTimer.Start();
        FormClosed += (_, _) => _vpnTransitionTimer.Dispose();
    }

    /// <summary>
    /// Un giro del controllo: se serve chiede al servizio il passaggio a marshmelloVPN (nessuna domanda); se marshmelloVPN
    /// c'è, mette da parte il vecchio profilo e, dopo un passaggio appena fatto, avvia la sua icona e avvisa.
    /// </summary>
    internal async Task RunVpnTransitionAsync()
    {
        if (_vpnTransitionRunning || IsDisposed || _shutdownCts.IsCancellationRequested || !OperatingSystem.IsWindows())
            return;
        _vpnTransitionRunning = true;
        try
        {
            var control = new ScControl();
            var requested = await Task.Run(() => VpnMigrationTrigger.TryRun(control, RdpManagerProgramData, MarshmelloVpnInstall.CommonAppData,
                DateTime.UtcNow, VpnLog, unhealthyMarkPath: UnhealthyMarkPath));
            if (requested)
                _ = FollowUpVpnTakeoverAsync(control); // non si blocca l'avvio (sincronizzazione ecc.) mentre il passaggio lavora
            else
                ApplyVpnTakeover(control);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            VpnLog("Controllo del passaggio a marshmelloVPN non riuscito: " + ex.Message);
        }
        finally
        {
            _vpnTransitionRunning = false;
        }
    }

    /// <summary>Il passaggio dura un minuto o due: si ricontrolla presto per avviare l'icona e avvisare.</summary>
    private async Task FollowUpVpnTakeoverAsync(IVpnServiceControl control)
    {
        try
        {
            for (int i = 0; i < 8 && !MarshmelloVpnInstall.IsInstalled(control); i++)
                await Task.Delay(TimeSpan.FromSeconds(30), _shutdownCts.Token);
            await Task.Delay(TimeSpan.FromSeconds(45), _shutdownCts.Token); // l'importazione aspetta fino a 30 s l'handshake
            ApplyVpnTakeover(control);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            VpnLog("Controllo dopo il passaggio a marshmelloVPN non riuscito: " + ex.Message);
        }
    }

    private void ApplyVpnTakeover(IVpnServiceControl control)
    {
        if (IsDisposed)
            return;
        // Con il gestore dei servizi che non risponde il profilo vecchio non si mette da parte: nel dubbio resta.
        var outcome = VpnClientTakeover.Apply(MarshmelloVpnInstall.ManagesTunnel(control, VpnLog, whenUnknown: false), VpnProfile.DefaultPath,
            File.Exists(MarshmelloVpnInstall.MigratedFile(MarshmelloVpnInstall.CommonAppData)), VpnLog);
        if (outcome.StartTray)
            MarshmelloVpnInstall.StartTray(VpnLog);
        if (outcome.ShowNotice)
        {
            if (_vpn is { IsDisposed: false } old)
                old.Close(); // la vecchia finestra non serve più
            ShowNotice(VpnClientTakeover.Notice);
        }
    }

    /// <summary>Testo della voce del menu Strumenti e riga di stato (marshmelloVPN installata) secondo cosa c'è sul PC.</summary>
    private void UpdateVpnMenu()
    {
        var control = new ScControl();
        var state = MarshmelloVpnInstall.MenuState(control);
        _miVpn.Text = VpnMenuText(state);
        _miVpnState.Visible = state == VpnMenuState.OpenClient;
        if (state == VpnMenuState.OpenClient)
            _miVpnState.Text = "    Stato: " + MarshmelloVpnInstall.DescribeNow(control);
    }

    internal static string VpnMenuText(VpnMenuState state) => state switch
    {
        VpnMenuState.OpenClient => "Apri &marshmelloVPN",
        VpnMenuState.InstallClient => "Scarica e installa &marshmelloVPN…",
        _ => "&marshmelloVPN (WireGuard)…",
    };

    private void OnVpnMenu() => RunVpnAction(MarshmelloVpnInstall.MenuState(new ScControl()));

    internal void RunVpnAction(VpnMenuState state)
    {
        switch (state)
        {
            case VpnMenuState.OldTunnel:
                ShowVpn();
                break;
            case VpnMenuState.OpenClient:
                if (!MarshmelloVpnInstall.StartTray(VpnLog))
                    MessageBox.Show(this, "Non trovo il programma marshmelloVPN: reinstallalo dalla pagina delle release.\n\n" + MarshmelloVpnInstall.ReleasesUrl,
                        "marshmelloVPN", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                break;
            default:
                _ = InstallMarshmelloVpnAsync(this);
                break;
        }
    }

    /// <summary>
    /// «Scarica e installa marshmelloVPN…» (PC senza VPN): scarica installer e SHA256SUMS.txt dagli indirizzi fissi in una
    /// cartella temporanea con la barra di avanzamento (e Annulla), controlla lo SHA256, avvia l'installer con un solo UAC,
    /// poi rileva marshmelloVPN e ne apre l'icona.
    /// </summary>
    internal async Task InstallMarshmelloVpnAsync(IWin32Window owner)
    {
        // Non in %TEMP%: su alcuni PC da lì non si può eseguire nulla (l'installer si fermava con «Accesso negato»).
        var work = MarshmelloVpnInstallFolder;
        var result = await RunMigratorWithProgressAsync(owner, "Installazione di marshmelloVPN", status => new VpnMigrator(
            new HttpMigraDownloader(), new ProcessMigraRunner(elevate: true), work, MarshmelloVpnInstall.CommonAppData, VpnLog)
        {
            InstallOnly = true,
            InstallerArguments = VpnMigrator.InstallArguments,
            ClientDetected = () => MarshmelloVpnInstall.IsInstalled(new ScControl()),
            Status = status,
        });
        TryDeleteDirectory(work);
        if (result is null || IsDisposed)
            return;
        if (result.Success)
        {
            if (!MarshmelloVpnInstall.StartTray(VpnLog))
                VpnLog("marshmelloVPN installata ma l'icona non parte");
            UpdateVpnMenu();
            ShowNotice("marshmelloVPN installata: la trovi nell'area di notifica (carica il file di configurazione dalla sua icona).");
            return;
        }
        MessageBox.Show(owner, result.Message, "marshmelloVPN", MessageBoxButtons.OK, result.Cancelled ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    /// <summary>Dove «Scarica e installa marshmelloVPN…» scarica l'installer: %LOCALAPPDATA%\RdpManager\vpn\installa.</summary>
    internal static string MarshmelloVpnInstallFolder => Path.Combine(AppPaths.DataFolder, "vpn", "installa");

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Esegue il passaggio/installazione mostrando la finestra di avanzamento; null se la finestra non si è potuta aprire.</summary>
    private async Task<VpnMigrationResult?> RunMigratorWithProgressAsync(IWin32Window owner, string title, Func<Action<string, int?>, VpnMigrator> create)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
        using var progress = new VpnDownloadProgressForm(title, cts);
        var migrator = create((text, pct) => progress.Report(text, pct));
        progress.Show(owner);
        try
        {
            return await Task.Run(() => migrator.RunAsync(cts.Token));
        }
        finally
        {
            progress.Close();
        }
    }

    /// <summary>
    /// «Passa a marshmelloVPN» della vecchia finestra: scarica l'installer (indirizzo fisso, SHA256 verificato) e lo avvia con
    /// <c>/MIGRA=1</c> chiedendo una sola volta il permesso di amministratore.
    /// </summary>
    internal async Task SwitchToMarshmelloVpnAsync(IWin32Window owner)
    {
        var work = Path.Combine(AppPaths.DataFolder, "vpn", "migra");
        var result = await RunMigratorWithProgressAsync(owner, "Passaggio a marshmelloVPN", status => new VpnMigrator(
            new HttpMigraDownloader(), new ProcessMigraRunner(elevate: true), work, MarshmelloVpnInstall.CommonAppData, VpnLog)
        {
            InstallerArguments = VpnMigrator.VisibleArguments,
            Status = status,
        });
        if (result is null || IsDisposed)
            return;
        if (result.Success)
        {
            ApplyVpnTakeover(new ScControl());
            MessageBox.Show(owner, "Fatto: la VPN ora è il programma marshmelloVPN, con lo stesso indirizzo.\nSi aggiorna da sola e non si ferma più con gli aggiornamenti di RdpManager.",
                "marshmelloVPN", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        MessageBox.Show(owner, result.Message, "marshmelloVPN", MessageBoxButtons.OK, result.Cancelled ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    /// <summary>Per la Plancia: riga sulla VPN di questo PC e il pulsante giusto.</summary>
    private (string Text, string Button, Action Click) LocalVpnInfo()
    {
        var control = new ScControl();
        var state = MarshmelloVpnInstall.MenuState(control);
        return state switch
        {
            // le parole di marshmelloVPN per Android: «VPN spenta», «Mi collego…», «Non collegato: il server non risponde»
            VpnMenuState.OpenClient => ("Questo PC: " + MarshmelloVpnInstall.PlanciaTextNow(control), "Apri marshmelloVPN", () => RunVpnAction(state)),
            VpnMenuState.InstallClient => ("Su questo PC marshmelloVPN non è installata.", "Scarica e installa marshmelloVPN…", () => RunVpnAction(state)),
            _ => ("Questo PC usa ancora la VPN integrata: passerà da sola a marshmelloVPN.", "marshmelloVPN (WireGuard)…", () => RunVpnAction(state)),
        };
    }
}

/// <summary>Finestrella con la barra di avanzamento e «Annulla» (annulla lo scaricamento; l'installazione, partita, va fino in fondo).</summary>
internal sealed class VpnDownloadProgressForm : TouchForm
{
    private readonly Label _text = new() { AutoSize = true, Text = "Preparazione…", Margin = new Padding(3, 3, 3, 8) };
    private readonly ProgressBar _bar = new() { Width = 360, Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 30 };
    private readonly Button _cancel = DialogStyle.Button("Annulla", DialogResult.Cancel);

    public VpnDownloadProgressForm(string title, CancellationTokenSource cts)
    {
        DialogStyle.Setup(this, title, resizable: false);
        ControlBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _cancel.Click += (_, _) =>
        {
            cts.Cancel();
            _cancel.Enabled = false;
            _text.Text = "Annullamento…";
        };
        var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(10) };
        layout.Controls.Add(_text);
        layout.Controls.Add(_bar);
        layout.Controls.Add(_cancel);
        Controls.Add(layout);
    }

    /// <summary>Da qualunque thread: testo e percentuale (null = barra indeterminata; durante l'installazione non si annulla più).</summary>
    public void Report(string text, int? percent)
    {
        if (IsDisposed || !IsHandleCreated)
            return;
        BeginInvoke(() =>
        {
            if (IsDisposed)
                return;
            _text.Text = percent is { } p ? $"{text} {p}%" : text;
            if (percent is { } v)
            {
                _bar.Style = ProgressBarStyle.Continuous;
                _bar.Value = Math.Clamp(v, 0, 100);
            }
            else
            {
                _bar.Style = ProgressBarStyle.Marquee;
                _cancel.Enabled = false; // installer avviato: si aspetta che finisca
            }
        });
    }
}
