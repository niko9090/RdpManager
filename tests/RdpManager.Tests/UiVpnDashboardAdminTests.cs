using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using RdpManager.Core;
using RdpManager.UI;

namespace RdpManager.Tests;

/// <summary>«Amministrazione» nella Plancia di Windows: spento senza account (con il suggerimento), l'esito sotto l'elenco.</summary>
[Collection("UI")]
[Trait("Category", "UI")]
public sealed class UiVpnDashboardAdminTests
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

    private static VpnDashboardForm Form(Func<bool> signedIn, Func<CancellationToken, Task<VpnWebAdminResult>>? admin, Action? loaded = null) =>
        new(signedIn, _ =>
        {
            loaded?.Invoke();
            return Task.FromResult<IReadOnlyList<VpnDashboardDevice>>([]);
        }, (_, _) => { })
        {
            ThisPcAddresses = () => [],
            OpenAdmin = admin,
            VpnUp = () => true,
        };

    private static Button AdminButton(Form form) => All(form).OfType<Button>().Single(b => b.Text == "Amministrazione");

    [Fact]
    public void Senza_account_il_pulsante_e_spento_con_il_suggerimento()
    {
        OnSta(() =>
        {
            int calls = 0;
            using var form = Form(() => false, _ => { calls++; return Task.FromResult(new VpnWebAdminResult(VpnWebAdminOutcome.Opened, "")); });
            form.Show();
            Application.DoEvents();
            var admin = AdminButton(form);

            Assert.True(admin.Visible);
            Assert.False(admin.Enabled);
            Assert.Equal("Accedi all'account per aprire l'amministrazione", form.AdminHint);
            admin.PerformClick();
            Application.DoEvents();
            Assert.Equal(0, calls);
        });
    }

    [Fact]
    public void Con_account_apre_e_dice_com_e_andata_sotto_l_elenco()
    {
        OnSta(() =>
        {
            var results = new Queue<VpnWebAdminResult>([
                new(VpnWebAdminOutcome.OldServer, VpnWebAdmin.OldServerMessage),
                new(VpnWebAdminOutcome.Failed, VpnWebAdmin.UnreachableMessage),
            ]);
            int calls = 0;
            using var form = Form(() => true, _ => { calls++; return Task.FromResult(results.Dequeue()); });
            form.Show();
            Application.DoEvents();
            var admin = AdminButton(form);
            Assert.True(admin.Visible && admin.Enabled);
            Assert.Equal(VpnWebAdmin.Hint(signedIn: true), form.AdminHint);

            admin.PerformClick();
            PumpUntil(() => All(form).OfType<Label>().Any(l => l.Text == VpnWebAdmin.OldServerMessage && l.Visible));
            Assert.NotEqual(Color.Firebrick, All(form).OfType<Label>().Single(l => l.Text == VpnWebAdmin.OldServerMessage).ForeColor);

            admin.PerformClick();
            PumpUntil(() => All(form).OfType<Label>().Any(l => l.Text == VpnWebAdmin.UnreachableMessage));
            Assert.Equal(Color.Firebrick, All(form).OfType<Label>().Single(l => l.Text == VpnWebAdmin.UnreachableMessage).ForeColor);
            Assert.Equal(2, calls);
            Assert.True(admin.Enabled); // di nuovo pronto
        });
    }

    [Fact]
    public void Mentre_apre_il_pulsante_e_spento()
    {
        OnSta(() =>
        {
            var pending = new TaskCompletionSource<VpnWebAdminResult>();
            using var form = Form(() => true, _ => pending.Task);
            form.Show();
            Application.DoEvents();
            var admin = AdminButton(form);

            admin.PerformClick();
            Application.DoEvents();
            Assert.False(admin.Enabled);
            pending.SetResult(new VpnWebAdminResult(VpnWebAdminOutcome.Opened, VpnWebAdmin.OpenedMessage));
            PumpUntil(() => admin.Enabled);
        });
    }

    [Fact]
    public void L_accesso_fatto_dopo_accende_il_pulsante_al_prossimo_aggiornamento()
    {
        OnSta(() =>
        {
            bool signedIn = false;
            int loads = 0;
            using var form = Form(() => signedIn, _ => Task.FromResult(new VpnWebAdminResult(VpnWebAdminOutcome.Opened, "")), () => loads++);
            form.Show();
            Application.DoEvents();
            var admin = AdminButton(form);
            Assert.False(admin.Enabled);

            signedIn = true;
            _ = form.RefreshAsync();
            PumpUntil(() => loads > 0 && admin.Enabled);
            Assert.Equal(VpnWebAdmin.Hint(signedIn: true), form.AdminHint);
        });
    }

    [Fact]
    public void Senza_la_funzione_il_pulsante_non_c_e()
    {
        OnSta(() =>
        {
            using var form = Form(() => true, null);
            form.Show();
            Application.DoEvents();
            Assert.False(AdminButton(form).Visible);
        });
    }
}
