using System.Net;
using System.Windows.Forms;
using RdpManager.Core;
using RdpManager.UI;

namespace RdpManager.Tests;

/// <summary>«Cambia password…» e «Scegli la tua password»: controlli dei campi e testi, senza rete.</summary>
[Collection("UI")]
[Trait("Category", "UI")]
public sealed class UiChangePasswordDialogTests
{
    private sealed class NoAccess : ISyncDocumentAccess
    {
        public ConnectionsDocument Snapshot() => new();
        public bool Apply(Func<ConnectionsDocument, bool> change) => false;
    }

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

    private static ChangePasswordDialog Open(string? known, out SyncService sync)
    {
        sync = new SyncService(Path.Combine(Path.GetTempPath(), "rdpm-cp-" + Guid.NewGuid().ToString("N") + ".sync"));
        var dlg = new ChangePasswordDialog(sync, new NoAccess(), known);
        dlg.Show();
        return dlg;
    }

    [Fact]
    public void Il_dialogo_controlla_le_password()
    {
        OnSta(() =>
        {
            using var dlg = Open(null, out var sync);
            using var _ = sync;

            dlg.Fill("", "nuova", "nuova");
            Assert.Equal("Scrivi la password attuale.", dlg.Problem());

            dlg.Fill("vecchia", "", "");
            Assert.Equal("Indica la password nuova.", dlg.Problem());

            dlg.Fill("vecchia", "nuova", "nuoba");
            Assert.Equal("Le due password nuove non sono uguali: riscrivile.", dlg.Problem());

            dlg.Fill("vecchia", "nuova", "nuova");
            Assert.Null(dlg.Problem());

            // Premendo il pulsante con un campo sbagliato: il motivo si vede e il dialogo resta aperto, senza rete.
            dlg.Fill("vecchia", "nuova", "nuoba");
            dlg.ConfirmAsync().GetAwaiter().GetResult();
            Assert.Contains("non sono uguali", dlg.ErrorText);
            Assert.True(dlg.Visible);
        });
    }

    [Fact]
    public void La_regola_della_password_nuova_e_quella_della_registrazione()
    {
        Assert.Equal("Indica la password nuova.", SyncService.NewPasswordProblem(null, null));
        Assert.Equal("Indica la password nuova.", SyncService.NewPasswordProblem("", ""));
        Assert.Null(SyncService.NewPasswordProblem("x", "x"));
        Assert.NotNull(SyncService.NewPasswordProblem("x", "X"));
    }

    [Fact]
    public void Con_la_provvisoria_non_chiede_la_password_attuale()
    {
        OnSta(() =>
        {
            using var dlg = Open("provvisoria-1234", out var sync);
            using var _ = sync;
            Assert.Equal("Scegli la tua password", dlg.Text);
            Assert.False(dlg.CurrentPasswordVisible);

            // Senza la provvisoria si chiede.
            using var normal = Open(null, out var sync2);
            using var __ = sync2;
            Assert.Equal("Cambia password", normal.Text);
            Assert.True(normal.CurrentPasswordVisible);

            // Con la provvisoria la password attuale non è richiesta dai controlli.
            dlg.Fill(null, "nuova", "nuova");
            Assert.Null(dlg.Problem());
        });
    }

    [Fact]
    public void Gli_errori_si_spiegano_in_italiano()
    {
        Assert.Equal(ChangePasswordDialog.UnknownOutcomeMessage, ChangePasswordDialog.Explain(new SyncUnreachableException("x")));
        Assert.Contains("Non so se il server ha ricevuto il cambio", ChangePasswordDialog.UnknownOutcomeMessage);
        var same = new SyncServerException(HttpStatusCode.BadRequest, "same_password", "Scegli una password diversa da quelle usate finora");
        Assert.Equal("Scegli una password diversa da quelle usate finora", ChangePasswordDialog.Explain(same));
        Assert.Equal("La password attuale non è giusta", ChangePasswordDialog.Explain(new ArgumentException("La password attuale non è giusta")));
    }
}
