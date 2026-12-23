using RdpManager.Core;
using RdpManager.Linux.Features;

namespace RdpManager.Linux.Tests;

/// <summary>La Plancia di Linux con la VPN spenta: niente elenco, il messaggio (non da errore), «Amministrazione» spento.</summary>
public class VpnDashboardSenzaVpnViewModelTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Con_la_VPN_spenta_niente_elenco_e_amministrazione_spenta()
    {
        bool vpnOn = false;
        var vm = new VpnDashboardViewModel(() => true, _ => vpnOn
                ? Task.FromResult<IReadOnlyList<VpnDashboardDevice>>([new VpnDashboardDevice("Ufficio", "10.66.0.2", true, null)])
                : Task.FromException<IReadOnlyList<VpnDashboardDevice>>(new VpnListNeedsVpnException(VpnListProblem.NoVpn, "prova")),
            () => Now, openAdmin: _ => Task.FromResult(new VpnWebAdminResult(VpnWebAdminOutcome.Opened, VpnWebAdmin.OpenedMessage)),
            vpnUp: () => vpnOn);

        await vm.RefreshAsync();

        Assert.Equal(VpnDashboardStatus.VpnOff, vm.Current.Status);
        Assert.Empty(vm.Rows);
        Assert.Equal("", vm.SummaryText);
        Assert.Null(vm.ErrorText);
        Assert.Equal("L'elenco dei PC si vede solo con la VPN accesa.", vm.InfoText);
        Assert.True(vm.HasInfo);
        Assert.False(vm.CanOpenAdmin);
        Assert.False(vm.OpenAdminCommand.CanExecute(null));
        Assert.Equal("Si apre solo con la VPN accesa", vm.AdminHint);

        vpnOn = true;
        await vm.RefreshAsync();

        Assert.Single(vm.Rows);
        Assert.Equal("", vm.InfoText);
        Assert.True(vm.OpenAdminCommand.CanExecute(null));
        Assert.Equal(VpnWebAdmin.Hint(signedIn: true), vm.AdminHint);
    }

    [Fact]
    public async Task Con_la_VPN_su_e_il_server_che_non_risponde_amministrazione_resta_accesa()
    {
        var vm = new VpnDashboardViewModel(() => true,
            _ => Task.FromException<IReadOnlyList<VpnDashboardDevice>>(new VpnListNeedsVpnException(VpnListProblem.NoAnswer, "prova")),
            () => Now, openAdmin: _ => Task.FromResult(new VpnWebAdminResult(VpnWebAdminOutcome.Opened, VpnWebAdmin.OpenedMessage)),
            vpnUp: () => true);

        await vm.RefreshAsync();

        Assert.Equal(VpnDashboardStatus.Unreachable, vm.Current.Status);
        Assert.Equal("Il server non risponde dentro la VPN: riprova fra poco.", vm.ErrorText);
        Assert.True(vm.CanOpenAdmin);
        Assert.Equal(VpnWebAdmin.Hint(signedIn: true), vm.AdminHint);
    }
}
