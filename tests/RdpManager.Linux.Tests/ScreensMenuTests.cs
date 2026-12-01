using System.Drawing;
using RdpManager.Core;
using RdpManager.Linux.Features;
using RdpManager.Linux.ViewModels;

namespace RdpManager.Linux.Tests;

/// <summary>
/// Menu «Schermi» della finestra principale: gli schermi PER CONNESSIONE (un solo schermo nella scheda, tutti a schermo
/// intero, oppure quelli spuntati uno per uno). La finestra del programma non si allarga mai.
/// </summary>
[Collection("Globali")]
public class ScreensMenuTests : IDisposable
{
    private readonly Func<IReadOnlyList<ScreenInfo>> _oldSource = ScreenProvider.Source;

    private static ScreenInfo Screen(string name, int x, bool primary = false) =>
        new(name, new Rectangle(x, 0, 1920, 1080), new Rectangle(x, 0, 1920, 1040), primary);

    private static readonly ScreenInfo[] Three = [Screen("DP-1", 0, true), Screen("HDMI-1", 1920), Screen("DP-2", 3840)];

    public ScreensMenuTests() => ScreenProvider.Source = () => Three;

    public void Dispose() => ScreenProvider.Source = _oldSource;

    private static IEnumerable<TreeNodeViewModel> All(IEnumerable<TreeNodeViewModel> nodes) =>
        nodes.SelectMany(n => new[] { n }.Concat(All(n.Children)));

    private static string Menu => File.ReadAllText(SettingsViewModelTests.RepoFile("src/RdpManager.Linux/Menus/MainMenu.axaml"));

    private static MainWindowViewModel WithOffice(TempData data, FakeDialogs? dialogs = null)
    {
        Seed.Write(data.Store, Seed.Conn("Ufficio", "ufficio.local"));
        var vm = Seed.Main(data, dialogs);
        vm.SelectedNode = All(vm.Roots).First(n => n.Title == "Ufficio");
        return vm;
    }

    [Fact]
    public void Il_menu_Schermi_sta_in_alto_dopo_Visualizza_con_le_voci_giuste()
    {
        var axaml = Menu;
        int view = axaml.IndexOf("<MenuItem Header=\"_Visualizza\">", StringComparison.Ordinal);
        int screens = axaml.IndexOf("<MenuItem Header=\"Sc_hermi\"", StringComparison.Ordinal);
        int workspaces = axaml.IndexOf("<MenuItem Header=\"Spazi di la_voro\">", StringComparison.Ordinal);
        Assert.True(view > 0 && view < screens && screens < workspaces);
        var section = axaml[screens..workspaces];
        foreach (var text in new[] { "_Un solo schermo (nella scheda)", "_Tutti gli schermi, a schermo intero", "_Impostazioni schermi…" })
            Assert.Contains($"Header=\"{text}\"", section);
        foreach (var command in new[] { "ScreensSingleCommand", "ScreensAllCommand", "ScreensSettingsCommand" })
            Assert.Contains($"{{Binding {command}}}", section);
        Assert.Contains("{Binding ScreensTargetHeader}", section);
        // Le voci dei singoli schermi vanno fra i due separatori (le crea MainMenu.axaml.cs).
        int from = section.IndexOf("x:Name=\"ScreensMonitorsStart\"", StringComparison.Ordinal);
        int to = section.IndexOf("x:Name=\"ScreensMonitorsEnd\"", StringComparison.Ordinal);
        Assert.True(from > 0 && to > from);
        Assert.True(section.IndexOf("_Tutti gli schermi, a schermo intero", StringComparison.Ordinal) < from);
        Assert.True(to < section.IndexOf("_Impostazioni schermi…", StringComparison.Ordinal));
    }

    [Fact]
    public void Niente_piu_finestra_estesa_su_tutti_gli_schermi()
    {
        Assert.DoesNotContain("Estendi", Menu);
        foreach (var file in new[] { "src/RdpManager.Linux/MainWindow.axaml.cs", "src/RdpManager.Linux/ViewModels/MainWindowViewModel.Screens.cs" })
        {
            var code = File.ReadAllText(SettingsViewModelTests.RepoFile(file));
            Assert.DoesNotContain("ExtendAcrossScreens", code);
            Assert.DoesNotContain("ExtendedBounds", code);
        }
    }

    [Fact]
    public void I_suggerimenti_dicono_che_il_PC_remoto_vede_gli_schermi_separati()
    {
        using var data = new TempData();
        var vm = Seed.Main(data);
        Assert.Contains("/multimon", vm.ScreensAllTip);
        Assert.Contains("separato", vm.ScreensAllTip);
        Assert.Contains("schermo intero", vm.ScreensAllTip);
        Assert.DoesNotContain("unico desktop", vm.ScreensAllTip);
        Assert.Contains("separati", vm.ScreensMonitorTip);
        Assert.Equal("Schermi collegati: 3", vm.ScreensInfo);
    }

    [Fact]
    public void Scelta_rapida_per_la_connessione_selezionata()
    {
        using var data = new TempData();
        Seed.Write(data.Store, Seed.Conn("Ufficio", "ufficio.local"));
        var vm = Seed.Main(data);

        Assert.Null(vm.ScreensTarget);
        Assert.False(vm.ScreensAllCommand.CanExecute(null));
        Assert.False(vm.SetTargetMonitorMode(MonitorMode.All));
        Assert.Empty(vm.ScreensTargetMonitors);
        Assert.False(vm.ToggleTargetMonitor(0));

        vm.SelectedNode = All(vm.Roots).First(n => n.Title == "Ufficio");
        Assert.True(vm.ScreensAllCommand.CanExecute(null));
        Assert.True(vm.ScreensTargetSingle);
        Assert.Equal("Connessione «Ufficio»: un solo schermo, nella scheda", vm.ScreensTargetHeader);

        vm.ScreensAllCommand.Execute(null);
        Assert.True(vm.ScreensTargetAll);
        Assert.False(vm.ScreensTargetSingle);
        Assert.Equal(MonitorMode.All, data.Store.Load().Connections[0].MonitorMode);
        Assert.Contains("/multimon", vm.StatusMessage);
        Assert.Equal("Connessione «Ufficio»: tutti gli schermi, a schermo intero", vm.ScreensTargetHeader);

        vm.ScreensSingleCommand.Execute(null);
        Assert.Equal(MonitorMode.Single, data.Store.Load().Connections[0].MonitorMode);
        Assert.Contains("nella scheda", vm.StatusMessage);
    }

    [Fact]
    public void Una_voce_per_schermo_con_misura_e_principale()
    {
        using var data = new TempData();
        var vm = WithOffice(data);

        var entries = vm.ScreensTargetMonitors;
        Assert.Equal(["Schermo 1 · 1920×1080 · principale", "Schermo 2 · 1920×1080", "Schermo 3 · 1920×1080"], entries.Select(e => e.Text));
        Assert.Equal([0, 1, 2], entries.Select(e => e.Index));
        Assert.Equal(["DP-1", "HDMI-1", "DP-2"], entries.Select(e => e.Device));
        Assert.All(entries, e => Assert.False(e.IsChecked)); // un solo schermo: nessuno spuntato

        vm.SetTargetMonitorMode(MonitorMode.All);
        Assert.All(vm.ScreensTargetMonitors, e => Assert.True(e.IsChecked)); // tutti: tutti spuntati
    }

    [Fact]
    public void Spuntare_gli_schermi_passa_a_schermi_scelti_con_indici_e_dispositivi()
    {
        using var data = new TempData();
        var vm = WithOffice(data);

        Assert.True(vm.ToggleTargetMonitor(2));
        var saved = data.Store.Load().Connections[0];
        Assert.Equal(MonitorMode.Selected, saved.MonitorMode);
        Assert.Equal([2], saved.SelectedMonitors);
        Assert.Equal(["DP-2"], saved.SelectedMonitorDevices);
        Assert.Equal("Connessione «Ufficio»: schermo 3, a schermo intero", vm.ScreensTargetHeader);

        Assert.True(vm.ToggleTargetMonitor(0));
        saved = data.Store.Load().Connections[0];
        Assert.Equal([0, 2], saved.SelectedMonitors);
        Assert.Equal(["DP-1", "DP-2"], saved.SelectedMonitorDevices);
        Assert.Equal([true, false, true], vm.ScreensTargetMonitors.Select(e => e.IsChecked));
        Assert.Contains("separato", vm.StatusMessage);
        Assert.Equal("Connessione «Ufficio»: schermi 1, 3, a schermo intero", vm.ScreensTargetHeader);

        // Togliendo l'ultimo spuntato si torna a «Un solo schermo».
        vm.ToggleTargetMonitor(0);
        vm.ToggleTargetMonitor(2);
        Assert.Equal(MonitorMode.Single, data.Store.Load().Connections[0].MonitorMode);
        Assert.Contains("nella scheda", vm.StatusMessage);
        Assert.False(vm.ToggleTargetMonitor(3)); // non esiste
    }

    [Fact]
    public void Da_tutti_gli_schermi_togliendone_uno_restano_gli_altri()
    {
        using var data = new TempData();
        var vm = WithOffice(data);
        vm.SetTargetMonitorMode(MonitorMode.All);

        vm.ToggleTargetMonitor(1);
        var saved = data.Store.Load().Connections[0];
        Assert.Equal(MonitorMode.Selected, saved.MonitorMode);
        Assert.Equal([0, 2], saved.SelectedMonitors);
        Assert.Equal(["DP-1", "DP-2"], saved.SelectedMonitorDevices);
    }

    [Fact]
    public void La_scelta_segue_il_nome_dello_schermo_anche_se_cambia_posizione()
    {
        using var data = new TempData();
        var vm = WithOffice(data);
        vm.ToggleTargetMonitor(1); // HDMI-1, secondo
        ScreenProvider.Source = () => [Three[1], Three[0], Three[2]]; // ora HDMI-1 è il primo
        Assert.Equal([true, false, false], vm.ScreensTargetMonitors.Select(e => e.IsChecked));
        vm.ToggleTargetMonitor(2);
        var saved = data.Store.Load().Connections[0];
        Assert.Equal([0, 2], saved.SelectedMonitors);
        Assert.Equal(["HDMI-1", "DP-2"], saved.SelectedMonitorDevices);
    }

    [Fact]
    public void Con_la_sessione_aperta_propone_di_riconnettere()
    {
        using var data = new TempData();
        var dialogs = new FakeDialogs { Confirm = false };
        var vm = WithOffice(data, dialogs);
        vm.Connect(vm.Document.Connections[0]);
        var first = vm.Tabs.Single();

        vm.SetTargetMonitorMode(MonitorMode.All);
        Assert.Contains("Riconnettere ora?", dialogs.ConfirmMessages.Single());
        Assert.Contains("prossima connessione", vm.StatusMessage);
        Assert.Same(first, vm.Tabs.Single()); // rifiutato: la sessione resta com'è

        dialogs.Confirm = true;
        vm.ToggleTargetMonitor(1);
        Assert.Equal(2, dialogs.ConfirmMessages.Count);
        var reopened = vm.Tabs.Single();
        Assert.NotSame(first, reopened); // riaperta con la nuova scelta
        Assert.Equal(vm.Document.Connections[0].Id, reopened.Session.ConnectionId);

        // Stessa modalità di prima: niente da riconnettere.
        vm.SetTargetMonitorMode(MonitorMode.Selected);
        Assert.Equal(2, dialogs.ConfirmMessages.Count);
    }

    [Fact]
    public void Senza_sessione_aperta_non_chiede_niente()
    {
        using var data = new TempData();
        var dialogs = new FakeDialogs();
        var vm = WithOffice(data, dialogs);
        vm.SetTargetMonitorMode(MonitorMode.All);
        vm.ToggleTargetMonitor(0);
        Assert.Empty(dialogs.ConfirmMessages);
        Assert.DoesNotContain("prossima connessione", vm.StatusMessage);
    }

    [Fact]
    public async Task Impostazioni_schermi_apre_la_modifica_della_connessione()
    {
        using var data = new TempData();
        var dialogs = new FakeDialogs();
        ConnectionEditViewModel? seen = null;
        dialogs.OnEdit = e =>
        {
            seen = e;
            e.ChosenScreens = true;
            e.Screens[1].IsChecked = true;
        };
        var vm = WithOffice(data, dialogs);

        Assert.True(await vm.EditConnectionAsync(vm.ScreensTarget!));
        Assert.NotNull(seen);
        var saved = data.Store.Load().Connections[0];
        Assert.Equal(MonitorMode.Selected, saved.MonitorMode);
        Assert.Equal([1], saved.SelectedMonitors);
        Assert.Equal(["HDMI-1"], saved.SelectedMonitorDevices);
        Assert.Equal("Connessione «Ufficio»: schermo 2, a schermo intero", vm.ScreensTargetHeader);
        Assert.Equal([false, true, false], vm.ScreensTargetMonitors.Select(e => e.IsChecked));
        Assert.True(vm.ScreensSettingsCommand.CanExecute(null));
    }
}
