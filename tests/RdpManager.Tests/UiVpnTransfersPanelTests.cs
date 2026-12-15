using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using RdpManager.Core;
using RdpManager.UI;

namespace RdpManager.Tests;

/// <summary>«Trasferimenti» nella Plancia di Windows: righe, barra, «Pausa», «Riprendi», «Annulla».</summary>
[Collection("UI")]
[Trait("Category", "UI")]
public sealed class UiVpnTransfersPanelTests : IDisposable
{
    private readonly string _dir = Path.Combine(AppPaths.TestRoot!, "pannello-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private sealed class FixedCaller(VpnFileTransferClient client) : IVpnFileCaller
    {
        public Task<T> CallVpnFilesAsync<T>(Func<VpnFileTransferClient, string, Task<T>> call, CancellationToken ct = default) =>
            call(client, "tok");
    }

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

    private static void PumpUntil(Func<bool> condition, int ms = 5000, Func<string>? why = null)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < ms)
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
        Assert.True(condition(), "condizione non arrivata in tempo " + why?.Invoke());
    }

    [Fact]
    public void Pannello_MostraLaRiga_PausaRiprendiEAnnulla()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "relazione.pdf");
        File.WriteAllBytes(path, new byte[40]);
        var server = new FakeFilesServer();
        var hold = new TaskCompletionSource();
        server.BeforePut = async (_, index, ct) =>
        {
            if (index >= 1)
                await hold.Task.WaitAsync(ct);
            return null;
        };
        using var client = new VpnFileTransferClient("https://server.example.com:8443", "Ufficio", server);
        using var manager = new VpnTransferManager(new VpnFileServer(new FixedCaller(client)), Path.Combine(_dir, "stato"),
            () => 1, log: _ => { });

        OnSta(() =>
        {
            using var form = new Form { Width = 700, Height = 400 };
            var panel = new VpnTransfersPanel(manager);
            form.Controls.Add(panel);
            form.Show();
            Assert.False(panel.Visible);                          // niente trasferimenti: niente riquadro

            var t = manager.Send("PC-AZIENDA", "PC-AZIENDA", path);
            PumpUntil(() => panel.Rows.Count == 1 && server.Puts.Contains(1));
            var row = panel.Rows[0];
            Assert.True(panel.Visible);
            Assert.Equal("«relazione.pdf» a PC-AZIENDA", row.NameText);
            PumpUntil(() => row.Percent >= 25, why: () => $"{row.Percent} {row.StatusText} {t.Transferred} {t.State}"); // il primo pezzo arrivato, il secondo già mandato al server (che lo tiene)
            Assert.True(row.Pause.Visible && row.Pause.Enabled);
            Assert.False(row.Resume.Visible);

            row.Pause.PerformClick();
            PumpUntil(() => t.State == VpnTransferState.Paused && row.Resume.Visible);
            Assert.False(row.Pause.Visible);
            Assert.StartsWith("In pausa · 10 byte di 40 byte", row.StatusText);

            row.Cancel.PerformClick();
            PumpUntil(() => panel.Rows.Count == 0);
            Assert.False(panel.Visible);
            Assert.Single(server.Deleted);
        });
    }

    private static IEnumerable<Control> All(Control root) =>
        root.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(All(c)));

    [Fact]
    public void Plancia_InviaFile_ComincialInvioAPezzi_EMostraITrasferimenti()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "foto.jpg");
        File.WriteAllBytes(path, new byte[25]);
        var server = new FakeFilesServer();
        using var client = new VpnFileTransferClient("https://server.example.com:8443", "Ufficio", server);
        using var manager = new VpnTransferManager(new VpnFileServer(new FixedCaller(client)), Path.Combine(_dir, "stato"),
            () => 1, log: _ => { });
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

        OnSta(() =>
        {
            using var form = new VpnDashboardForm(() => true,
                _ => Task.FromResult<IReadOnlyList<VpnDashboardDevice>>([new("PC-AZIENDA", "10.66.0.3/32", true, now)]),
                (_, _) => { }, () => now, transfers: manager)
            {
                ThisPcAddresses = () => [],
                PickFileForTests = _ => path,
            };
            form.Show();
            var list = All(form).OfType<ListView>().Single();
            PumpUntil(() => list.Items.Count == 1);
            list.Items[0].Selected = true;
            var send = All(form).OfType<Button>().Single(b => b.Text == "Invia file…");
            Assert.True(send.Visible && send.Enabled);
            Assert.NotNull(form.TransfersPanel);

            send.PerformClick();
            PumpUntil(() => server.Files.Count == 1 && manager.Transfers.Count == 0);

            Assert.Contains(All(form).OfType<Label>(), l => l.Text == "«foto.jpg» inviato a PC-AZIENDA. Il PC deve accettarlo."
                                                           || l.Text == "Invio di «foto.jpg» a PC-AZIENDA cominciato.");
            Assert.Equal("foto.jpg", server.Files.Values.Single().Name);
            PumpUntil(() => !form.TransfersPanel!.Visible);
        });
    }
}
