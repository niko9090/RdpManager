using RdpManager.Core;

namespace RdpManager.UI;

/// <summary>Menu «Plancia» (prima di Aiuto) (codice a parte per non toccare MainForm.Vpn.cs).</summary>
public sealed partial class MainForm
{
    private VpnDashboardForm? _vpnDashboard;

    /// <summary>«Amministrazione» della Plancia: la plancia web si apre nel browser predefinito.</summary>
    private static readonly IUrlOpener VpnWebAdminBrowser = new ShellUrlOpener();
    private readonly Dictionary<string, RdpConnection> _vpnDashboardConnections = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Ruolo «Gestore VPN» (impostato da Program): appena la finestra è visibile si apre la plancia, in primo piano.</summary>
    internal bool OpenVpnDashboardOnStart { get; set; }

    private void RunRoleStartup()
    {
        if (!OpenVpnDashboardOnStart)
            return;
        OpenVpnDashboardOnStart = false;
        ShowVpnDashboard();
    }

    internal void ShowVpnDashboard()
    {
        if (_vpnDashboard is { IsDisposed: false } open)
        {
            open.Activate();
            return;
        }
        _vpnDashboard = new VpnDashboardForm(() => _sync.SignedIn, async ct =>
            {
                var devices = await _sync.GetVpnDevicesAsync(ct);
                if (VpnFolder.MigrateLegacyNames(_doc, devices))
                    SaveConnections();
                return devices;
            }, OpenVpnDashboardPc,
            names: () => VpnFolder.CustomNames(_doc), rename: RenameVpnPc, transfers: _transfers)
        {
            LocalVpn = LocalVpnInfo,
            IsOwn = row => _sync.IsOwnVpnDevice(row.Owner),
            RenameOnServer = RenameVpnPcOnServerAsync,
            OpenAdmin = ct => _sync.OpenVpnWebAdminAsync(VpnWebAdminBrowser, ct),
            VpnUp = () => _sync.VpnUp,
        };
        _vpnDashboard.FormClosed += (_, _) => _vpnDashboard = null;
        _vpnDashboard.Show(this);
    }

    /// <summary>
    /// «Rinomina…» della Plancia per un PC del proprio account: il nome cambia sul server, quindi lo vedono tutti i PC
    /// dell'account (Plancia, cartella marshmelloVPN, marshmelloVPN). La connessione del PC nella cartella lo prende subito,
    /// con le sue credenziali e impostazioni. Gli errori del server arrivano al dialogo, che li spiega.
    /// </summary>
    private async Task RenameVpnPcOnServerAsync(VpnDashboardRow row, string name, CancellationToken ct)
    {
        var renamed = await _sync.RenameVpnDeviceAsync(row.Device, name, ct);
        AppLog.Default?.Info($"PC della VPN rinominato sul server: {row.Device} → {renamed.Name}");
        if (IsDisposed)
            return;
        if (VpnFolder.RenameDevice(_doc, row.Device, renamed.Name, renamed.Address))
        {
            SaveConnections();
            RefreshTree();
            UpdateSessionTitles(); // le schede già aperte di quel PC prendono subito il nome nuovo
        }
    }

    /// <summary>
    /// «Rinomina…» della Plancia per i PC degli altri account (o se il server non dice di chi è il PC): il nome va sulla
    /// connessione del PC nella cartella marshmelloVPN (sincronizzata), così si vede su tutti i PC dell'account, nell'elenco
    /// e nella barra della sessione.
    /// </summary>
    private bool RenameVpnPc(VpnDashboardRow row, string name)
    {
        if (!VpnFolder.Rename(_doc, row.Device, name, row.Address))
            return false;
        SaveConnections();
        RefreshTree();
        UpdateSessionTitles(); // le schede già aperte di quel PC prendono subito il nome nuovo
        return true;
    }

    /// <summary>
    /// Apre il desktop remoto verso l'IP VPN del PC <paramref name="name"/> con la connessione salvata per quel PC (anche se
    /// salvata col nome del PC o con l'IP di casa, vedi <see cref="VpnPcConnection.Find"/>), credenziali comprese; se non
    /// ce n'è nessuna ne tiene una temporanea.
    /// </summary>
    private void OpenVpnDashboardPc(string name, string address)
    {
        var saved = VpnPcConnection.Find(_doc.Connections, name, address);
        // Trovata per nome: è una copia verso l'IP della VPN (sempre con lo stesso Id). Se è già aperta si torna alla sua scheda.
        if (saved is { } copy && _doc.Find(copy.Id) is null)
            saved = AllViews.FirstOrDefault(v => v.Connection.Id == copy.Id)?.Connection ?? copy;
        if (saved is null && !_vpnDashboardConnections.TryGetValue(address, out saved))
        {
            saved = new RdpConnection { Name = name, Host = address };
            _vpnDashboardConnections[address] = saved;
        }
        OpenSession(saved);
    }
}
