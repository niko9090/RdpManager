using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using RdpManager.Core;
using RdpManager.UI;

namespace RdpManager.Tests;

/// <summary>
/// La Plancia di Windows con la VPN spenta: niente elenco, il messaggio «solo con la VPN accesa» (non da errore),
/// «Amministrazione» spento col suggerimento. Riaccesa la VPN torna tutto.
/// </summary>
[Collection("UI")]
[Trait("Category", "UI")]
public sealed class UiVpnDashboardSenzaVpnTests
{
    private static void OnSta(Action body)
    {
        Exception? failure = null;
        var thread = StaTestRunner.Create(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(StaTestRunner.LimitSeconds)), "La prova UI non è terminata entro 60 s");
        if (failure is not null)
            ExceptionDispatchInfo.Throw(failure);
    }

    private static void PumpUntil(Func<bool> condition, int ms = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < ms)
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
        Assert.True(condition(), "condizione non arrivata in tempo");
    }

    private static IEnumerable<Control> All(Control root) =>
        root.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(All(c)));

    [Fact]
    public void Con_la_VPN_spenta_niente_elenco_e_amministrazione_spenta()
    {
        OnSta(() =>
        {
            bool vpnOn = false;
            using var form = new VpnDashboardForm(() => true, _ => vpnOn
                    ? Task.FromResult<IReadOnlyList<VpnDashboardDevice>>([new VpnDashboardDevice("Ufficio", "10.66.0.2", true, null)])
                    : Task.FromException<IReadOnlyList<VpnDashboardDevice>>(new VpnListNeedsVpnException(VpnListProblem.NoVpn, "prova")),
                (_, _) => { })
            {
                ThisPcAddresses = () => [],
                OpenAdmin = _ => Task.FromResult(new VpnWebAdminResult(VpnWebAdminOutcome.Opened, VpnWebAdmin.OpenedMessage)),
                VpnUp = () => vpnOn,
            };
            form.Show();
            PumpUntil(() => form.Current.Status == VpnDashboardStatus.VpnOff);
            var admin = All(form).OfType<Button>().Single(b => b.Text == "Amministrazione");
            var list = All(form).OfType<ListView>().Single();

            Assert.Equal(0, list.Items.Count);
            var message = All(form).OfType<Label>().Single(l => l.Text == "L'elenco dei PC si vede solo con la VPN accesa.");
            Assert.True(message.Visible);
            Assert.NotEqual(Color.Firebrick, message.ForeColor);
            Assert.False(admin.Enabled);
            Assert.Equal("Si apre solo con la VPN accesa", form.AdminHint);

            vpnOn = true;
            _ = form.RefreshAsync();
            PumpUntil(() => form.Current.Status == VpnDashboardStatus.Ok);
            Assert.Equal(1, list.Items.Count);
            Assert.True(admin.Enabled);
            Assert.Equal(VpnWebAdmin.Hint(signedIn: true), form.AdminHint);
        });
    }

    [Fact]
    public void Con_la_VPN_su_e_il_server_che_non_risponde_amministrazione_resta_accesa()
    {
        OnSta(() =>
        {
            using var form = new VpnDashboardForm(() => true,
                _ => Task.FromException<IReadOnlyList<VpnDashboardDevice>>(new VpnListNeedsVpnException(VpnListProblem.NoAnswer, "prova")),
                (_, _) => { })
            {
                ThisPcAddresses = () => [],
                OpenAdmin = _ => Task.FromResult(new VpnWebAdminResult(VpnWebAdminOutcome.Opened, VpnWebAdmin.OpenedMessage)),
                VpnUp = () => true,
            };
            form.Show();
            PumpUntil(() => form.Current.Status == VpnDashboardStatus.Unreachable);

            var message = All(form).OfType<Label>().Single(l => l.Text == "Il server non risponde dentro la VPN: riprova fra poco.");
            Assert.True(message.Visible);
            Assert.True(All(form).OfType<Button>().Single(b => b.Text == "Amministrazione").Enabled);
            Assert.Equal(VpnWebAdmin.Hint(signedIn: true), form.AdminHint);
        });
    }
}
