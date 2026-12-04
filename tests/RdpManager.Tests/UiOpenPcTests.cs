using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Windows.Forms;
using RdpManager.Core;
using RdpManager.UI;

namespace RdpManager.Tests;

/// <summary>
/// «Desktop remoto» dalla plancia di marshmelloVPN (<c>--apri-pc</c>) nella finestra principale vera: il PC si apre appena
/// la finestra è pronta, con la connessione salvata (credenziali comprese) o una temporanea, dopo il PIN se c'è; un comando
/// arrivato dalla pipe riporta su la finestra minimizzata. Host irraggiungibili, dati temporanei.
/// </summary>
[Collection("UI")]
[Trait("Category", "UI")]
public sealed class UiOpenPcTests : IDisposable
{
    private const string Host = "pc-fisso-prova.invalid";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "RdpManagerUiApriPc-" + Guid.NewGuid().ToString("N"));

    public UiOpenPcTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private ConnectionStore StoreWith(ConnectionsDocument doc)
    {
        var store = new ConnectionStore(Path.Combine(_dir, "connections.json"));
        store.Save(doc);
        return store;
    }

    private static RdpConnection Saved() =>
        new() { Name = "Fisso in ufficio", Host = Host, Username = "utente", Password = "Segreta-1" };

    private static void WithMainForm(ConnectionStore store, Action<MainForm>? beforeShow, Action<MainForm> body)
    {
        Exception? failure = null;
        var thread = StaTestRunner.Create(() =>
        {
            try
            {
                using var form = new MainForm(store) { StartPosition = FormStartPosition.Manual, Location = new Point(0, 0) };
                form.StartInstaller = _ => throw new InvalidOperationException("nelle prove non si avvia nessun installer");
                beforeShow?.Invoke(form);
                form.Show();
                Pump(300);
                body(form);
                if (!form.IsDisposed)
                {
                    foreach (var v in form.AllViews.Where(v => v.State is SessionState.Connected or SessionState.Connecting).ToList())
                        v.SetStateForTests(SessionState.Disconnected, "Disconnessa");
                    form.ExitApp();
                }
                Pump(200);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        StaTestRunner.Run(thread);
        if (failure is not null)
            ExceptionDispatchInfo.Throw(failure);
    }

    private static void Pump(int ms) => PumpUntil(() => false, ms);

    private static bool PumpUntil(Func<bool> condition, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > ms)
                return false;
            Application.DoEvents();
            Thread.Sleep(15);
        }
        return true;
    }

    [Fact]
    public void All_avvio_apre_il_pc_con_la_connessione_salvata()
    {
        var saved = Saved();
        WithMainForm(StoreWith(new ConnectionsDocument { Connections = [saved] }),
            form => form.PendingOpenPc = new OpenPcRequest("PC-FISSO", Host),
            form =>
            {
                Assert.True(PumpUntil(() => form.AllViews.Any(), 3000), "Il PC non si è aperto");
                var view = Assert.Single(form.AllViews);
                Assert.Equal(saved.Id, view.Connection.Id); // quella salvata, con utente e password
                Assert.Equal("utente", view.Connection.Username);
                Assert.Null(form.PendingOpenPc);
            });
    }

    [Fact]
    public void All_avvio_un_pc_sconosciuto_si_apre_con_una_connessione_temporanea()
    {
        WithMainForm(StoreWith(new ConnectionsDocument()),
            form => form.PendingOpenPc = new OpenPcRequest("PC-FISSO", Host),
            form =>
            {
                Assert.True(PumpUntil(() => form.AllViews.Any(), 3000), "Il PC non si è aperto");
                var view = Assert.Single(form.AllViews);
                Assert.Equal("PC-FISSO", view.Connection.Name);
                Assert.Equal(Host, view.Connection.Host);
                Assert.Empty(form.Document.Connections); // temporanea: l'elenco salvato non cambia
            });
    }

    [Fact]
    public void Pc_salvato_col_suo_nome_si_apre_verso_l_indirizzo_vpn_con_le_sue_credenziali()
    {
        // Salvato col nome del PC (come si fa in casa), non con l'IP della VPN: si apre una copia verso l'IP, con utente e
        // password, e l'elenco salvato non cambia.
        var saved = new RdpConnection { Name = "Fisso in ufficio", Host = "PC-FISSO-PROVA.lan", Username = "utente", Password = "Segreta-1" };
        WithMainForm(StoreWith(new ConnectionsDocument { Connections = [saved] }), null, form =>
        {
            form.RequestOpenPc("PC-FISSO-PROVA", Host);

            Assert.True(PumpUntil(() => form.AllViews.Any(), 3000), "Il PC non si è aperto");
            var view = Assert.Single(form.AllViews);
            Assert.Equal(VpnPcConnection.CopyId(saved.Id, Host), view.Connection.Id);
            Assert.Equal(Host, view.Connection.Host);
            Assert.Equal(("Fisso in ufficio", "utente", "Segreta-1"), (view.Connection.Name, view.Connection.Username, view.Connection.Password));
            Assert.Equal("PC-FISSO-PROVA.lan", Assert.Single(form.Document.Connections).Host);

            // Lo stesso PC chiesto di nuovo: stessa scheda.
            form.RequestOpenPc("PC-FISSO-PROVA", Host);
            Pump(200);
            Assert.Single(form.AllViews);
        });
    }

    [Fact]
    public void Con_il_pin_il_pc_si_apre_dopo_lo_sblocco()
    {
        var doc = new ConnectionsDocument { Connections = [Saved()] };
        doc.Settings.LockPin = PinLock.Create("2580", 10_000);
        WithMainForm(StoreWith(doc),
            form => form.PendingOpenPc = new OpenPcRequest("PC-FISSO", Host),
            form =>
            {
                Assert.True(PumpUntil(() => form.LockScreen is { Visible: true }, 3000), "Schermata di blocco non comparsa");
                Pump(300);
                Assert.Empty(form.AllViews);           // bloccata: niente sessioni
                Assert.NotNull(form.PendingOpenPc);    // ma il PC non si perde

                form.LockScreen!.PinBox.Text = "2580";
                form.LockScreen.TryUnlock();

                Assert.True(PumpUntil(() => form.AllViews.Any(), 3000), "Il PC non si è aperto dopo lo sblocco");
                Assert.Equal("Segreta-1", Assert.Single(form.AllViews).Connection.Password);
            });
    }

    [Fact]
    public void Comando_dalla_pipe_riporta_su_la_finestra_minimizzata_e_apre_il_pc()
    {
        var saved = Saved();
        WithMainForm(StoreWith(new ConnectionsDocument { Connections = [saved] }), null, form =>
        {
            form.WindowState = FormWindowState.Minimized;
            Pump(200);

            form.RequestOpenPc("PC-FISSO", Host);

            Assert.True(PumpUntil(() => form.AllViews.Any(), 3000), "Il PC non si è aperto");
            Assert.NotEqual(FormWindowState.Minimized, form.WindowState);
            Assert.True(form.Visible);
            Assert.Equal(saved.Id, Assert.Single(form.AllViews).Connection.Id);

            // Lo stesso PC chiesto di nuovo: nessuna seconda scheda.
            form.RequestOpenPc("PC-FISSO", Host);
            Pump(200);
            Assert.Single(form.AllViews);
        });
    }

    [Fact]
    public void Giro_completo_dalla_pipe_al_thread_dell_interfaccia()
    {
        var saved = Saved();
        var pipe = "RdpManager.Comandi.Prova." + Guid.NewGuid().ToString("N"); // mai quello di un RdpManager aperto
        WithMainForm(StoreWith(new ConnectionsDocument { Connections = [saved] }), null, form =>
        {
            // Dopo un ciclo di messaggi annidato (qui DoEvents) Windows Forms rimette SynchronizationContext.Current al
            // contesto base: la pipe deve arrivare lo stesso al thread dell'interfaccia.
            Application.DoEvents();
            using var server = form.StartCommandPipe(pipe);
            Assert.NotNull(server);

            // Come un secondo RdpManager avviato con «--apri-pc»: manda dalla pipe, intanto la finestra gira i messaggi.
            var send = Task.Run(() => RdpManager.CommandPipe.TrySend(pipe, new OpenPcRequest("PC-FISSO", Host)));
            Assert.True(PumpUntil(() => send.IsCompleted && form.AllViews.Any(), 10_000), "Il PC non si è aperto dalla pipe");
            Assert.True(send.Result);
            var view = Assert.Single(form.AllViews);
            Assert.Equal(saved.Id, view.Connection.Id);
            Assert.False(view.InvokeRequired); // creata sul thread dell'interfaccia, non su quello della pipe
        });
    }

    [Fact]
    public void Comando_dalla_pipe_con_la_finestra_nascosta_la_riporta_su()
    {
        WithMainForm(StoreWith(new ConnectionsDocument { Connections = [Saved()] }), null, form =>
        {
            form.Hide(); // come chiusa nell'area di notifica
            Pump(100);

            form.RequestOpenPc("PC-FISSO", Host);

            Assert.True(PumpUntil(() => form.AllViews.Any(), 3000), "Il PC non si è aperto");
            Assert.True(form.Visible);
        });
    }
}
