using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using RdpManager.Core;
using RdpManager.TestCondivisi;
using RdpManager.UI;

namespace RdpManager.Tests;

/// <summary>
/// Un file pronto sul server arriva da solo, senza nessuna domanda: con la finestra nell'area di notifica e la Plancia
/// chiusa si scarica nella cartella delle impostazioni (con la regola dei doppioni), e alla fine c'è un solo avviso
/// «Ricevuto … da …». Vale con i pezzi e con la rotta vecchia. Una guardia fa fallire la prova se si apre una qualunque
/// finestra in più (un dialogo dell'app, un MessageBox o un selettore di cartelle).
/// </summary>
[Collection("UI")]
[Trait("Category", "UI")]
public sealed class UiRicezioneSenzaDomandeTests : IDisposable
{
    private readonly string _dir = Path.Combine(AppPaths.TestRoot!, "ricezione-" + Guid.NewGuid().ToString("N"));

    public UiRicezioneSenzaDomandeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void OnSta(Action body)
    {
        Exception? failure = null;
        var t = StaTestRunner.Create(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ex; }
        });
        StaTestRunner.Run(t);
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

    /// <summary>La finestra principale nascosta nell'area di notifica (Plancia chiusa), con l'accesso fatto al server finto.</summary>
    private MainForm SignedInHiddenForm(FintoServerFileInArrivo server, string arrivals, List<(string Title, string Path)> notices)
    {
        var doc = new ConnectionsDocument();
        doc.Settings.GlobalHotkey = "";
        doc.Settings.ReceivedFilesFolder = arrivals;
        var store = new ConnectionStore(Path.Combine(_dir, "connections.json"));
        store.Save(doc);
        var form = new MainForm(store, systemIntegration: false);
        form.FileReceivedForTests = (title, path) => notices.Add((title, path));
        form.Show();
        Pump(200);
        form.Hide();
        var signIn = Task.Run(() => form.Sync.SignInAsync(server.Url, "Utente", FintoServerFileInArrivo.Password));
        Assert.True(PumpUntil(() => signIn.IsCompleted, 60_000), "accesso al server finto non finito");
        signIn.GetAwaiter().GetResult();
        return form;
    }

    [Fact]
    public void FileCheStaRicevendoMarshmelloVpn_SiSalta_SenzaAvvisi_EQuandoLoLasciaArriva()
    {
        using var server = new FintoServerFileInArrivo();
        var data = new byte[50_000];
        new Random(9).NextBytes(data);
        var id = server.AddFile("PC-CASA", "foto.jpg", data);
        var arrivals = Path.Combine(_dir, "Ricevuti");
        Directory.CreateDirectory(VpnReceiveLock.DefaultFolder); // nelle prove sta sotto la cartella provvisoria, non in %LOCALAPPDATA%
        var lockPath = Path.Combine(VpnReceiveLock.DefaultFolder, VpnReceiveLock.FileName(id));

        OnSta(() =>
        {
            var notices = new List<(string Title, string Path)>();
            using var form = SignedInHiddenForm(server, arrivals, notices);
            using var guard = new DialogGuard();

            using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                for (var i = 0; i < 2; i++)
                {
                    var skipped = form.CheckIncomingFilesForTests();
                    Assert.True(PumpUntil(() => skipped.IsCompleted, 10_000));
                }
                Pump(200);
                Assert.Empty(notices);                            // niente avvisi: l'avviso lo darà marshmelloVPN
                Assert.Empty(form.Transfers.Transfers);
                Assert.DoesNotContain($"GET v1/vpn/files/{id}/content", server.CallsSnapshot());
                Assert.True(server.Has(id));
            }

            var check = form.CheckIncomingFilesForTests();        // marshmelloVPN l'ha lasciato senza ritirarlo: lo prende RdpManager
            Assert.True(PumpUntil(() => notices.Count > 0, 30_000), "il file non è arrivato dopo il lucchetto");
            Assert.True(PumpUntil(() => check.IsCompleted, 5_000));
            Assert.Equal([("Ricevuto «foto.jpg» da PC-CASA", Path.Combine(arrivals, "foto.jpg"))], notices);
            Assert.Equal(data, File.ReadAllBytes(Path.Combine(arrivals, "foto.jpg")));
            Assert.True(PumpUntil(() => !File.Exists(lockPath), 5_000)); // dopo done il lucchetto è chiuso
            guard.AssertNone();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FilePronto_SiScaricaDaSolo_ConLaFinestraNascosta_NellaCartellaScelta_ConUnSoloAvviso(bool legacy)
    {
        using var server = new FintoServerFileInArrivo { Legacy = legacy };
        var data = new byte[300_000];
        new Random(5).NextBytes(data);
        var id = server.AddFile("PC-CASA", "relazione.pdf", data);
        var arrivals = Path.Combine(_dir, "Ricevuti");
        Directory.CreateDirectory(arrivals);
        File.WriteAllText(Path.Combine(arrivals, "relazione.pdf"), "un altro file con lo stesso nome");

        OnSta(() =>
        {
            var notices = new List<(string Title, string Path)>();
            using var form = SignedInHiddenForm(server, arrivals, notices); // nell'area di notifica, Plancia chiusa
            using var guard = new DialogGuard();

            var check = form.CheckIncomingFilesForTests();
            Assert.True(PumpUntil(() => notices.Count > 0, 30_000), "il file non è arrivato da solo");
            Assert.True(PumpUntil(() => check.IsCompleted, 5_000));
            Pump(300); // un eventuale secondo avviso avrebbe il tempo di arrivare

            var expected = Path.Combine(arrivals, "relazione (1).pdf"); // il file che c'era resta, quello nuovo prende «(1)»
            Assert.Equal([("Ricevuto «relazione.pdf» da PC-CASA", expected)], notices);
            Assert.Equal(data, File.ReadAllBytes(expected));
            Assert.Equal("un altro file con lo stesso nome", File.ReadAllText(Path.Combine(arrivals, "relazione.pdf")));
            Assert.Empty(Directory.GetFiles(arrivals, "*.part"));
            Assert.False(server.Has(id));                         // ritirato: il server non lo propone più
            Assert.Equal(legacy, server.CallsSnapshot().Contains($"POST v1/vpn/files/{id}/accept"));
            Assert.False(form.Visible);                            // la finestra resta dov'era
            Assert.Empty(form.Transfers.Transfers);
            guard.AssertNone();
        });
    }

    [Fact]
    public void Impostazioni_CartellaDeiFileInArrivo_VuotaVuolDireDownload_ENonSiEsporta()
    {
        var chosen = Path.Combine(_dir, "Arrivi");
        var settings = new AppSettings { ReceivedFilesFolder = chosen };

        OnSta(() =>
        {
            var ok = typeof(SettingsDialog).GetMethod("OnOk", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            using (var dlg = new SettingsDialog(settings))
            {
                Assert.Equal(chosen, dlg.ReceivedFolderBox.Text);
                Assert.Equal(VpnFileModel.DownloadsFolder(), dlg.ReceivedFolderBox.PlaceholderText); // la casella vuota dice dove vanno
                dlg.ReceivedFolderBox.Text = "   ";
                ok.Invoke(dlg, [null, EventArgs.Empty]);
            }
            Assert.Null(settings.ReceivedFilesFolder);

            using (var dlg = new SettingsDialog(settings))
            {
                dlg.ReceivedFolderBox.Text = "  " + chosen + "  ";
                ok.Invoke(dlg, [null, EventArgs.Empty]);
            }
        });

        Assert.Equal(chosen, settings.ReceivedFilesFolder);
        Assert.Null(settings.ForExport().ReceivedFilesFolder); // un percorso di questo PC non va negli altri
    }

    /// <summary>
    /// Guarda le finestre del thread dell'interfaccia ogni 50 ms: qualunque finestra in più rispetto all'inizio (dialogo
    /// dell'app, MessageBox, selettore di cartelle) viene annotata e chiusa, e la prova fallisce.
    /// </summary>
    private sealed class DialogGuard : IDisposable
    {
        private readonly uint _thread = GetCurrentThreadId();
        private readonly HashSet<IntPtr> _before;
        private readonly List<string> _seen = [];
        private readonly System.Threading.Timer _timer;

        public DialogGuard()
        {
            _before = VisibleWindows();
            _timer = new System.Threading.Timer(_ => Check(), null, 50, 50);
        }

        private HashSet<IntPtr> VisibleWindows()
        {
            var found = new HashSet<IntPtr>();
            EnumThreadWindows(_thread, (hwnd, _) =>
            {
                if (IsWindowVisible(hwnd))
                    found.Add(hwnd);
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private void Check()
        {
            foreach (var hwnd in VisibleWindows())
            {
                if (_before.Contains(hwnd))
                    continue;
                var title = new StringBuilder(256);
                GetWindowText(hwnd, title, title.Capacity);
                lock (_seen)
                    _seen.Add(title.ToString());
                PostMessage(hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
            }
        }

        public void AssertNone()
        {
            Check();
            lock (_seen)
                Assert.True(_seen.Count == 0, "si è aperta una finestra: " + string.Join(", ", _seen.Distinct()));
        }

        public void Dispose() => _timer.Dispose();

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumThreadWindows(uint threadId, EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();
    }
}
