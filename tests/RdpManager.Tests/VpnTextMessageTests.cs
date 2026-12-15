using System.Text;
using RdpManager.Core;

namespace RdpManager.Tests;

/// <summary>
/// Messaggi di testo da marshmelloVPN (file «….mvpn.txt» fino a 64 KB): riconoscimento, titolo, lettura UTF-8 e
/// coordinatore che li mostra senza chiedere, uno alla volta, cancellando il file temporaneo.
/// </summary>
public class VpnTextMessageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rdpm-testi-prova-" + Guid.NewGuid().ToString("N"));

    public VpnTextMessageTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static IncomingFile Text(string id, string name = "Appunti.mvpn.txt", long size = 12, string from = "Casa") =>
        new(id, from, name, size, DateTimeOffset.UnixEpoch);

    // ---------- riconoscimento e testi ----------

    [Theory]
    [InlineData("Appunti.mvpn.txt", 10, true)]
    [InlineData("APPUNTI.MVPN.TXT", 10, true)]
    [InlineData("nota veloce.Mvpn.Txt", 0, true)]
    [InlineData(".mvpn.txt", 5, true)]
    [InlineData("grande.mvpn.txt", VpnTextMessage.MaxBytes, true)]
    [InlineData("troppo.mvpn.txt", VpnTextMessage.MaxBytes + 1, false)]
    [InlineData("appunti.txt", 10, false)]
    [InlineData("appunti.mvpn.txt.exe", 10, false)]
    [InlineData("appuntimvpn.txt", 10, false)]
    [InlineData("negativo.mvpn.txt", -1, false)]
    public void Riconosce_i_messaggi_di_testo(string name, int size, bool expected) =>
        Assert.Equal(expected, VpnTextMessage.IsTextMessage(Text("t", name, size)));

    [Fact]
    public void Costanti_del_contratto_con_marshmellovpn()
    {
        Assert.Equal(".mvpn.txt", VpnTextMessage.Suffix);
        Assert.Equal(65536, VpnTextMessage.MaxBytes);
        Assert.False(VpnTextMessage.IsTextMessage(null));
    }

    [Theory]
    [InlineData("Appunti ufficio.mvpn.txt", "Appunti ufficio")]
    [InlineData("nota_veloce.MVPN.TXT", "nota veloce")]
    [InlineData("  doppi   spazi  .mvpn.txt", "doppi spazi")]
    [InlineData(".mvpn.txt", "Testo")]
    [InlineData("", "Testo")]
    [InlineData(null, "Testo")]
    [InlineData("senza suffisso.txt", "senza suffisso.txt")]
    public void Titolo_leggibile_dal_nome(string? name, string expected) => Assert.Equal(expected, VpnTextMessage.TitleFromName(name));

    [Fact]
    public void Titolo_troppo_lungo_si_accorcia()
    {
        var title = VpnTextMessage.TitleFromName(new string('a', 300) + ".mvpn.txt");
        Assert.Equal(101, title.Length);
        Assert.EndsWith("…", title);
    }

    [Fact]
    public void Titolo_della_finestra_con_il_pc_mittente()
    {
        Assert.Equal("Testo da Casa", VpnTextMessage.WindowTitle(Text("t")));
        Assert.Equal("Testo da un altro PC", VpnTextMessage.WindowTitle(Text("t", from: " ")));
    }

    [Fact]
    public void A_capo_di_windows_per_la_casella_di_testo()
    {
        Assert.Equal("a\r\nb\r\nc\r\nd", VpnTextMessage.ForDisplay("a\nb\r\nc\rd\0"));
        Assert.Equal("", VpnTextMessage.ForDisplay(null));
    }

    [Fact]
    public async Task Lettura_utf8_con_e_senza_bom()
    {
        const string text = "Perché è così: «città» ✓";
        var withBom = Path.Combine(_dir, "bom.mvpn.txt");
        var withoutBom = Path.Combine(_dir, "nobom.mvpn.txt");
        await File.WriteAllTextAsync(withBom, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        await File.WriteAllTextAsync(withoutBom, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        Assert.Equal(text, await VpnTextMessage.ReadAsync(withBom));
        Assert.Equal(text, await VpnTextMessage.ReadAsync(withoutBom));
    }

    [Fact]
    public async Task File_scaricato_troppo_grande_e_un_errore()
    {
        var path = Path.Combine(_dir, "grande.mvpn.txt");
        await File.WriteAllBytesAsync(path, new byte[VpnTextMessage.MaxBytes + 1]);
        await Assert.ThrowsAsync<IOException>(() => VpnTextMessage.ReadAsync(path));
    }

    [Fact]
    public void Cartella_temporanea_sotto_temp_e_cancellata_dopo()
    {
        var folder = VpnTextMessage.NewTempFolder();
        Assert.StartsWith(Path.GetTempPath(), folder, StringComparison.OrdinalIgnoreCase);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "x.mvpn.txt"), "ciao");

        VpnTextMessage.DeleteTempFolder(folder);
        VpnTextMessage.DeleteTempFolder(folder); // la seconda volta non c'è più: nessun errore

        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void Errori_di_ricezione_in_italiano()
    {
        var f = Text("t");
        Assert.Contains("prossimo controllo", VpnTextMessage.ReceiveError(f, new SyncUnreachableException("giù")));
        Assert.Equal("Il testo da Casa non è più disponibile sul server.",
            VpnTextMessage.ReceiveError(f, new SyncServerException(System.Net.HttpStatusCode.NotFound, "not_found", "Non trovato.")));
        Assert.Contains("disco pieno", VpnTextMessage.ReceiveError(f, new IOException("disco pieno")));
    }

    // ---------- coordinatore ----------

    /// <summary>Server finto: «accept» scrive davvero il file nella cartella chiesta, come il client vero.</summary>
    private sealed class Rig
    {
        public List<IncomingFile> Server = [];
        public Dictionary<string, string> Contents = [];
        /// <summary>I file ricevuti come file normali (senza domande).</summary>
        public List<string> Files = [], Folders = [], Notices = [];
        public List<(string From, string Text)> Shown = [];
        public Queue<Exception> AcceptErrors = new();
        public Func<Task> ShowGate = () => Task.CompletedTask;
        public bool WithText = true;
        public bool Locked;

        public IncomingFilesCoordinator Build() => new(
            () => true,
            _ => Task.FromResult<IReadOnlyList<IncomingFile>>(Server.ToList()),
            () => "/arrivi",
            (f, _) => { Files.Add(f.Id); return true; },
            Notices.Add,
            accept: async (f, folder, ct) =>
            {
                Folders.Add(folder);
                if (AcceptErrors.TryDequeue(out var error))
                    throw error;
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, VpnFileTransferClient.SafeLocalName(f.FileName));
                await File.WriteAllTextAsync(path, Contents.GetValueOrDefault(f.Id, ""), Encoding.UTF8, ct);
                return path;
            },
            showText: WithText ? async (f, text, _) => { Shown.Add((f.From, text)); await ShowGate(); } : null,
            textLater: () => Locked);
    }

    [Fact]
    public async Task Testo_mostrato_senza_chiedere_e_file_temporaneo_cancellato()
    {
        var rig = new Rig { Server = [Text("t1")], Contents = { ["t1"] = "riga uno\nriga due" } };

        await rig.Build().CheckAsync();

        Assert.Empty(rig.Files);
        Assert.Equal([("Casa", "riga uno\nriga due")], rig.Shown);
        var folder = Assert.Single(rig.Folders);
        Assert.StartsWith(Path.GetTempPath(), folder, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(folder));
        Assert.Empty(rig.Notices);
    }

    [Fact]
    public async Task Testo_mostrato_una_volta_sola()
    {
        var rig = new Rig { Server = [Text("t1")], Contents = { ["t1"] = "ciao" } };
        var c = rig.Build();

        await c.CheckAsync();
        await c.CheckAsync();

        Assert.Single(rig.Shown);
    }

    [Fact]
    public async Task Testo_troppo_grande_resta_un_file_normale()
    {
        var rig = new Rig { Server = [Text("big", "grande.mvpn.txt", VpnTextMessage.MaxBytes + 1), Text("txt", "relazione.txt")] };

        await rig.Build().CheckAsync();

        Assert.Equal(["big", "txt"], rig.Files);
        Assert.Empty(rig.Shown);
        Assert.Empty(rig.Folders);
    }

    [Fact]
    public async Task Senza_finestra_dei_testi_il_testo_e_un_file_normale()
    {
        var rig = new Rig { Server = [Text("t1")], WithText = false };

        await rig.Build().CheckAsync();

        Assert.Equal(["t1"], rig.Files);
        Assert.Empty(rig.Folders);
    }

    [Fact]
    public async Task Testo_col_programma_bloccato_aspetta_lo_sblocco()
    {
        var rig = new Rig { Server = [Text("t1")], Contents = { ["t1"] = "ciao" }, Locked = true };
        var c = rig.Build();

        await c.CheckAsync();
        Assert.Empty(rig.Shown);   // col PIN il testo non compare sopra la schermata di blocco
        Assert.Empty(rig.Folders); // e resta sul server

        rig.Locked = false;
        await c.CheckAsync();
        Assert.Equal([("Casa", "ciao")], rig.Shown);
    }

    [Fact]
    public async Task Server_che_non_risponde_si_riprova_al_giro_dopo()
    {
        var rig = new Rig { Server = [Text("t1")], Contents = { ["t1"] = "ciao" } };
        rig.AcceptErrors.Enqueue(new SyncUnreachableException("giù"));
        var c = rig.Build();

        await c.CheckAsync();
        Assert.Empty(rig.Shown);
        Assert.Contains("prossimo controllo", Assert.Single(rig.Notices));

        await c.CheckAsync();
        Assert.Equal([("Casa", "ciao")], rig.Shown);
        Assert.All(rig.Folders, f => Assert.False(Directory.Exists(f)));
    }

    [Fact]
    public async Task Testo_gia_preso_dall_altra_app_404_sparisce_in_silenzio()
    {
        // marshmelloVPN sullo stesso PC l'ha preso per primo con accept (e l'ha mostrato lei): qui un 404, senza avvisi.
        var rig = new Rig { Server = [Text("t1")] };
        rig.AcceptErrors.Enqueue(new SyncServerException(System.Net.HttpStatusCode.NotFound, "not_found", "Non trovato."));
        var c = rig.Build();

        await c.CheckAsync();
        await c.CheckAsync();

        Assert.Empty(rig.Shown);
        Assert.Empty(rig.Notices);
        var folder = Assert.Single(rig.Folders);                  // non si riprova
        Assert.False(Directory.Exists(folder));                   // la cartella temporanea si cancella lo stesso
        Assert.Empty(rig.Files);                                  // e non diventa un file normale
    }

    [Fact]
    public async Task Testo_con_altro_errore_del_server_si_segnala_una_volta()
    {
        var rig = new Rig { Server = [Text("t1")] };
        rig.AcceptErrors.Enqueue(new SyncServerException(System.Net.HttpStatusCode.Forbidden, "forbidden", "Non permesso."));
        var c = rig.Build();

        await c.CheckAsync();
        await c.CheckAsync();

        Assert.Empty(rig.Shown);
        Assert.Single(rig.Notices);
        Assert.Single(rig.Folders);
    }

    [Fact]
    public async Task Un_testo_alla_volta_anche_con_file_e_testi_insieme()
    {
        var gate = new TaskCompletionSource();
        var rig = new Rig
        {
            Server = [Text("t1"), Text("t2", from: "Ufficio")],
            Contents = { ["t1"] = "primo", ["t2"] = "secondo" },
            ShowGate = () => gate.Task,
        };
        var c = rig.Build();

        var first = c.CheckAsync();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (rig.Shown.Count == 0 && sw.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(10); // la prima finestra è aperta (il file si scarica in modo asincrono)
        await c.CheckAsync(); // secondo giro mentre la prima finestra è aperta: esce subito
        Assert.Single(rig.Shown);

        gate.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([("Casa", "primo"), ("Ufficio", "secondo")], rig.Shown);
    }
}

/// <summary>Finestra «Testo da …»: testo in sola lettura, «Copia negli appunti» copia e chiude, «Chiudi» chiude e basta (appunti finti).</summary>
[Collection("UI")]
[Trait("Category", "UI")]
public sealed class VpnTextMessageFormTests
{
    private static void OnSta(Action body)
    {
        Exception? failure = null;
        var thread = StaTestRunner.Create(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ex; }
        });
        StaTestRunner.Run(thread);
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    private static void Pump(int ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            System.Windows.Forms.Application.DoEvents();
            Thread.Sleep(15);
        }
    }

    private static IEnumerable<System.Windows.Forms.Control> All(System.Windows.Forms.Control root)
    {
        foreach (System.Windows.Forms.Control c in root.Controls)
        {
            yield return c;
            foreach (var d in All(c))
                yield return d;
        }
    }

    private static readonly IncomingFile File1 = new("t1", "Casa", "Appunti_ufficio.mvpn.txt", 20, DateTimeOffset.UnixEpoch);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Copia_negli_appunti_copia_e_chiude_chiudi_no(bool copy) => OnSta(() =>
    {
        var copied = new List<string>();
        using var form = new RdpManager.UI.VpnTextMessageForm(File1, "riga uno\nriga due") { CopyToClipboard = copied.Add };
        System.Windows.Forms.TextBox? box = null;
        var labels = new List<string>();
        // Come nel programma: finestra modale; il clic arriva quando è già visibile.
        form.Shown += (_, _) => form.BeginInvoke(() =>
        {
            box = All(form).OfType<System.Windows.Forms.TextBox>().Single();
            labels.AddRange(All(form).OfType<System.Windows.Forms.Label>().Select(l => l.Text));
            All(form).OfType<System.Windows.Forms.Button>().Single(b => b.Text == (copy ? "Copia negli appunti" : "Chiudi")).PerformClick();
        });

        var result = form.ShowDialog();

        Assert.Equal("Testo da Casa", form.Text);
        Assert.NotNull(box);
        Assert.True(box.ReadOnly);
        Assert.True(box.Multiline);
        Assert.Equal("riga uno\r\nriga due", box.Text);
        Assert.Contains("Appunti ufficio", labels);
        Assert.Equal(copy ? System.Windows.Forms.DialogResult.OK : System.Windows.Forms.DialogResult.Cancel, result);
        if (copy)
            Assert.Equal(["riga uno\r\nriga due"], copied);
        else
            Assert.Empty(copied);
    });

    [Fact]
    public void Testo_vuoto_non_si_copia() => OnSta(() =>
    {
        using var form = new RdpManager.UI.VpnTextMessageForm(File1, "");
        form.Show();
        Pump(100);
        Assert.False(All(form).OfType<System.Windows.Forms.Button>().Single(b => b.Text == "Copia negli appunti").Enabled);
        form.Close();
    });
}
