using System.Net;
using System.Windows.Forms;
using RdpManager.Core;
using RdpManager.UI;

namespace RdpManager.Tests;

/// <summary>
/// «Rinomina…» della Plancia per un PC del proprio account: il dialogo controlla il nome prima di chiamare il server, spiega
/// i rifiuti restando aperto e si chiude solo quando il server ha rinominato il PC. Server finto, niente rete.
/// </summary>
[Collection("UI")]
[Trait("Category", "UI")]
public sealed class UiVpnRenameDialogTests
{
    private static VpnDashboardRow Row(string name = "PC-FISSO", string device = "PC-FISSO") =>
        new(name, "10.66.0.3", true, "In linea", "adesso", device, VpnDashboardModel.NameKey(device), "mario");

    /// <summary>Corpo sul thread STA: un'asserzione fallita lì fa fallire la prova invece di chiudere il processo.</summary>
    private static void OnSta(Action body)
    {
        Exception? failure = null;
        StaTestRunner.Run(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ex; }
        });
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    private static IEnumerable<Control> All(Control c) => c.Controls.Cast<Control>().SelectMany(x => new[] { x }.Concat(All(x)));

    private static TextBox NameBox(Form f) => All(f).OfType<TextBox>().Single();

    /// <summary>Apre il dialogo (non modale), scrive il nome e preme «Rinomina».</summary>
    private static VpnRenameDialog Confirm(Func<string, CancellationToken, Task> rename, string name, VpnDashboardRow? row = null)
    {
        var dlg = new VpnRenameDialog(row ?? Row(), rename);
        dlg.Show();
        NameBox(dlg).Text = name;
        dlg.ConfirmAsync().GetAwaiter().GetResult(); // il server finto risponde subito
        Application.DoEvents();
        return dlg;
    }

    [Fact]
    public void Nome_non_valido_non_va_al_server_e_il_motivo_si_vede()
    {
        OnSta(() =>
        {
            var calls = 0;
            using var dlg = Confirm((_, _) => { calls++; return Task.CompletedTask; }, "Però");
            Assert.Equal(0, calls);
            Assert.Contains("senza accenti", dlg.ErrorText);
            Assert.True(dlg.Visible); // resta aperto per correggere
        });
    }

    [Fact]
    public void Nome_gia_usato_il_dialogo_lo_dice_e_resta_aperto()
    {
        OnSta(() =>
        {
            using var dlg = Confirm((_, _) => Task.FromException(new SyncServerException(HttpStatusCode.Conflict, "name_taken", "x")), "Ufficio");
            Assert.Contains("c'è già un PC che si chiama «Ufficio»", dlg.ErrorText);
            Assert.True(dlg.Visible);
            Assert.True(NameBox(dlg).Enabled);
        });
    }

    [Fact]
    public void Pc_di_un_altro_account_il_dialogo_lo_dice()
    {
        OnSta(() =>
        {
            using var dlg = Confirm((_, _) => Task.FromException(new SyncServerException(HttpStatusCode.NotFound, "not_found", "x")), "Ufficio");
            Assert.Contains("solo i tuoi PC", dlg.ErrorText);
        });
    }

    [Fact]
    public void Rinomina_riuscita_manda_il_nome_senza_spazi_e_chiude()
    {
        OnSta(() =>
        {
            string? sent = null;
            using var dlg = Confirm((n, _) => { sent = n; return Task.CompletedTask; }, "  Ufficio tecnico ");
            Assert.Equal("Ufficio tecnico", sent);
            Assert.Equal(DialogResult.OK, dlg.DialogResult);
            Assert.Equal("Ufficio tecnico", dlg.NewName);
        });
    }

    [Fact]
    public void Si_parte_dal_nome_mostrato_se_va_bene_per_la_vpn_altrimenti_da_quello_del_pc()
    {
        OnSta(() =>
        {
            using (var dlg = new VpnRenameDialog(Row("Fisso in ufficio", "PC-FISSO"), (_, _) => Task.CompletedTask))
                Assert.Equal("Fisso in ufficio", NameBox(dlg).Text);
            using (var dlg = new VpnRenameDialog(Row("Fisso in città", "PC-FISSO"), (_, _) => Task.CompletedTask))
                Assert.Equal("PC-FISSO", NameBox(dlg).Text);
        });
    }
}
