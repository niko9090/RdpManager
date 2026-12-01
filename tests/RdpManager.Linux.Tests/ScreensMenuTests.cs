using System.Drawing;
using RdpManager.Core;
using RdpManager.Linux.Features;
using RdpManager.Linux.ViewModels;

namespace RdpManager.Linux.Tests;

/// <summary>Menu «Schermi» della finestra principale: estendi su tutti gli schermi e scelta rapida per la connessione.</summary>
[Collection("Globali")]
public class ScreensMenuTests : IDisposable
{
    private readonly Func<IReadOnlyList<ScreenInfo>> _oldSource = ScreenProvider.Source;

    private static ScreenInfo Screen(string name, int x, bool primary = false) =>
        new(name, new Rectangle(x, 0, 1920, 1080), new Rectangle(x, 0, 1920, 1040), primary);

    private static readonly ScreenInfo[] Two = [Screen("DP-1", 0, true), Screen("HDMI-1", 1920)];

    public ScreensMenuTests() => ScreenProvider.Source = () => Two;

    public void Dispose() => ScreenProvider.Source = _oldSource;

    private static IEnumerable<TreeNodeViewModel> All(IEnumerable<TreeNodeViewModel> nodes) =>
        nodes.SelectMany(n => new[] { n }.Concat(All(n.Children)));

    private static string Menu => File.ReadAllText(SettingsViewModelTests.RepoFile("src/RdpManager.Linux/Menus/MainMenu.axaml"));

    [Fact]
    public void Il_menu_Schermi_sta_in_alto_dopo_Visualizza_con_le_voci_giuste()
    {
        var axaml = Menu;
        int view = axaml.IndexOf("<MenuItem Header=\"_Visualizza\">", StringComparison.Ordinal);
        int screens = axaml.IndexOf("<MenuItem Header=\"Sc_hermi\"", StringComparison.Ordinal);
        int workspaces = axaml.IndexOf("<MenuItem Header=\"Spazi di la_voro\">", StringComparison.Ordinal);
        Assert.True(view > 0 && view < screens && screens < workspaces);
        var section = axaml[screens..workspaces];
        foreach (var text in new[] { "_Estendi su tutti gli schermi", "_Un solo schermo", "_Tutti gli schermi", "_Impostazioni schermi…" })
            Assert.Contains($"Header=\"{text}\"", section);
        foreach (var command in new[] { "ExtendAcrossScreensCommand", "ScreensSingleCommand", "ScreensAllCommand", "ScreensSettingsCommand" })
            Assert.Contains($"{{Binding {command}}}", section);
        Assert.Contains("ToolTip.Tip=\"{Binding ExtendAcrossScreensTip}\"", section);
    }

    [Fact]
    public void Estendi_si_accende_si_salva_e_avvisa_la_finestra()
    {
        using var data = new TempData();
        var vm = Seed.Main(data);
        var events = new List<bool>();
        vm.ExtendAcrossScreensChanged += (_, on) => events.Add(on);

        Assert.True(vm.CanExtendAcrossScreens);
        Assert.False(vm.ExtendAcrossScreens);
        Assert.Null(vm.ExtendedWindowBounds(false));
        Assert.True(vm.ExtendAcrossScreensCommand.CanExecute(null));

        vm.ExtendAcrossScreensCommand.Execute(null);
        Assert.True(vm.ExtendAcrossScreens);
        Assert.Equal([true], events);
        Assert.True(data.Store.Load().Settings.ExtendAcrossScreens); // salvata: all'avvio si riapplica
        Assert.Equal(new Rectangle(0, 0, 3840, 1040), vm.ExtendedWindowBounds(false)); // aree di lavoro
        Assert.Equal(new Rectangle(0, 0, 3840, 1080), vm.ExtendedWindowBounds(true));  // schermi interi
        Assert.Contains("Scegli di nuovo", vm.ExtendAcrossScreensTip);

        vm.ExtendAcrossScreensCommand.Execute(null);
        Assert.False(vm.ExtendAcrossScreens);
        Assert.Equal([true, false], events);
        Assert.False(data.Store.Load().Settings.ExtendAcrossScreens);
        Assert.Null(vm.ExtendedWindowBounds(false));
        Assert.Contains("misura di prima", vm.StatusMessage);
    }

    [Fact]
    public void Con_un_solo_schermo_estendi_e_spento_e_il_suggerimento_lo_spiega()
    {
        ScreenProvider.Source = () => [Screen("DP-1", 0, true)];
        using var data = new TempData();
        var vm = Seed.Main(data);
        bool raised = false;
        vm.ExtendAcrossScreensChanged += (_, _) => raised = true;

        Assert.False(vm.CanExtendAcrossScreens);
        Assert.False(vm.ExtendAcrossScreensCommand.CanExecute(null));
        Assert.Contains("un solo schermo", vm.ExtendAcrossScreensTip);
        Assert.Equal("Schermi collegati: 1", vm.ScreensInfo);
        Assert.False(vm.SetExtendAcrossScreens(true));
        Assert.False(vm.ExtendAcrossScreens);
        Assert.False(raised);
    }

    [Fact]
    public void Salvata_accesa_ma_rimasto_un_solo_schermo_si_puo_spegnere_e_non_si_estende()
    {
        using var data = new TempData();
        var doc = new ConnectionsDocument { Settings = { ExtendAcrossScreens = true } };
        data.Store.Save(doc);
        ScreenProvider.Source = () => [Screen("DP-1", 0, true)];
        var vm = Seed.Main(data);

        Assert.True(vm.ExtendAcrossScreens);
        Assert.Null(vm.ExtendedWindowBounds(false)); // niente da estendere
        Assert.True(vm.ExtendAcrossScreensCommand.CanExecute(null)); // ma si può spegnere
        Assert.True(vm.SetExtendAcrossScreens(false));
        Assert.False(data.Store.Load().Settings.ExtendAcrossScreens);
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

        vm.SelectedNode = All(vm.Roots).First(n => n.Title == "Ufficio");
        Assert.True(vm.ScreensAllCommand.CanExecute(null));
        Assert.True(vm.ScreensTargetSingle);
        Assert.Equal("Connessione «Ufficio»: un solo schermo", vm.ScreensTargetHeader);

        vm.ScreensAllCommand.Execute(null);
        Assert.True(vm.ScreensTargetAll);
        Assert.False(vm.ScreensTargetSingle);
        Assert.Equal(MonitorMode.All, data.Store.Load().Connections[0].MonitorMode);
        Assert.Contains("/multimon", vm.StatusMessage);
        Assert.Contains("tutti gli schermi", vm.ScreensTargetHeader);
        Assert.Contains("/multimon", vm.ScreensAllTip);

        vm.ScreensSingleCommand.Execute(null);
        Assert.Equal(MonitorMode.Single, data.Store.Load().Connections[0].MonitorMode);
        Assert.Contains("nella scheda", vm.StatusMessage);
    }

    [Fact]
    public async Task Impostazioni_schermi_apre_la_modifica_della_connessione()
    {
        using var data = new TempData();
        Seed.Write(data.Store, Seed.Conn("Ufficio", "ufficio.local"));
        var dialogs = new FakeDialogs();
        ConnectionEditViewModel? seen = null;
        dialogs.OnEdit = e =>
        {
            seen = e;
            e.ChosenScreens = true;
            e.Screens[1].IsChecked = true;
        };
        var vm = Seed.Main(data, dialogs);
        vm.SelectedNode = All(vm.Roots).First(n => n.Title == "Ufficio");

        Assert.True(await vm.EditConnectionAsync(vm.ScreensTarget!));
        Assert.NotNull(seen);
        var saved = data.Store.Load().Connections[0];
        Assert.Equal(MonitorMode.Selected, saved.MonitorMode);
        Assert.Equal([1], saved.SelectedMonitors);
        Assert.Equal("Connessione «Ufficio»: schermi 2", vm.ScreensTargetHeader);
        Assert.True(vm.ScreensSettingsCommand.CanExecute(null));
    }
}
