using System.Net;
using System.Text;
using RdpManager.Core;

namespace RdpManager.Tests;

/// <summary>Scambio di file fra i PC: client contro un server finto, testi, cartella di arrivo e coordinatore (senza domande).</summary>
public class VpnFileTransferTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rdpm-files-" + Guid.NewGuid().ToString("N"));

    public VpnFileTransferTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, byte[]?, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public byte[]? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            LastBody = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(ct);
            return respond(request, LastBody);
        }
    }

    private sealed class ThrowingHandler(Exception ex) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw ex;
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage();
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static VpnFileTransferClient Client(HttpMessageHandler h, TimeSpan? timeout = null) =>
        new("https://sync.example.com:8443", "Ufficio", h, timeout);

    private static readonly IncomingFile File1 = new("a1b2", "Casa", "relazione.pdf", 5, DateTimeOffset.UnixEpoch);

    [Fact]
    public async Task Invio_con_token_nome_pc_e_nome_file_codificato()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.Created, "{}"));
        using var client = Client(handler);

        await client.SendAsync("tok", "Casa mia", "a&b #1.txt", new MemoryStream([1, 2, 3, 4]));

        var req = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("https://sync.example.com:8443/v1/vpn/files?to=Casa%20mia&name=a%26b%20%231.txt", req.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer tok", req.Headers.Authorization!.ToString());
        Assert.Equal("Ufficio", req.Headers.GetValues("X-Device-Name").Single());
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, handler.LastBody);
    }

    [Fact]
    public async Task Invio_rifiutato_dal_server_porta_codice_e_messaggio()
    {
        using var client = Client(new FakeHandler((_, _) =>
            Json(HttpStatusCode.RequestEntityTooLarge, """{"error":"too_large","message":"Il file supera il limite di 100 MB."}""")));

        var ex = await Assert.ThrowsAsync<SyncServerException>(() => client.SendAsync("t", "Casa", "x.bin", new MemoryStream([1])));

        Assert.Equal("too_large", ex.Code);
        Assert.Equal("Il file supera il limite di 100 MB.", VpnFileModel.SendError(ex));
    }

    [Fact]
    public async Task Elenco_in_arrivo_letto_bene()
    {
        var handler = new FakeHandler((_, _) => Json(HttpStatusCode.OK, """
            {"files":[{"id":"a1b2","from":"Casa","to":"Ufficio","name":"relazione.pdf","size":2048,"createdUtc":"2026-11-23T10:00:00+00:00"}]}
            """));
        using var client = Client(handler);

        var files = await client.ListIncomingAsync("tok");

        var f = Assert.Single(files);
        Assert.Equal(new IncomingFile("a1b2", "Casa", "relazione.pdf", 2048, new DateTimeOffset(2026, 11, 23, 10, 0, 0, TimeSpan.Zero)), f);
        Assert.Equal(HttpMethod.Get, handler.Requests.Single().Method);
        Assert.EndsWith("/v1/vpn/files", handler.Requests.Single().RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task Risposta_senza_files_e_non_valida()
    {
        using var client = Client(new FakeHandler((_, _) => Json(HttpStatusCode.OK, """{"x":1}""")));

        var ex = await Assert.ThrowsAsync<SyncServerException>(() => client.ListIncomingAsync("t"));

        Assert.Equal("invalid_response", ex.Code);
    }

    [Fact]
    public async Task Accettazione_salva_il_file_nella_cartella_scelta_senza_sovrascrivere()
    {
        var data = Encoding.ASCII.GetBytes("ciao!");
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
        using var client = Client(handler);

        var first = await client.AcceptAsync("tok", File1, _dir);
        var second = await client.AcceptAsync("tok", File1, _dir);

        Assert.Equal(Path.Combine(_dir, "relazione.pdf"), first);
        Assert.Equal(Path.Combine(_dir, "relazione (1).pdf"), second);
        Assert.Equal(data, await File.ReadAllBytesAsync(first));
        Assert.Equal(2, Directory.GetFiles(_dir).Length); // nessun .part rimasto
        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        Assert.EndsWith("/v1/vpn/files/a1b2/accept", handler.Requests[0].RequestUri!.AbsolutePath);
    }

    [Theory]
    [InlineData("../../evil.txt", "evil.txt")]
    [InlineData("..\\..\\evil.txt", "evil.txt")]
    public async Task Nome_con_percorso_non_esce_dalla_cartella(string serverName, string _)
    {
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4, 5]) });
        using var client = Client(handler);

        var saved = await client.AcceptAsync("t", File1 with { FileName = serverName }, _dir);

        Assert.Equal(Path.GetFullPath(_dir), Path.GetDirectoryName(Path.GetFullPath(saved)));
    }

    [Theory]
    [InlineData("a/b.txt", "a_b.txt")]
    [InlineData("..", "file")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("", "file")]
    [InlineData("fine.txt.", "fine.txt")]
    public void Nome_locale_sicuro(string input, string expected) =>
        Assert.Equal(expected, VpnFileTransferClient.SafeLocalName(input));

    [Fact]
    public async Task Download_incompleto_non_lascia_file_e_da_errore()
    {
        using var client = Client(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2]) }));

        await Assert.ThrowsAsync<IOException>(() => client.AcceptAsync("t", File1, _dir));

        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Accettazione_di_file_sparito_dal_server()
    {
        using var client = Client(new FakeHandler((_, _) => Json(HttpStatusCode.NotFound, """{"error":"not_found","message":"no"}""")));

        var ex = await Assert.ThrowsAsync<SyncServerException>(() => client.AcceptAsync("t", File1, _dir));

        Assert.Equal("not_found", ex.Code);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Rifiuto_chiama_reject_con_il_token()
    {
        var handler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NoContent));
        using var client = Client(handler);

        await client.RejectAsync("tok", File1);

        var req = handler.Requests.Single();
        Assert.EndsWith("/v1/vpn/files/a1b2/reject", req.RequestUri!.AbsolutePath);
        Assert.Equal("Bearer tok", req.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Server_non_raggiungibile_e_server_spento()
    {
        using var down = Client(new ThrowingHandler(new HttpRequestException("giù")));
        await Assert.ThrowsAsync<SyncUnreachableException>(() => down.ListIncomingAsync("t"));

        using var bad = Client(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.BadGateway)));
        var ex = await Assert.ThrowsAsync<SyncUnreachableException>(() => bad.RejectAsync("t", File1));
        Assert.True(ex.ServerDown);
    }

    [Fact]
    public async Task Server_che_non_risponde_scade_con_il_tempo_massimo()
    {
        using var client = Client(new HangingHandler(), TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAsync<SyncUnreachableException>(() => client.ListIncomingAsync("t"));
    }

    [Fact]
    public async Task Annullamento_dell_utente_resta_annullamento()
    {
        using var client = Client(new HangingHandler());
        using var cts = new CancellationTokenSource(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ListIncomingAsync("t", cts.Token));
    }

    [Theory]
    [InlineData(500, "500 byte")]
    [InlineData(2048, "2 KB")]
    [InlineData(1_572_864, "1,5 MB")]
    [InlineData(104_857_600, "100 MB")]
    public void Dimensione_in_italiano(long bytes, string expected) => Assert.Equal(expected, VpnFileModel.FormatSize(bytes));

    [Fact]
    public void Avviso_di_file_ricevuto_ha_nome_pc_e_cartella()
    {
        var path = Path.Combine(_dir, "relazione.pdf");

        Assert.Equal("Ricevuto «relazione.pdf» da Casa", VpnFileModel.ReceivedTitle("relazione.pdf", "Casa"));
        Assert.Contains(_dir, VpnFileModel.ReceivedText(path));
        Assert.Contains("clic", VpnFileModel.ReceivedText(path));
        Assert.Equal("«foto.jpg» inviato a PC-AZIENDA.", VpnFileModel.SentText("PC-AZIENDA", "foto.jpg")); // niente più «deve accettarlo»
    }

    // ---------- cartella di arrivo ----------

    [Fact]
    public void Cartella_scelta_nelle_impostazioni_si_usa_e_si_crea()
    {
        var chosen = Path.Combine(_dir, "Ricevuti");

        Assert.Equal(chosen, VpnFileModel.ReceiveFolder(chosen));
        Assert.True(Directory.Exists(chosen));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Senza_cartella_scelta_si_usa_quella_dei_download(string? chosen) =>
        Assert.Equal(VpnFileModel.DownloadsFolder(), VpnFileModel.ReceiveFolder(chosen));

    [Fact]
    public void Cartella_scelta_che_non_si_puo_usare_diventa_quella_dei_download()
    {
        var blocker = Path.Combine(_dir, "un-file");
        File.WriteAllText(blocker, "x"); // un file al posto della cartella: non si può creare

        Assert.Equal(VpnFileModel.DownloadsFolder(), VpnFileModel.ReceiveFolder(Path.Combine(blocker, "sotto")));
    }

    [Fact]
    public void Su_windows_i_download_sono_una_cartella_vera_del_profilo_o_spostata()
    {
        var downloads = VpnFileModel.DownloadsFolder();

        Assert.True(Path.IsPathFullyQualified(downloads));
        Assert.NotEqual(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), downloads);
    }

    private string LinuxHome(params string[] folders)
    {
        var home = Path.Combine(_dir, "home");
        Directory.CreateDirectory(home);
        foreach (var f in folders)
            Directory.CreateDirectory(Path.Combine(home, f));
        return home;
    }

    [Fact]
    public void Linux_xdg_download_dir_dall_ambiente_vince()
    {
        var home = LinuxHome("Downloads");
        var env = new Dictionary<string, string?> { ["XDG_DOWNLOAD_DIR"] = "/dati/arrivi" };

        Assert.Equal("/dati/arrivi", VpnFileModel.LinuxDownloads(n => env.GetValueOrDefault(n), home));
    }

    [Fact]
    public void Linux_xdg_download_dir_da_user_dirs_dirs_anche_in_italiano()
    {
        var home = LinuxHome("Downloads");
        Directory.CreateDirectory(Path.Combine(home, ".config"));
        File.WriteAllText(Path.Combine(home, ".config", "user-dirs.dirs"),
            "# scritto da xdg-user-dirs-update\nXDG_DESKTOP_DIR=\"$HOME/Scrivania\"\nXDG_DOWNLOAD_DIR=\"$HOME/Scaricati\"\n");

        Assert.Equal(Path.Combine(home, "Scaricati"), VpnFileModel.LinuxDownloads(_ => null, home));
    }

    [Fact]
    public void Linux_user_dirs_dirs_nella_config_di_xdg_config_home()
    {
        var home = LinuxHome();
        var config = Path.Combine(_dir, "altra-config");
        Directory.CreateDirectory(config);
        File.WriteAllText(Path.Combine(config, "user-dirs.dirs"), "XDG_DOWNLOAD_DIR=\"/srv/arrivi\"\n");
        var env = new Dictionary<string, string?> { ["XDG_CONFIG_HOME"] = config };

        Assert.Equal("/srv/arrivi", VpnFileModel.LinuxDownloads(n => env.GetValueOrDefault(n), home));
    }

    [Theory]
    [InlineData(new[] { "Download" }, "Download")]
    [InlineData(new[] { "Downloads" }, "Downloads")]
    [InlineData(new[] { "Download", "Downloads" }, "Download")]
    [InlineData(new string[0], "Downloads")]
    public void Linux_senza_xdg_download_o_downloads_se_c_e(string[] existing, string expected)
    {
        var home = LinuxHome(existing);

        Assert.Equal(Path.Combine(home, expected), VpnFileModel.LinuxDownloads(_ => null, home));
    }

    [Fact]
    public void Linux_xdg_uguale_a_home_vuol_dire_nessuna_cartella()
    {
        var home = LinuxHome("Downloads");
        var env = new Dictionary<string, string?> { ["XDG_DOWNLOAD_DIR"] = "$HOME" };

        Assert.Equal(Path.Combine(home, "Downloads"), VpnFileModel.LinuxDownloads(n => env.GetValueOrDefault(n), home));
    }

    // ---------- coordinatore ----------

    private sealed class Rig
    {
        public bool SignedIn = true;
        public List<IncomingFile> Server = [];
        public Exception? LoadError;
        public string Folder = "/arrivi";
        public List<string> Received = [], Notices = [];
        public Exception? ReceiveError;
        public HashSet<string> Known = [];
        /// <summary>File che sta ricevendo l'altra app (il lucchetto è suo): receive dice falso.</summary>
        public HashSet<string> OtherApp = [];

        public IncomingFilesCoordinator Build() => new(
            () => SignedIn,
            _ => LoadError is null ? Task.FromResult<IReadOnlyList<IncomingFile>>(Server.ToList()) : Task.FromException<IReadOnlyList<IncomingFile>>(LoadError),
            () => Folder,
            (f, folder) =>
            {
                if (ReceiveError is not null)
                    throw ReceiveError;
                if (OtherApp.Contains(f.Id))
                    return false;
                Received.Add(f.Id + "@" + folder);
                return true;
            },
            Notices.Add,
            known: Known.Contains);
    }

    [Fact]
    public void Il_coordinatore_non_ha_piu_un_delegato_per_chiedere()
    {
        // Nessuna domanda possibile: fra i parametri non c'è niente che restituisca una scelta dell'utente.
        var parameters = typeof(IncomingFilesCoordinator).GetConstructors().Single().GetParameters();

        Assert.DoesNotContain(parameters, p => p.Name is "ask" or "reject");
        Assert.Null(typeof(IncomingFilesCoordinator).Assembly.GetType("RdpManager.Core.IncomingFileDecision"));
    }

    [Fact]
    public async Task Coordinatore_riceve_da_solo_nella_cartella_data()
    {
        var rig = new Rig { Server = [File1, File1 with { Id = "c3", FileName = "foto.jpg" }], Folder = "/tmp/x" };

        await rig.Build().CheckAsync();

        Assert.Equal(["a1b2@/tmp/x", "c3@/tmp/x"], rig.Received);
        Assert.Empty(rig.Notices); // l'avviso è a file arrivato, non alla partenza
    }

    [Fact]
    public async Task Coordinatore_la_cartella_si_legge_quando_arriva_il_file()
    {
        var rig = new Rig { Server = [File1] };
        var c = rig.Build();
        rig.Folder = "/cambiata"; // impostazioni cambiate dopo l'avvio

        await c.CheckAsync();

        Assert.Equal(["a1b2@/cambiata"], rig.Received);
    }

    [Fact]
    public async Task Coordinatore_un_file_una_volta_sola_e_salta_quelli_gia_nei_trasferimenti()
    {
        var rig = new Rig { Server = [File1, File1 with { Id = "ripreso" }], Known = ["ripreso"] };
        var c = rig.Build();

        await c.CheckAsync();
        await c.CheckAsync();

        Assert.Equal(["a1b2@/arrivi"], rig.Received);
    }

    [Fact]
    public async Task Coordinatore_file_dell_altra_app_si_salta_in_silenzio_e_si_riprova_al_giro_dopo()
    {
        var rig = new Rig { Server = [File1], OtherApp = ["a1b2"] };
        var c = rig.Build();

        await c.CheckAsync();
        await c.CheckAsync();
        Assert.Empty(rig.Received);
        Assert.Empty(rig.Notices);

        rig.OtherApp.Clear(); // l'altra app l'ha lasciato senza ritirarlo (chiusa o bloccata): lo prende questa
        await c.CheckAsync();
        Assert.Equal(["a1b2@/arrivi"], rig.Received);
    }

    [Fact]
    public async Task Coordinatore_senza_accesso_o_con_server_giu_non_fa_niente()
    {
        var rig = new Rig { Server = [File1], SignedIn = false };
        await rig.Build().CheckAsync();

        rig.SignedIn = true;
        rig.LoadError = new SyncUnreachableException("giù");
        await rig.Build().CheckAsync();

        Assert.Empty(rig.Received);
        Assert.Empty(rig.Notices);
    }

    [Fact]
    public async Task Coordinatore_segnala_la_ricezione_che_non_parte()
    {
        var rig = new Rig { Server = [File1], ReceiveError = new IOException("disco pieno") };

        await rig.Build().CheckAsync();

        Assert.Contains("disco pieno", Assert.Single(rig.Notices));
    }

    [Fact]
    public async Task Coordinatore_non_si_sovrappone()
    {
        var gate = new TaskCompletionSource<IReadOnlyList<IncomingFile>>();
        int loads = 0;
        var c = new IncomingFilesCoordinator(() => true, _ => { loads++; return gate.Task; }, () => "/arrivi",
            (_, _) => true, _ => { });

        var first = c.CheckAsync();
        await c.CheckAsync(); // secondo giro mentre il primo aspetta il server: esce subito
        Assert.Equal(1, loads);
        gate.SetResult([File1]);
        await first.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
