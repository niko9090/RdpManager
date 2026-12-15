using RdpManager.Core;
using RdpManager.Linux.Features;
using RdpManager.Linux.Sessions;
using RdpManager.Linux.ViewModels;
using RdpManager.Linux.ViewModels.Settings;
using RdpManager.Linux.ViewModels.Tools;
using RdpManager.Platform.Linux;
using RdpManager.TestCondivisi;

namespace RdpManager.Linux.Tests;

/// <summary>
/// Linux: un file pronto sul server arriva da solo, senza nessuna domanda, nella cartella delle impostazioni (con la
/// regola dei doppioni), con i pezzi e con la rotta vecchia; alla fine una sola notifica del desktop «Ricevuto … da …».
/// Interfaccia e dialoghi sono finti che fanno fallire la prova se vengono chiamati.
/// </summary>
public sealed class RicezioneSenzaDomandeLinuxTests : IDisposable
{
    private readonly string _dir = Path.Combine(AppPaths.TestRoot!, "ricezione-linux-" + Guid.NewGuid().ToString("N"));

    public RicezioneSenzaDomandeLinuxTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static Exception Dialog(string what) => new Xunit.Sdk.XunitException("nessun dialogo atteso, invece: " + what);

    /// <summary>Le finestre del blocco B: ogni dialogo fa fallire la prova; le notifiche si contano.</summary>
    private sealed class NoDialogsUi : NullShellUi
    {
        public override Task ShowAccountAsync(AccountViewModel account) => throw Dialog("account");
        public override Task ShowVpnAsync(VpnViewModel vpn) => throw Dialog("VPN");
        public override Task ShowVpnDashboardAsync(VpnDashboardViewModel dashboard) => throw Dialog("Plancia");
        public override Task ShowWorkspacesAsync(WorkspacesViewModel workspaces) => throw Dialog("spazi di lavoro");
        public override Task<string?> PickFolderAsync(string title, string? startFolder) => throw Dialog("scelta della cartella: " + title);
        public override Task ShowTextAsync(string title, string text) => throw Dialog("testo: " + title);
        public override Task<string?> AskSecretAsync(string title, string message) => throw Dialog("segreto: " + title);
        public override Task<bool> AskCertificateAsync(CertificatePrompt prompt) => throw Dialog("certificato");
        public override Task<CredentialsAnswer?> AskCredentialsAsync(CredentialsPrompt prompt) => throw Dialog("credenziali");
        public override Task ShowSessionErrorAsync(SessionErrorInfo error) => throw Dialog("errore di sessione");
        public override Task<bool> OfferUpdateAsync(ReleaseInfo release, string currentVersion, bool canInstall = false) => throw Dialog("aggiornamento");
        public override IUpdateProgressView ShowUpdateProgress(ReleaseInfo release) => throw Dialog("avanzamento");
        public override Task ShowUpdateMessageAsync(string title, string message) => throw Dialog("messaggio: " + title);
        public override Task<string?> PickFileAsync(string title, string filterName, params string[] patterns) => throw Dialog("scelta del file: " + title);
        public override Task<SessionTabViewModel?> ShowOverviewAsync(IReadOnlyList<SessionTabViewModel> tabs, SessionTabViewModel? selected) =>
            throw Dialog("panoramica");
    }

    /// <summary>I dialoghi del blocco A: ognuno fa fallire la prova.</summary>
    private sealed class NoDialogs : IDialogService
    {
        public Task<bool> ConfirmAsync(string title, string message) => throw Dialog("conferma: " + message);
        public Task ShowMessageAsync(string title, string message) => throw Dialog("messaggio: " + message);
        public Task<bool> ConfirmDestructiveAsync(string title, string message) => throw Dialog("conferma: " + message);
        public Task<string?> PromptAsync(string title, string label, string initial) => throw Dialog("domanda: " + label);
        public Task<bool> EditConnectionAsync(ConnectionEditViewModel editor) => throw Dialog("modifica della connessione");
        public Task ShowProfilesAsync(ProfilesViewModel profiles) => throw Dialog("profili");
        public Task<bool> ShowSettingsAsync(SettingsViewModel settings) => throw Dialog("impostazioni");
        public Task<bool> ShowAsync(object viewModel) => throw Dialog(viewModel.GetType().Name);
        public Task<string?> PromptSecretAsync(string title, string label) => throw Dialog("segreto: " + label);
        public Task<IReadOnlyList<string>> PickFilesToOpenAsync(string title, string filterName, IReadOnlyList<string> patterns, bool multiple) =>
            throw Dialog("scelta dei file: " + title);
        public Task<string?> PickFolderAsync(string title, string? startFolder) => throw Dialog("scelta della cartella: " + title);
        public Task<string?> PickFileToSaveAsync(string title, string suggestedName, string extension, string filterName) =>
            throw Dialog("salvataggio: " + title);
        public Task<string?> ChooseAsync(string title, string label, IReadOnlyList<string> options, string initial, bool editable) =>
            throw Dialog("scelta: " + label);
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > TimeSpan.FromSeconds(30))
                throw new Xunit.Sdk.XunitException(what);
            await Task.Delay(20);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FilePronto_SiScaricaDaSolo_NellaCartellaScelta_ConUnaSolaNotifica(bool legacy)
    {
        using var server = new FintoServerFileInArrivo { Legacy = legacy };
        var data = new byte[300_000];
        new Random(7).NextBytes(data);
        var id = server.AddFile("PC-CASA", "relazione.pdf", data);
        var arrivals = Path.Combine(_dir, "Ricevuti");
        Directory.CreateDirectory(arrivals);
        File.WriteAllText(Path.Combine(arrivals, "relazione.pdf"), "un altro file con lo stesso nome");
        using var data2 = new TempData();
        var ui = new NoDialogsUi();
        var vm = new MainWindowViewModel(data2.Store, new PlaceholderSessionHost(), new NoDialogs(), new FakeShell())
        {
            Ui = ui,
            VpnFactory = () => new LinuxWireGuard(new RecordingRunner(), Path.Combine(_dir, "RdpManager.conf"), LinuxVpnBackend.NetworkManager),
            UpdateCheck = _ => Task.FromResult(UpdateCheckResult.Unavailable),
        };
        vm.Document.Settings.ReceivedFilesFolder = arrivals;
        await vm.SyncService.SignInAsync(server.Url, "Utente", FintoServerFileInArrivo.Password);

        await vm.CheckIncomingFilesAsync();
        await Until(() => ui.FileReceivedNotices.Count > 0, "il file non è arrivato da solo");
        await Task.Delay(300); // un eventuale secondo avviso avrebbe il tempo di arrivare

        var expected = Path.Combine(arrivals, "relazione (1).pdf");
        Assert.Equal([("Ricevuto «relazione.pdf» da PC-CASA", expected)], ui.FileReceivedNotices);
        Assert.Equal(data, await File.ReadAllBytesAsync(expected));
        Assert.Equal("un altro file con lo stesso nome", await File.ReadAllTextAsync(Path.Combine(arrivals, "relazione.pdf")));
        Assert.Empty(Directory.GetFiles(arrivals, "*.part"));
        Assert.False(server.Has(id));
        Assert.Equal(legacy, server.CallsSnapshot().Contains($"POST v1/vpn/files/{id}/accept"));
        Assert.Empty(vm.Transfers.Transfers);
        vm.Transfers.Dispose();
        vm.SyncService.Dispose();
    }

    [Fact]
    public async Task File_col_lucchetto_preso_da_un_altra_app_si_salta_senza_avvisi_e_poi_arriva()
    {
        using var server = new FintoServerFileInArrivo();
        var id = server.AddFile("PC-CASA", "foto.jpg", [1, 2, 3, 4]);
        using var data = new TempData();
        var ui = new NoDialogsUi();
        var vm = new MainWindowViewModel(data.Store, new PlaceholderSessionHost(), new NoDialogs(), new FakeShell())
        {
            Ui = ui,
            VpnFactory = () => new LinuxWireGuard(new RecordingRunner(), Path.Combine(_dir, "RdpManager.conf"), LinuxVpnBackend.NetworkManager),
            UpdateCheck = _ => Task.FromResult(UpdateCheckResult.Unavailable),
        };
        vm.Document.Settings.ReceivedFilesFolder = _dir;
        await vm.SyncService.SignInAsync(server.Url, "Utente", FintoServerFileInArrivo.Password);
        Directory.CreateDirectory(VpnReceiveLock.DefaultFolder);
        var lockPath = Path.Combine(VpnReceiveLock.DefaultFolder, VpnReceiveLock.FileName(id));

        using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose))
        {
            await vm.CheckIncomingFilesAsync();
            await vm.CheckIncomingFilesAsync();
            Assert.Empty(vm.Transfers.Transfers);
            Assert.Empty(ui.FileReceivedNotices);
            Assert.DoesNotContain($"GET v1/vpn/files/{id}/content", server.CallsSnapshot());
        }

        await vm.CheckIncomingFilesAsync();
        await Until(() => ui.FileReceivedNotices.Count > 0, "il file non è arrivato dopo il lucchetto");
        Assert.Equal([1, 2, 3, 4], await File.ReadAllBytesAsync(Path.Combine(_dir, "foto.jpg")));
        await Until(() => !File.Exists(lockPath), "il lucchetto non si è chiuso dopo done");
        vm.Transfers.Dispose();
        vm.SyncService.Dispose();
    }

    [Fact]
    public async Task Senza_notifiche_del_desktop_lo_dice_la_barra_di_stato()
    {
        using var server = new FintoServerFileInArrivo();
        server.AddFile("PC-CASA", "foto.jpg", [1, 2, 3]);
        using var data = new TempData();
        var ui = new NoDialogsUi { NotificationsAvailable = false };
        var vm = new MainWindowViewModel(data.Store, new PlaceholderSessionHost(), new NoDialogs(), new FakeShell())
        {
            Ui = ui,
            VpnFactory = () => new LinuxWireGuard(new RecordingRunner(), Path.Combine(_dir, "RdpManager.conf"), LinuxVpnBackend.NetworkManager),
            UpdateCheck = _ => Task.FromResult(UpdateCheckResult.Unavailable),
        };
        vm.Document.Settings.ReceivedFilesFolder = _dir;
        await vm.SyncService.SignInAsync(server.Url, "Utente", FintoServerFileInArrivo.Password);

        await vm.CheckIncomingFilesAsync();
        await Until(() => vm.StatusMessage.Contains("foto.jpg"), "nessun avviso nella barra di stato");

        Assert.Contains("Ricevuto «foto.jpg» da PC-CASA", vm.StatusMessage);
        Assert.Single(ui.FileReceivedNotices);
        vm.Transfers.Dispose();
        vm.SyncService.Dispose();
    }

    [Fact]
    public void Impostazioni_cartella_dei_file_in_arrivo_vuota_vuol_dire_download()
    {
        var settings = new AppSettings { ReceivedFilesFolder = "/dati/ricevuti" };
        var page = new FilePageViewModel(settings);
        Assert.Equal("/dati/ricevuti", page.ReceivedFolder);

        page.ReceivedFolder = "   ";
        page.Apply();
        Assert.Null(settings.ReceivedFilesFolder);

        page.ReceivedFolder = " /srv/arrivi ";
        page.Apply();
        Assert.Equal("/srv/arrivi", settings.ReceivedFilesFolder);
        Assert.Null(settings.ForExport().ReceivedFilesFolder); // un percorso di questo PC non si esporta
    }
}
