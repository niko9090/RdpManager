using System.ComponentModel;
using RdpManager.Core;
using RdpManager.Linux.Features;
using RdpManager.Linux.Services;

namespace RdpManager.Linux.Tests;

/// <summary>«Amministrazione» nella Plancia di Linux: il comando, il suo stato e l'esito, senza browser vero.</summary>
public class VpnDashboardAdminViewModelTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private static VpnDashboardViewModel Make(Func<bool> signedIn, Func<CancellationToken, Task<VpnWebAdminResult>>? admin) =>
        new(signedIn, _ => Task.FromResult<IReadOnlyList<VpnDashboardDevice>>([]), () => Now, openAdmin: admin, vpnUp: () => true);

    private static Func<CancellationToken, Task<VpnWebAdminResult>> Returns(VpnWebAdminOutcome outcome, string message) =>
        _ => Task.FromResult(new VpnWebAdminResult(outcome, message));

    [Fact]
    public async Task Senza_account_il_comando_e_spento_con_il_suggerimento()
    {
        int calls = 0;
        var vm = Make(() => false, _ => { calls++; return Task.FromResult(new VpnWebAdminResult(VpnWebAdminOutcome.Opened, "")); });

        Assert.True(vm.HasAdminFeature);
        Assert.False(vm.CanOpenAdmin);
        Assert.False(vm.OpenAdminCommand.CanExecute(null));
        Assert.Equal("Accedi all'account per aprire l'amministrazione", vm.AdminHint);
        await vm.OpenAdminAsync();
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Con_account_apre_e_mostra_l_esito()
    {
        var vm = Make(() => true, Returns(VpnWebAdminOutcome.OldServer, VpnWebAdmin.OldServerMessage));
        Assert.True(vm.OpenAdminCommand.CanExecute(null));
        Assert.Equal(VpnWebAdmin.Hint(signedIn: true), vm.AdminHint);

        await vm.OpenAdminAsync();
        Assert.Equal("Il server è vecchio: accedi con utente e password", vm.SendInfoText);
        Assert.Null(vm.SendErrorText);
    }

    [Fact]
    public async Task Un_errore_va_nel_messaggio_d_errore()
    {
        var vm = Make(() => true, Returns(VpnWebAdminOutcome.Failed, VpnWebAdmin.UnreachableMessage));

        await vm.OpenAdminAsync();
        Assert.Equal("Non riesco a raggiungere il server: riprova fra poco", vm.SendErrorText);
        Assert.Equal("", vm.SendInfoText);
    }

    [Fact]
    public async Task Aperta_lo_dice()
    {
        var vm = Make(() => true, Returns(VpnWebAdminOutcome.Opened, VpnWebAdmin.OpenedMessage));

        await vm.OpenAdminAsync();
        Assert.Equal(VpnWebAdmin.OpenedMessage, vm.SendInfoText);
        Assert.Null(vm.SendErrorText);
    }

    [Fact]
    public async Task Mentre_apre_il_comando_e_spento()
    {
        var pending = new TaskCompletionSource<VpnWebAdminResult>();
        var vm = Make(() => true, _ => pending.Task);
        int changes = 0;
        vm.OpenAdminCommand.CanExecuteChanged += (_, _) => changes++;

        var opening = vm.OpenAdminAsync();
        Assert.False(vm.OpenAdminCommand.CanExecute(null));
        pending.SetResult(new VpnWebAdminResult(VpnWebAdminOutcome.Opened, VpnWebAdmin.OpenedMessage));
        await opening.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(vm.OpenAdminCommand.CanExecute(null));
        Assert.True(changes >= 2);
    }

    [Fact]
    public async Task L_accesso_fatto_dopo_accende_il_comando_al_prossimo_aggiornamento()
    {
        bool signedIn = false;
        var vm = Make(() => signedIn, Returns(VpnWebAdminOutcome.Opened, VpnWebAdmin.OpenedMessage));
        var changed = new List<string?>();
        ((INotifyPropertyChanged)vm).PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        int commandChanges = 0;
        vm.OpenAdminCommand.CanExecuteChanged += (_, _) => commandChanges++;
        Assert.False(vm.OpenAdminCommand.CanExecute(null));

        signedIn = true;
        await vm.RefreshAsync();

        Assert.True(vm.OpenAdminCommand.CanExecute(null));
        Assert.True(commandChanges > 0);
        Assert.Contains(nameof(vm.AdminHint), changed);
        Assert.Equal(VpnWebAdmin.Hint(signedIn: true), vm.AdminHint);
    }

    [Fact]
    public void Senza_la_funzione_il_pulsante_non_c_e()
    {
        var vm = Make(() => true, null);

        Assert.False(vm.HasAdminFeature);
        Assert.False(vm.OpenAdminCommand.CanExecute(null));
    }

    [Fact]
    public void Il_servizio_che_apre_le_cartelle_apre_anche_gli_indirizzi_per_la_plancia()
    {
        // Su Linux «apri URL» è xdg-open: lo stesso servizio della finestra principale, che le prove sostituiscono.
        IUrlOpener opener = new XdgShellService();
        Assert.False(opener.OpenUrl("file:///etc/passwd")); // solo indirizzi web
        IUrlOpener fake = new FakeShell();
        Assert.True(fake.OpenUrl("https://server.example.com:8443/vpn"));
        Assert.Equal(["https://server.example.com:8443/vpn"], ((FakeShell)fake).Urls);
    }
}
