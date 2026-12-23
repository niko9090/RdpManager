using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using RdpManager.Core;

namespace RdpManager.Tests;

/// <summary>Accesso, cambio password e recupero dell'account: il client contro il server vero (rdpm-sync) in memoria.</summary>
public sealed class SyncAccountTests : IAsyncLifetime
{
    private const int Iterations = 1000; // nelle prove il costo vero (600000) non serve
    private const string AdminKey = "chiave-amministrazione-di-prova";
    private const string Password = "frase segreta lunga";

    private sealed class ManualTime : TimeProvider
    {
        private readonly DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class DocAccess(ConnectionsDocument doc) : ISyncDocumentAccess
    {
        public ConnectionsDocument Snapshot() => SyncMerge.Snapshot(doc);
        public bool Apply(Func<ConnectionsDocument, bool> change) => change(doc);
    }

    /// <summary>Un «PC»: documento vivo, servizio di sincronizzazione e cartella propria.</summary>
    private sealed class Pc : IDisposable
    {
        public ConnectionsDocument Doc { get; } = new();
        public SyncService Service { get; }
        public DocAccess Access { get; }
        public string StatePath => Path.Combine(_dir, "sync.json");
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "rdpm-account-client-" + Guid.NewGuid().ToString("N"));

        public Pc()
        {
            // una scheda nella VPN (tunnel su): l'elenco dei PC si chiede all'indirizzo interno, senza legare il socket
            Service = new SyncService(StatePath, Iterations)
            {
                LocalAddresses = () => ["10.66.0.7"],
                InsideHandler = _ => new SocketsHttpHandler { UseProxy = false },
            };
            Access = new DocAccess(Doc);
        }

        public Task<SyncOutcome> SyncAsync() => Service.SyncAsync(Access);

        public void Dispose()
        {
            Service.Dispose();
            try { Directory.Delete(_dir, true); } catch (IOException) { }
        }
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rdpm-account-server-" + Guid.NewGuid().ToString("N"));
    private Microsoft.AspNetCore.Builder.WebApplication _app = null!;
    private string _url = "";
    private readonly List<Pc> _pcs = [];

    /// <summary>Percorso del database SQLite del server di prova (per le prove che lo guardano da vicino).</summary>
    private string DatabasePath => Path.Combine(_dir, "db.sqlite");

    /// <summary>Richieste a <c>/v1/login</c> arrivate al server di prova (contate prima degli endpoint).</summary>
    private int _logins;

    private int Logins => Volatile.Read(ref _logins);

    /// <summary>Tutte le richieste arrivate al server di prova.</summary>
    private int _requests;

    private int Requests => Volatile.Read(ref _requests);

    /// <summary>Scritture del documento con <c>PUT /v1/document</c> arrivate al server di prova.</summary>
    private int _documentPuts;

    private int DocumentPuts => Volatile.Read(ref _documentPuts);

    public Task InitializeAsync()
    {
        var options = new RdpmSync.SyncOptions
        {
            DatabasePath = DatabasePath,
            AdminKey = AdminKey,
            ServerHashIterations = 1000,
            WebKdfIterations = 1000,
            MaxDocumentBytes = 1024 * 1024,
        };
        _app = RdpmSync.SyncApp.Build(options, new ManualTime(), "http://127.0.0.1:0");
        _app.Use(async (HttpContext ctx, RequestDelegate next) =>
        {
            Interlocked.Increment(ref _requests);
            if (ctx.Request.Path.Equals("/v1/login", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref _logins);
            if (HttpMethods.IsPut(ctx.Request.Method) && ctx.Request.Path.Equals("/v1/document", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref _documentPuts);
            await next(ctx);
        });
        _app.Start();
        _url = _app.Urls.First();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var pc in _pcs)
            pc.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private Pc NewPc()
    {
        var pc = new Pc();
        _pcs.Add(pc);
        return pc;
    }

    private static string Auth(string user, string password) => SyncCrypto.Derive(user, password, Iterations).AuthSecret;

    private async Task CreateAccountAsync(string user = "mario", string password = Password)
    {
        using var http = new HttpClient { BaseAddress = new Uri(_url) };
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/admin/accounts")
        {
            Content = JsonContent.Create(new { username = user, password = Auth(user, password) }),
        };
        req.Headers.Add("X-Admin-Key", AdminKey);
        (await http.SendAsync(req)).EnsureSuccessStatusCode();
    }

    private async Task<Pc> SignedInPcAsync(string user = "mario", string password = Password)
    {
        var pc = NewPc();
        await pc.Service.SignInAsync(_url, user, password);
        return pc;
    }

    /// <summary>Accesso diretto al server (senza SyncService) per le prove sul client HTTP.</summary>
    private async Task<(SyncHttp Http, string Token)> LoginDirectAsync(string user = "mario", string password = Password)
    {
        var http = new SyncHttp(_url);
        var login = await http.LoginAsync(user, Auth(user, password), "prova");
        return (http, login.Token);
    }

    private static byte[] FakeBlob(byte seed) => Enumerable.Range(0, 64).Select(i => (byte)(seed + i)).ToArray();

    private const string PasswordChangedText = "La password dell'account è cambiata: esci e accedi con quella nuova";

    /// <summary>Connessione con password (per controllare alla fine che la password si legga ancora).</summary>
    private static RdpConnection Conn(string name) =>
        new() { Name = name, Host = "host-" + name.ToLowerInvariant(), Username = "utente", Password = "pw-" + name };

    private static string[] Names(ConnectionsDocument d) => d.Connections.Select(c => c.Name).Order().ToArray();

    private static void AssertPasswordsReadable(ConnectionsDocument d) =>
        Assert.All(d.Connections, c => Assert.Equal("pw-" + c.Name, c.Password));

    private RdpmSync.Store ServerStore() => new(DatabasePath, new ManualTime());

    /// <summary>Esegue un'istruzione direttamente sul database del server; restituisce le righe toccate.</summary>
    private int ServerSql(string sql)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = false }.ToString();
        using var c = new SqliteConnection(cs);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteNonQuery();
    }

    /// <summary>Toglie il documento direttamente dal database del server (come se sparisse).</summary>
    private void DeleteServerDocument() => Assert.Equal(1, ServerSql("DELETE FROM documents"));

    /// <summary>Reimpostazione dell'amministratore (come la pagina web): password provvisoria, generazione + 1, token revocati.</summary>
    private void ResetPassword(string temporary, string user = "mario")
    {
        var store = ServerStore();
        var account = store.FindAccount(user) ?? throw new InvalidOperationException("account mancante");
        Assert.True(store.ResetPassword(account.Id, Auth(user, temporary), 1000, out _));
    }

    /// <summary>Il documento del server aperto con la password data (chiave e password delle connessioni).</summary>
    private async Task<(ConnectionsDocument Doc, RemoteDocument Remote)> ServerDocumentAsync(string password, string user = "mario")
    {
        var (http, token) = await LoginDirectAsync(user, password);
        using (http)
        {
            var remote = await http.GetDocumentAsync(token, null);
            Assert.Equal(RemoteDocumentKind.Found, remote.Kind);
            var plain = SyncCrypto.Open(SyncCrypto.Derive(user, password, Iterations).EncryptionKey, user, remote.Blob!);
            Assert.NotNull(plain);
            return (RdpmFile.Import(Encoding.UTF8.GetString(plain), password), remote);
        }
    }

    private static byte[] SealDocument(ConnectionsDocument doc, string password, string user = "mario", bool newerFormat = false)
    {
        var json = RdpmFile.Export(doc, password, Iterations);
        if (newerFormat)
        {
            // .rdpm di una versione del formato che questo RdpManager non conosce ancora.
            var marker = $"\"version\": {RdpmFile.FormatVersion}";
            var at = json.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(at >= 0, "versione non trovata nel .rdpm");
            json = json[..at] + $"\"version\": {RdpmFile.FormatVersion + 1}" + json[(at + marker.Length)..];
        }
        return SyncCrypto.Seal(SyncCrypto.Derive(user, password, Iterations).EncryptionKey, user, Encoding.UTF8.GetBytes(json));
    }

    private const string UnreadableText =
        "Documento sul server non leggibile: password diversa o dati danneggiati. Non ho cambiato niente.";

    private const string RejectedText = "Utente o password dell'account non più validi: esci e accedi di nuovo.";

    /// <summary>Cambio password fatto da un altro client direttamente sul server, con il documento rifatto con quella nuova.</summary>
    private async Task ChangePasswordElsewhereAsync(string from, string to, string user = "mario")
    {
        var (doc, remote) = await ServerDocumentAsync(from, user);
        var (http, token) = await LoginDirectAsync(user, from);
        using (http)
            await http.ChangePasswordAsync(token, Auth(user, from), Auth(user, to), SealDocument(doc, to, user), remote.Etag);
    }

    private static string? SavedPassword(SyncState state) =>
        PasswordProtector.TryUnprotect(state.ProtectedPassword, out var saved) ? saved : null;

    private const string Temporary = "abcd-efgh-jkmn-pqrs";

    private const string TemporaryText = "Scegli la tua password per sincronizzare le connessioni.";

    /// <summary>Il documento com'è nel database del server (byte cifrati, versione, generazione).</summary>
    private RdpmSync.DocumentInfo? StoredDocument(string user = "mario")
    {
        var store = ServerStore();
        return store.GetDocument(store.FindAccount(user)!.Id);
    }

    /// <summary>Uscita dalla provvisoria come la fa marshmelloVPN: senza documento (non lo sa rifare).</summary>
    private async Task ChangeWithoutDocumentAsync(string from, string to, string user = "mario")
    {
        var (http, token) = await LoginDirectAsync(user, from);
        using (http)
            await http.ChangePasswordAsync(token, Auth(user, from), Auth(user, to), null, null);
    }

    // ---------- sincronizzazione che non cancella (Task 5) ----------

    [Fact]
    public async Task Documento_sparito_dal_server_non_cancella_le_connessioni()
    {
        await CreateAccountAsync();
        var pc = await SignedInPcAsync();
        pc.Doc.Connections.AddRange([Conn("Uno"), Conn("Due"), Conn("Tre")]);
        Assert.Equal(SyncStatus.Synced, (await pc.SyncAsync()).Status);

        DeleteServerDocument();

        var outcome = await pc.SyncAsync();
        Assert.True(outcome.Ok, outcome.Message);
        Assert.Equal(["Due", "Tre", "Uno"], Names(pc.Doc));
        AssertPasswordsReadable(pc.Doc);
        var (server, _) = await ServerDocumentAsync(Password);
        Assert.Equal(["Due", "Tre", "Uno"], Names(server));
        AssertPasswordsReadable(server);
        Assert.Equal(1, pc.Service.State.Generation);
    }

    [Fact]
    public async Task Dopo_la_reimpostazione_le_modifiche_non_sincronizzate_restano()
    {
        const string NewPassword = "nuova frase segreta lunga";
        await CreateAccountAsync();
        var a = await SignedInPcAsync();
        a.Doc.Connections.AddRange([Conn("Uno"), Conn("Due")]);
        Assert.Equal(SyncStatus.Synced, (await a.SyncAsync()).Status);
        var b = await SignedInPcAsync();
        Assert.True((await b.SyncAsync()).Ok);
        Assert.Equal(["Due", "Uno"], Names(b.Doc));

        // B aggiunge «Tre» e sincronizza (A spento: non la riceve), poi «Quattro» senza sincronizzare.
        b.Doc.Connections.Add(Conn("Tre"));
        Assert.Equal(SyncStatus.Synced, (await b.SyncAsync()).Status);
        b.Doc.Connections.Add(Conn("Quattro"));

        ResetPassword(Temporary);

        // A entra con la provvisoria: non sincronizza finché non sceglie la sua password, poi manda il suo elenco cifrato con
        // quella (il documento di prima, cifrato con la password vecchia, non si legge più).
        await a.Service.SignInAsync(_url, "mario", Temporary);
        Assert.Equal(SyncStatus.TemporaryPassword, (await a.SyncAsync()).Status);
        await a.Service.ChangePasswordAsync(a.Access, Temporary, NewPassword);
        Assert.Equal(["Due", "Uno"], Names(a.Doc));

        // B ha ancora la password di prima della reimpostazione: «cambiata» (non «non più valida»).
        var refused = await b.SyncAsync();
        Assert.Equal(SyncStatus.AuthFailed, refused.Status);
        Assert.Equal(PasswordChangedText, refused.Message);

        // B entra con la password nuova (senza uscire: tiene la sua base) e unisce senza cancellare niente.
        await b.Service.SignInAsync(_url, "mario", NewPassword);
        Assert.True((await b.SyncAsync()).Ok);
        Assert.True((await a.SyncAsync()).Ok);

        string[] all = ["Due", "Quattro", "Tre", "Uno"];
        Assert.Equal(all, Names(a.Doc));
        Assert.Equal(all, Names(b.Doc));
        AssertPasswordsReadable(a.Doc);
        AssertPasswordsReadable(b.Doc);
        var (server, remote) = await ServerDocumentAsync(NewPassword);
        Assert.Equal(all, Names(server));
        AssertPasswordsReadable(server);
        Assert.Equal(remote.Generation, a.Service.State.Generation);
        Assert.Equal(remote.Generation, b.Service.State.Generation);
        Assert.Equal(3, remote.Generation);
    }

    [Fact]
    public async Task Con_la_stessa_generazione_un_documento_illeggibile_non_si_tocca()
    {
        await CreateAccountAsync();
        var pc = await SignedInPcAsync();
        pc.Doc.Connections.Add(Conn("Uno"));
        Assert.Equal(SyncStatus.Synced, (await pc.SyncAsync()).Status);

        // Un blob cifrato con un'altra chiave, scritto senza cambi di password (stessa generazione).
        var (http, token) = await LoginDirectAsync();
        using (http)
        {
            var current = await http.GetDocumentAsync(token, null);
            var foreign = SyncCrypto.Seal(new byte[32], "mario", Encoding.UTF8.GetBytes("{}"));
            var put = await http.PutDocumentAsync(token, foreign, current.Etag);
            Assert.False(put.Conflict);
            Assert.Equal(current.Generation, put.Generation);

            pc.Doc.Connections.Add(Conn("Due"));
            foreach (var oldState in new[] { false, true })
            {
                // Anche con lo stato di RdpManager 1.22 (generazione sconosciuta = 1).
                if (oldState)
                    pc.Service.State.Generation = null;
                var outcome = await pc.SyncAsync();
                Assert.Equal(SyncStatus.Unreadable, outcome.Status);
                Assert.Equal("Documento sul server non leggibile: password diversa o dati danneggiati. Non ho cambiato niente.",
                    outcome.Message);
                Assert.Equal(["Due", "Uno"], Names(pc.Doc));
                var after = await http.GetDocumentAsync(token, null);
                Assert.Equal(foreign, after.Blob);
                Assert.Equal(put.Etag, after.Etag);
            }
        }
    }

    [Fact]
    public async Task Password_cambiata_altrove_niente_riaccessi_a_ripetizione()
    {
        const string NewPassword = "nuova frase segreta lunga";
        await CreateAccountAsync();
        var pc = await SignedInPcAsync();
        pc.Doc.Connections.AddRange([Conn("Uno"), Conn("Due")]);
        Assert.Equal(SyncStatus.Synced, (await pc.SyncAsync()).Status);

        // Un altro PC cambia la password e rifà il documento con quella nuova.
        var (doc, remote) = await ServerDocumentAsync(Password);
        var (http, token) = await LoginDirectAsync();
        using (http)
            await http.ChangePasswordAsync(token, Auth("mario", Password), Auth("mario", NewPassword),
                SealDocument(doc, NewPassword), remote.Etag);

        var before = Logins;
        for (int i = 0; i < 3; i++)
        {
            var outcome = await pc.SyncAsync();
            Assert.Equal(SyncStatus.AuthFailed, outcome.Status);
            Assert.Equal(PasswordChangedText, outcome.Message);
        }
        Assert.Equal(1, Logins - before);
        Assert.True(pc.Service.State.PasswordChanged);

        // Neanche le chiamate della VPN e dei file rifanno l'accesso.
        var vpn = await Assert.ThrowsAsync<SyncServerException>(() => pc.Service.GetVpnDevicesAsync());
        Assert.Equal("password_changed", vpn.Code);
        Assert.Equal(PasswordChangedText, vpn.Message);
        var files = await Assert.ThrowsAsync<SyncServerException>(() => pc.Service.GetIncomingFilesAsync());
        Assert.Equal("password_changed", files.Code);
        var register = await Assert.ThrowsAsync<SyncServerException>(() => pc.Service.RequestVpnAsync("pc-prova", "chiave"));
        Assert.Equal("password_changed", register.Code);
        Assert.Equal(1, Logins - before);

        // Dopo un riavvio del programma vale ancora (salvato in sync.json).
        using (var restarted = new SyncService(pc.StatePath, Iterations))
        {
            var outcome = await restarted.SyncAsync(pc.Access);
            Assert.Equal(SyncStatus.AuthFailed, outcome.Status);
            Assert.Equal(PasswordChangedText, outcome.Message);
        }
        Assert.Equal(1, Logins - before);

        // Rifatto l'accesso con la password nuova, si sincronizza di nuovo e non si perde niente.
        await pc.Service.SignInAsync(_url, "mario", NewPassword);
        Assert.False(pc.Service.State.PasswordChanged);
        Assert.True((await pc.SyncAsync()).Ok);
        Assert.Equal(["Due", "Uno"], Names(pc.Doc));
        AssertPasswordsReadable(pc.Doc);
    }

    [Fact]
    public async Task Il_documento_illeggibile_di_prima_si_rifa_anche_con_l_elenco_vuoto()
    {
        const string NewPassword = "nuova frase segreta lunga";
        await CreateAccountAsync();
        var a = await SignedInPcAsync();
        a.Doc.Connections.Add(Conn("Uno"));
        Assert.Equal(SyncStatus.Synced, (await a.SyncAsync()).Status);

        // Reimpostazione, poi la password scelta da marshmelloVPN: senza documento, quindi resta quello di prima.
        ResetPassword(Temporary);
        await ChangeWithoutDocumentAsync(Temporary, NewPassword);
        Assert.Equal(1, StoredDocument()!.Generation);

        // Il primo a entrare con la password nuova è un PC senza connessioni: il documento di prima va rifatto lo stesso,
        // altrimenti al giro dopo (stessa generazione) resterebbe «non leggibile» per sempre.
        var c = await SignedInPcAsync(password: NewPassword);
        Assert.True((await c.SyncAsync()).Ok);
        Assert.Empty(Names((await ServerDocumentAsync(NewPassword)).Doc));
        c.Doc.Connections.Add(Conn("Due"));
        Assert.Equal(SyncStatus.Synced, (await c.SyncAsync()).Status);

        // A (con la sua connessione) entra con la password nuova e unisce: niente si perde.
        await a.Service.SignInAsync(_url, "mario", NewPassword);
        Assert.True((await a.SyncAsync()).Ok);
        Assert.True((await c.SyncAsync()).Ok);
        Assert.Equal(["Due", "Uno"], Names(a.Doc));
        Assert.Equal(["Due", "Uno"], Names(c.Doc));
        AssertPasswordsReadable(a.Doc);
        AssertPasswordsReadable(c.Doc);
    }

    [Fact]
    public async Task Un_documento_di_formato_piu_recente_non_si_sostituisce()
    {
        await CreateAccountAsync();
        var newer = SealDocument(new ConnectionsDocument { Connections = [Conn("Futuro")] }, Password, newerFormat: true);
        var (http, token) = await LoginDirectAsync();
        using (http)
            Assert.False((await http.PutDocumentAsync(token, newer, null)).Conflict);

        // Generazione 2 con la stessa password: il documento (generazione 1) si decifra ancora, ma non si importa. (Obbligo di
        // cambiarla tolto: con la provvisoria il documento non si tocca comunque.)
        ResetPassword(Password);
        Assert.Equal(1, ServerSql("UPDATE accounts SET must_change_password = 0"));
        var pc = await SignedInPcAsync(); // PC nuovo: generazione sconosciuta = 1, «diversa» da 2
        pc.Doc.Connections.Add(Conn("Uno"));
        var outcome = await pc.SyncAsync();
        Assert.Equal(SyncStatus.Unreadable, outcome.Status);
        Assert.Equal("Documento sul server scritto da una versione più recente di RdpManager: aggiorna il programma. Non ho cambiato niente.",
            outcome.Message);
        Assert.Equal(["Uno"], Names(pc.Doc));

        var (http2, token2) = await LoginDirectAsync();
        using (http2)
        {
            var after = await http2.GetDocumentAsync(token2, null);
            Assert.Equal(newer, after.Blob);
            Assert.Equal(1, after.DocumentGeneration);
            Assert.Equal(2, after.Generation);
        }
    }

    [Fact]
    public async Task Un_documento_illeggibile_della_generazione_attuale_non_si_sostituisce()
    {
        const string NewPassword = "nuova frase segreta lunga";
        await CreateAccountAsync();
        var a = await SignedInPcAsync();
        a.Doc.Connections.AddRange([Conn("Uno"), Conn("Due")]);
        Assert.Equal(SyncStatus.Synced, (await a.SyncAsync()).Status);

        // Un altro PC cambia la password e rifà il documento (generazione 2)...
        var (doc, remote) = await ServerDocumentAsync(Password);
        var (http, token) = await LoginDirectAsync();
        using (http)
            await http.ChangePasswordAsync(token, Auth("mario", Password), Auth("mario", NewPassword),
                SealDocument(doc, NewPassword), remote.Etag);

        // ...poi il documento si rovina sul server, alla stessa generazione.
        var (http2, token2) = await LoginDirectAsync(password: NewPassword);
        using (http2)
        {
            var current = await http2.GetDocumentAsync(token2, null);
            var damaged = (byte[])current.Blob!.Clone();
            damaged[20] ^= 1;
            Assert.False((await http2.PutDocumentAsync(token2, damaged, current.Etag)).Conflict);

            // Un PC nuovo (generazione sconosciuta = 1, «diversa» da 2) non lo sostituisce: per gli altri PC sarebbe una
            // cancellazione di tutto ciò che lui non ha.
            var pc = await SignedInPcAsync(password: NewPassword);
            pc.Doc.Connections.Add(Conn("Tre"));
            var outcome = await pc.SyncAsync();
            Assert.Equal(SyncStatus.Unreadable, outcome.Status);
            Assert.Equal(UnreadableText, outcome.Message);
            Assert.Equal(["Tre"], Names(pc.Doc));
            var after = await http2.GetDocumentAsync(token2, null);
            Assert.Equal(damaged, after.Blob);
            Assert.Equal(2, after.DocumentGeneration);
            Assert.Equal(2, after.Generation);
        }
    }

    [Fact]
    public async Task Dopo_un_documento_sparito_un_conflitto_non_riporta_la_base_vecchia()
    {
        await CreateAccountAsync();
        var a = await SignedInPcAsync();
        a.Doc.Connections.AddRange([Conn("Uno"), Conn("Due"), Conn("Tre")]);
        Assert.Equal(SyncStatus.Synced, (await a.SyncAsync()).Status);
        var uno = a.Doc.Connections.Single(c => c.Name == "Uno").Clone();

        DeleteServerDocument();

        // Mentre A lo ricrea, un altro PC che ha solo «Uno» lo ricrea per primo: il PUT di A va in conflitto.
        a.Service.BeforePutForTests = async () =>
        {
            var (http, token) = await LoginDirectAsync();
            using (http)
                Assert.False((await http.PutDocumentAsync(token,
                    SealDocument(new ConnectionsDocument { Connections = [uno] }, Password), null)).Conflict);
        };
        var outcome = await a.SyncAsync();
        Assert.True(outcome.Ok, outcome.Message);
        Assert.Equal(["Due", "Tre", "Uno"], Names(a.Doc));
        Assert.Equal(["Due", "Tre", "Uno"], Names((await ServerDocumentAsync(Password)).Doc));
    }

    [Fact]
    public async Task Documento_ricreato_da_un_altro_PC_non_cancella_quello_che_non_aveva()
    {
        await CreateAccountAsync();
        var a = await SignedInPcAsync();
        a.Doc.Connections.Add(Conn("Uno"));
        Assert.Equal(SyncStatus.Synced, (await a.SyncAsync()).Status);
        var c = await SignedInPcAsync();
        Assert.True((await c.SyncAsync()).Ok);
        a.Doc.Connections.Add(Conn("Due"));
        Assert.Equal(SyncStatus.Synced, (await a.SyncAsync()).Status);
        a.Doc.Connections.Add(Conn("Tre"));
        Assert.Equal(SyncStatus.Synced, (await a.SyncAsync()).Status);

        DeleteServerDocument();

        // C, rimasto spento con solo «Uno», ricrea il documento per primo (versione 1).
        Assert.True((await c.SyncAsync()).Ok);
        Assert.Equal(["Uno"], Names((await ServerDocumentAsync(Password)).Doc));

        // A trova una versione più bassa della sua: non è il documento su cui ha la base, quindi unisce senza.
        Assert.True((await a.SyncAsync()).Ok);
        Assert.Equal(["Due", "Tre", "Uno"], Names(a.Doc));
        Assert.True((await c.SyncAsync()).Ok);
        Assert.Equal(["Due", "Tre", "Uno"], Names(c.Doc));
        Assert.Equal(["Due", "Tre", "Uno"], Names((await ServerDocumentAsync(Password)).Doc));
    }

    [Fact]
    public async Task Generazione_nuova_con_il_documento_invariato_si_rilegge_lo_stesso()
    {
        const string NewPassword = "nuova frase segreta lunga";
        await CreateAccountAsync();
        var pc = await SignedInPcAsync();
        pc.Doc.Connections.Add(Conn("Uno"));
        Assert.Equal(SyncStatus.Synced, (await pc.SyncAsync()).Status);

        // Reimpostazione che non cambia l'ETag del documento (senza modifiche locali il server risponderebbe 304), poi la
        // password scelta da marshmelloVPN, senza documento.
        ResetPassword(Temporary);
        Assert.Equal(1, ServerSql("UPDATE documents SET version = version - 1"));
        await ChangeWithoutDocumentAsync(Temporary, NewPassword);

        await pc.Service.SignInAsync(_url, "mario", NewPassword);
        Assert.Equal(SyncStatus.Synced, (await pc.SyncAsync()).Status);
        var (server, remote) = await ServerDocumentAsync(NewPassword);
        Assert.Equal(["Uno"], Names(server));
        Assert.Equal(remote.Generation, pc.Service.State.Generation);

        pc.Doc.Connections.Add(Conn("Due"));
        Assert.Equal(SyncStatus.Synced, (await pc.SyncAsync()).Status);
        Assert.Equal(["Due", "Uno"], Names((await ServerDocumentAsync(NewPassword)).Doc));
        AssertPasswordsReadable(pc.Doc);
    }

    [Fact]
    public async Task Il_login_porta_generazione_e_obbligo_di_cambio()
    {
        await CreateAccountAsync();
        using var http = new SyncHttp(_url);
        var login = await http.LoginAsync("mario", Auth("mario", Password), "prova");
        Assert.False(string.IsNullOrEmpty(login.Token));
        Assert.False(login.MustChangePassword);
        Assert.NotNull(login.Generation);
    }

    [Fact]
    public async Task Il_documento_porta_la_generazione()
    {
        await CreateAccountAsync();
        var (http, token) = await LoginDirectAsync();
        using (http)
        {
            var login = await http.LoginAsync("mario", Auth("mario", Password), "prova");
            var vuoto = await http.GetDocumentAsync(token, null);
            Assert.Equal(RemoteDocumentKind.Missing, vuoto.Kind);
            Assert.Equal(login.Generation, vuoto.Generation);

            var put = await http.PutDocumentAsync(token, FakeBlob(1), null);
            Assert.False(put.Conflict);
            Assert.Equal(login.Generation, put.Generation);

            var letto = await http.GetDocumentAsync(token, null);
            Assert.Equal(RemoteDocumentKind.Found, letto.Kind);
            Assert.Equal(login.Generation, letto.Generation);

            var uguale = await http.GetDocumentAsync(token, letto.Etag);
            Assert.Equal(RemoteDocumentKind.NotModified, uguale.Kind);
            Assert.Equal(login.Generation, uguale.Generation);

            var conflitto = await http.PutDocumentAsync(token, FakeBlob(2), null);
            Assert.True(conflitto.Conflict);
            Assert.Equal(login.Generation, conflitto.Generation);
        }
    }

    [Fact]
    public async Task ChangePasswordAsync_porta_gli_errori_del_server()
    {
        await CreateAccountAsync();
        var (http, token) = await LoginDirectAsync();
        using (http)
        {
            var attuale = Auth("mario", Password);
            var nuova = Auth("mario", "altra frase segreta");

            // Stessa password di prima.
            var stessa = await Assert.ThrowsAsync<SyncServerException>(
                () => http.ChangePasswordAsync(token, attuale, attuale, null, null));
            Assert.Equal("same_password", stessa.Code);

            // Con un documento sul server serve quello cifrato con la password nuova.
            var put = await http.PutDocumentAsync(token, FakeBlob(1), null);
            var manca = await Assert.ThrowsAsync<SyncServerException>(
                () => http.ChangePasswordAsync(token, attuale, nuova, null, null));
            Assert.Equal("document_required", manca.Code);

            // Documento cambiato da un altro PC nel frattempo (ETag vecchio).
            await http.PutDocumentAsync(token, FakeBlob(2), put.Etag);
            var conflitto = await Assert.ThrowsAsync<SyncServerException>(
                () => http.ChangePasswordAsync(token, attuale, nuova, FakeBlob(3), put.Etag));
            Assert.Equal("conflict", conflitto.Code);
        }
    }

    [Fact]
    public async Task ChangePasswordAsync_cambia_la_password_e_restituisce_etag_e_generazione()
    {
        await CreateAccountAsync();
        var (http, token) = await LoginDirectAsync();
        using (http)
        {
            var prima = await http.LoginAsync("mario", Auth("mario", Password), "prova");
            var put = await http.PutDocumentAsync(token, FakeBlob(1), null);
            var esito = await http.ChangePasswordAsync(token, Auth("mario", Password), Auth("mario", "altra frase segreta"), FakeBlob(2), put.Etag);
            Assert.NotNull(esito.Etag);
            Assert.NotEqual(put.Etag, esito.Etag);
            Assert.True(esito.Generation > prima.Generation);

            var dopo = await http.LoginAsync("mario", Auth("mario", "altra frase segreta"), "prova");
            Assert.Equal(esito.Generation, dopo.Generation);
        }
    }

    [Fact]
    public void Lo_stato_vecchio_senza_generazione_si_legge()
    {
        var path = Path.Combine(Path.GetTempPath(), "rdpm-stato-vecchio-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, """
                {
                  "ServerUrl": "http://127.0.0.1:1",
                  "Username": "mario",
                  "ProtectedPassword": "x",
                  "Etag": "\"v3\""
                }
                """);
            var state = SyncState.Load(path);
            Assert.Equal("mario", state.Username);
            Assert.Null(state.Generation);
            Assert.False(state.MustChangePassword);

            state.Generation = 7;
            state.MustChangePassword = true;
            state.Save(path);
            var riletto = SyncState.Load(path);
            Assert.Equal(7, riletto.Generation);
            Assert.True(riletto.MustChangePassword);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---------- cambio password e primo accesso con la provvisoria (Task 6) ----------

    [Fact]
    public async Task Cambio_password_e_l_altro_PC_si_riallinea()
    {
        const string NewPassword = "nuova frase segreta lunga";
        await CreateAccountAsync();
        var a = await SignedInPcAsync();
        a.Doc.Connections.AddRange([Conn("Uno"), Conn("Due")]);
        Assert.Equal(SyncStatus.Synced, (await a.SyncAsync()).Status);
        var b = await SignedInPcAsync();
        Assert.True((await b.SyncAsync()).Ok);
        b.Doc.Connections.Add(Conn("Tre")); // non ancora sincronizzata

        await a.Service.ChangePasswordAsync(a.Access, Password, NewPassword);

        // A: password nuova salvata, stesso token (nessun nuovo accesso), già allineato col documento rifatto.
        Assert.Equal(NewPassword, SavedPassword(a.Service.State));
        Assert.Equal(NewPassword, SavedPassword(SyncState.Load(a.StatePath)));
        var logins = Logins;
        Assert.Equal(SyncStatus.UpToDate, (await a.SyncAsync()).Status);
        Assert.Equal(0, Logins - logins);

        // B ha ancora la password di prima: gli si dice, poi entra con la nuova e si riallinea senza perdere niente.
        var refused = await b.SyncAsync();
        Assert.Equal(SyncStatus.AuthFailed, refused.Status);
        Assert.Equal(PasswordChangedText, refused.Message);
        var signIn = await b.Service.SignInAsync(_url, "mario", NewPassword);
        Assert.False(signIn.MustChangePassword);
        Assert.True((await b.SyncAsync()).Ok);
        Assert.True((await a.SyncAsync()).Ok);

        string[] all = ["Due", "Tre", "Uno"];
        Assert.Equal(all, Names(a.Doc));
        Assert.Equal(all, Names(b.Doc));
        AssertPasswordsReadable(a.Doc);
        AssertPasswordsReadable(b.Doc);
        var (server, remote) = await ServerDocumentAsync(NewPassword);
        Assert.Equal(all, Names(server));
        AssertPasswordsReadable(server);
        Assert.Equal(2, remote.Generation);
        Assert.Equal(2, a.Service.State.Generation);
        Assert.Equal(2, b.Service.State.Generation);
    }

    [Fact]
    public async Task Cambio_password_con_un_salvataggio_in_mezzo()
    {
        const string NewPassword = "nuova frase segreta lunga";
        await CreateAccountAsync();
        var a = await SignedInPcAsync();
        a.Doc.Connections.Add(Conn("Uno"));
        Assert.Equal(SyncStatus.Synced, (await a.SyncAsync()).Status);
        var b = await SignedInPcAsync();
        Assert.True((await b.SyncAsync()).Ok);

        // Tra la sincronizzazione di A e il suo cambio, B salva una connessione nuova: il cambio va in conflitto.
        int saves = 0;
        a.Service.BeforePutForTests = async () =>
        {
            saves++;
            b.Doc.Connections.Add(Conn("DiB"));
            Assert.Equal(SyncStatus.Synced, (await b.SyncAsync()).Status);
        };
        await a.Service.ChangePasswordAsync(a.Access, Password, NewPassword);

        Assert.Equal(1, saves);
        Assert.Equal(["DiB", "Uno"], Names(a.Doc));
        var (server, _) = await ServerDocumentAsync(NewPassword);
        Assert.Equal(["DiB", "Uno"], Names(server));
        AssertPasswordsReadable(server);

        await b.Service.SignInAsync(_url, "mario", NewPassword);
        Assert.True((await b.SyncAsync()).Ok);
        Assert.Equal(["DiB", "Uno"], Names(b.Doc));
        AssertPasswordsReadable(b.Doc);
    }

    /// <summary>
    /// Una chiamata della VPN o dei file partita prima di un cambio password aspetta il suo turno: quando tocca a lei deve
    /// usare la password nuova (riletta dentro il blocco), non quella vecchia letta prima di aspettare, altrimenti il server
    /// la rifiuta e il PC resterebbe bloccato («password cambiata»).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Una_chiamata_partita_prima_del_cambio_password_usa_la_password_nuova(bool registraVpn)
    {
        const string NewPassword = "nuova frase segreta lunga";
        await CreateAccountAsync();
        var a = await SignedInPcAsync();
        a.Doc.Connections.Add(Conn("Uno"));
        Assert.Equal(SyncStatus.Synced, (await a.SyncAsync()).Status);

        Task? late = null;
        a.Service.BeforePutForTests = () =>
        {
            // Il cambio tiene il blocco: la chiamata parte ora, legge la password di prima e si mette in attesa.
            late = registraVpn
                ? a.Service.RequestVpnAsync("pc-prova", "chiave")
                : a.Service.GetVpnDevicesAsync();
            return Task.CompletedTask;
        };
        // Appena il cambio è fatto il token salvato scade: quando tocca alla chiamata deve rifare l'accesso.
        a.Service.AfterChangeForTests = () => a.Service.State.ProtectedToken = "";
        await a.Service.ChangePasswordAsync(a.Access, Password, NewPassword);
        Assert.NotNull(late);
        try { await late!; }
        catch (SyncServerException ex) { Assert.NotEqual("password_changed", ex.Code); Assert.NotEqual("invalid_credentials", ex.Code); }

        Assert.False(a.Service.State.PasswordChanged);
        Assert.False(a.Service.State.CredentialsRejected);
        Assert.Equal(NewPassword, SavedPassword(a.Service.State));
        Assert.True((await a.SyncAsync()).Ok);
    }

    [Fact]
    public async Task Cambio_password_con_salvataggi_continui_si_ferma_e_non_cambia_niente()
    {
        const string NewPassword = "nuova frase segreta lunga";
        await CreateAccountAsync();
        var a = await SignedInPcAsync();
        a.Doc.Connections.Add(Conn("Uno"));
        Assert.Equal(SyncStatus.Synced, (await a.SyncAsync()).Status);
        var b = await SignedInPcAsync();
        Assert.True((await b.SyncAsync()).Ok);

        // B salva prima di ogni tentativo di A: dopo il primo e tre nuovi tentativi A rinuncia.
        int saves = 0;
        Func<Task>? save = null;
        save = async () =>
        {
            saves++;
            b.Doc.Connections.Add(Conn("DiB" + saves));
            Assert.Equal(SyncStatus.Synced, (await b.SyncAsync()).Status);
            a.Service.BeforePutForTests = save;
        };
        a.Service.BeforePutForTests = save;
        var ex = await Assert.ThrowsAsync<SyncServerException>(() => a.Service.ChangePasswordAsync(a.Access, Password, NewPassword));
        a.Service.BeforePutForTests = null;
        Assert.Equal("conflict", ex.Code);
        Assert.Equal(4, saves);

        // La password non è cambiata: si sincronizza ancora con quella di prima e non si perde niente.
        Assert.Equal(Password, SavedPassword(a.Service.State));
        Assert.True((await a.SyncAsync()).Ok);
        Assert.True((await b.SyncAsync()).Ok);
        string[] all = ["DiB1", "DiB2", "DiB3", "DiB4", "Uno"];
        Assert.Equal(all, Names(a.Doc));
        Assert.Equal(all, Names(b.Doc));
        var (server, remote) = await ServerDocumentAsync(Password);
        Assert.Equal(all, Names(server));
        Assert.Equal(1, remote.Generation);
    }

    [Fact]
    public async Task Password_attuale_sbagliata_non_cambia_niente()
    {
        const string NewPassword = "nuova frase segreta lunga";
        await CreateAccountAsync();
        var a = await SignedInPcAsync();
        a.Doc.Connections.Add(Conn("Uno"));
        Assert.Equal(SyncStatus.Synced, (await a.SyncAsync()).Status);
        var stateBefore = File.ReadAllText(a.StatePath);

        var requests = Requests;
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => a.Service.ChangePasswordAsync(a.Access, "password sbagliata", NewPassword));
        Assert.Equal("La password attuale non è giusta", ex.Message);
        Assert.Equal(0, Requests - requests); // nessuna chiamata al server
        Assert.Equal(stateBefore, File.ReadAllText(a.StatePath));
        Assert.Equal(Password, SavedPassword(a.Service.State));

        // Sul server tutto come prima: stessa password, documento leggibile con quella.
        var (server, remote) = await ServerDocumentAsync(Password);
        Assert.Equal(["Uno"], Names(server));
        Assert.Equal(1, remote.Generation);
        Assert.Equal(SyncStatus.UpToDate, (await a.SyncAsync()).Status);
    }

    [Fact]
    public async Task Primo_accesso_con_la_provvisoria_chiede_di_cambiarla()
    {
        const string NewPassword = "nuova frase segreta lunga";
        await CreateAccountAsync();
        var a = await SignedInPcAsync();
        a.Doc.Connections.Add(Conn("Uno"));
        Assert.Equal(SyncStatus.Synced, (await a.SyncAsync()).Status);

        ResetPassword(Temporary);

        var first = await a.Service.SignInAsync(_url, "mario", Temporary);
        Assert.True(first.MustChangePassword);
        Assert.True(a.Service.State.MustChangePassword);
        Assert.True(SyncState.Load(a.StatePath).MustChangePassword);

        await a.Service.ChangePasswordAsync(a.Access, Temporary, NewPassword);
        Assert.False(a.Service.State.MustChangePassword);
        Assert.False(SyncState.Load(a.StatePath).MustChangePassword);
        Assert.Equal(NewPassword, SavedPassword(a.Service.State));

        var next = await a.Service.SignInAsync(_url, "mario", NewPassword);
        Assert.False(next.MustChangePassword);
        Assert.False(a.Service.State.MustChangePassword);
        Assert.True((await a.SyncAsync()).Ok);
        Assert.Equal(["Uno"], Names(a.Doc));
        AssertPasswordsReadable(a.Doc);
        var (server, remote) = await ServerDocumentAsync(NewPassword);
        Assert.Equal(["Uno"], Names(server));
        AssertPasswordsReadable(server);
        Assert.Equal(3, remote.Generation);
    }

    [Fact]
    public async Task Password_salvata_non_piu_valida_niente_riaccessi_a_ripetizione()
    {
        const string Second = "seconda frase segreta lunga";
        const string Third = "terza frase segreta lunga";
        await CreateAccountAsync();
        var pc = await SignedInPcAsync();
        pc.Doc.Connections.AddRange([Conn("Uno"), Conn("Due")]);
        Assert.Equal(SyncStatus.Synced, (await pc.SyncAsync()).Status);

        // Un altro PC cambia la password due volte: quella salvata qui non è più né l'attuale né la precedente
        // (il server risponde invalid_credentials e conta il tentativo nei suoi limiti).
        await ChangePasswordElsewhereAsync(Password, Second);
        await ChangePasswordElsewhereAsync(Second, Third);

        var before = Logins;
        for (int i = 0; i < 3; i++)
        {
            var outcome = await pc.SyncAsync();
            Assert.Equal(SyncStatus.AuthFailed, outcome.Status);
            Assert.Equal(RejectedText, outcome.Message);
        }
        Assert.Equal(1, Logins - before);

        // Neanche le chiamate della VPN e dei file rifanno l'accesso.
        var vpn = await Assert.ThrowsAsync<SyncServerException>(() => pc.Service.GetVpnDevicesAsync());
        Assert.Equal("invalid_credentials", vpn.Code);
        Assert.Equal(RejectedText, vpn.Message);
        var files = await Assert.ThrowsAsync<SyncServerException>(() => pc.Service.GetIncomingFilesAsync());
        Assert.Equal("invalid_credentials", files.Code);
        var register = await Assert.ThrowsAsync<SyncServerException>(() => pc.Service.RequestVpnAsync("pc-prova", "chiave"));
        Assert.Equal("invalid_credentials", register.Code);
        Assert.Equal(1, Logins - before);

        // Dopo un riavvio del programma vale ancora (salvato in sync.json).
        using (var restarted = new SyncService(pc.StatePath, Iterations))
        {
            var outcome = await restarted.SyncAsync(pc.Access);
            Assert.Equal(SyncStatus.AuthFailed, outcome.Status);
            Assert.Equal(RejectedText, outcome.Message);
        }
        Assert.Equal(1, Logins - before);

        // Rifatto l'accesso con la password giusta, si sincronizza di nuovo e non si perde niente.
        await pc.Service.SignInAsync(_url, "mario", Third);
        Assert.True((await pc.SyncAsync()).Ok);
        Assert.Equal(["Due", "Uno"], Names(pc.Doc));
        AssertPasswordsReadable(pc.Doc);
    }

    [Fact]
    public async Task Cambio_password_interrotto_prima_del_salvataggio_non_perde_niente()
    {
        const string NewPassword = "nuova frase segreta lunga";
        await CreateAccountAsync();
        var a = await SignedInPcAsync();
        a.Doc.Connections.AddRange([Conn("Uno"), Conn("Due")]);
        Assert.Equal(SyncStatus.Synced, (await a.SyncAsync()).Status);

        // sync.json com'è un attimo prima della risposta del server: la sincronizzazione dentro il cambio non ha niente da
        // fare (cambia solo l'ora dell'ultima sincronizzazione).
        var stateBefore = File.ReadAllBytes(a.StatePath);
        await a.Service.ChangePasswordAsync(a.Access, Password, NewPassword);
        var (_, changed) = await ServerDocumentAsync(NewPassword);

        // Il programma si chiude dopo la risposta del server e prima di salvare: al riavvio c'è lo stato di prima
        // (password vecchia, generazione 1, stesso token ancora valido).
        File.WriteAllBytes(a.StatePath, stateBefore);
        using var restarted = new SyncService(a.StatePath, Iterations);
        Assert.Equal(Password, SavedPassword(restarted.State));
        a.Doc.Connections.Add(Conn("Tre")); // modifica fatta dopo il riavvio

        // Il documento (generazione attuale, password nuova) non si legge: non si sostituisce e non si cancella niente.
        var outcome = await restarted.SyncAsync(a.Access);
        Assert.Equal(SyncStatus.Unreadable, outcome.Status);
        Assert.Equal(UnreadableText, outcome.Message);
        Assert.Equal(["Due", "Tre", "Uno"], Names(a.Doc));
        var (_, still) = await ServerDocumentAsync(NewPassword);
        Assert.Equal(changed.Blob, still.Blob);
        Assert.Equal(changed.Etag, still.Etag);

        // Senza token (scaduto o revocato) l'accesso con la password vecchia dice «cambiata» e non si ripete.
        Assert.True(ServerSql("UPDATE tokens SET revoked = 1") > 0);
        var before = Logins;
        for (int i = 0; i < 2; i++)
        {
            outcome = await restarted.SyncAsync(a.Access);
            Assert.Equal(SyncStatus.AuthFailed, outcome.Status);
            Assert.Equal(PasswordChangedText, outcome.Message);
        }
        Assert.Equal(1, Logins - before);
        (_, still) = await ServerDocumentAsync(NewPassword);
        Assert.Equal(changed.Blob, still.Blob);

        // Con la password nuova si riparte senza perdere niente.
        await restarted.SignInAsync(_url, "mario", NewPassword);
        Assert.True((await restarted.SyncAsync(a.Access)).Ok);
        string[] all = ["Due", "Tre", "Uno"];
        Assert.Equal(all, Names(a.Doc));
        AssertPasswordsReadable(a.Doc);
        var (server, _) = await ServerDocumentAsync(NewPassword);
        Assert.Equal(all, Names(server));
        AssertPasswordsReadable(server);
    }

    // ---------- password provvisoria: il documento non si cifra mai con lei (revisione finale, I1) ----------

    [Fact]
    public async Task Con_la_provvisoria_il_documento_non_si_scrive_mai()
    {
        await CreateAccountAsync();
        var a = await SignedInPcAsync();
        a.Doc.Connections.Add(Conn("Uno"));
        Assert.Equal(SyncStatus.Synced, (await a.SyncAsync()).Status);
        ResetPassword(Temporary);
        var before = StoredDocument()!;

        // Un PC entra con la provvisoria e annulla «Scegli la tua password» (o è Linux, che non ha la finestra): le
        // sincronizzazioni, anche quelle automatiche, non mandano niente e non chiamano nemmeno il server.
        var b = NewPc();
        b.Doc.Connections.Add(Conn("Due"));
        Assert.True((await b.Service.SignInAsync(_url, "mario", Temporary)).MustChangePassword);
        var puts = DocumentPuts;
        var requests = Requests;
        for (int i = 0; i < 3; i++)
        {
            var outcome = await b.SyncAsync();
            Assert.False(outcome.Ok);
            Assert.Equal(SyncStatus.TemporaryPassword, outcome.Status);
            Assert.Equal(TemporaryText, outcome.Message);
        }
        Assert.Equal(0, Requests - requests);

        // Anche dopo un riavvio del programma (vale ciò che c'è in sync.json).
        using (var restarted = new SyncService(b.StatePath, Iterations))
            Assert.Equal(SyncStatus.TemporaryPassword, (await restarted.SyncAsync(b.Access)).Status);

        // E un PC che entra con la provvisoria senza uscire (tiene base e generazione di prima).
        await a.Service.SignInAsync(_url, "mario", Temporary);
        a.Doc.Connections.Add(Conn("Tre"));
        Assert.Equal(SyncStatus.TemporaryPassword, (await a.SyncAsync()).Status);

        Assert.Equal(0, DocumentPuts - puts);
        var after = StoredDocument()!;
        Assert.Equal(before.Blob, after.Blob);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(["Due"], Names(b.Doc));
        Assert.Equal(["Tre", "Uno"], Names(a.Doc));
    }

    [Fact]
    public async Task Scegliendo_la_password_dalla_provvisoria_il_documento_si_cifra_solo_con_quella_nuova()
    {
        const string NewPassword = "nuova frase segreta lunga";
        await CreateAccountAsync();
        var a = await SignedInPcAsync();
        a.Doc.Connections.AddRange([Conn("Uno"), Conn("Due")]);
        Assert.Equal(SyncStatus.Synced, (await a.SyncAsync()).Status);
        ResetPassword(Temporary);

        var puts = DocumentPuts;
        await a.Service.SignInAsync(_url, "mario", Temporary);
        a.Doc.Connections.Add(Conn("Tre")); // modifica fatta mentre c'era la provvisoria
        await a.Service.ChangePasswordAsync(a.Access, Temporary, NewPassword);

        // L'elenco è partito solo dentro la richiesta di cambio, già cifrato con la password nuova: mai con la provvisoria.
        Assert.Equal(0, DocumentPuts - puts);
        var stored = StoredDocument()!;
        Assert.Null(SyncCrypto.Open(SyncCrypto.Derive("mario", Temporary, Iterations).EncryptionKey, "mario", stored.Blob));
        Assert.Equal(3, stored.Generation);
        var (server, remote) = await ServerDocumentAsync(NewPassword);
        string[] all = ["Due", "Tre", "Uno"];
        Assert.Equal(all, Names(server));
        AssertPasswordsReadable(server);
        Assert.Equal(3, remote.Generation);

        Assert.False(a.Service.State.MustChangePassword);
        Assert.Equal(NewPassword, SavedPassword(a.Service.State));
        Assert.Equal(SyncStatus.UpToDate, (await a.SyncAsync()).Status);

        // Un altro PC che accede con la password nuova legge tutto.
        var c = await SignedInPcAsync(password: NewPassword);
        Assert.True((await c.SyncAsync()).Ok);
        Assert.Equal(all, Names(c.Doc));
        AssertPasswordsReadable(c.Doc);
    }

    [Fact]
    public async Task Dalla_provvisoria_un_documento_scritto_con_lei_si_unisce_prima_del_cambio_anche_con_un_conflitto()
    {
        const string NewPassword = "nuova frase segreta lunga";
        await CreateAccountAsync();
        ResetPassword(Temporary);

        // Un documento della generazione attuale cifrato con la provvisoria (per esempio da un RdpManager di prova): si legge.
        var (http, token) = await LoginDirectAsync(password: Temporary);
        using var direct = http;
        var first = await http.PutDocumentAsync(token, SealDocument(new ConnectionsDocument { Connections = [Conn("Due")] }, Temporary), null);
        Assert.False(first.Conflict);

        var a = NewPc();
        a.Doc.Connections.Add(Conn("Uno"));
        await a.Service.SignInAsync(_url, "mario", Temporary);
        // Mentre A prepara il cambio, l'altro salva di nuovo: il primo tentativo va in conflitto, si rilegge e si riunisce.
        a.Service.BeforePutForTests = async () =>
            Assert.False((await http.PutDocumentAsync(token,
                SealDocument(new ConnectionsDocument { Connections = [Conn("Due"), Conn("Tre")] }, Temporary), first.Etag)).Conflict);
        await a.Service.ChangePasswordAsync(a.Access, Temporary, NewPassword);

        string[] all = ["Due", "Tre", "Uno"];
        Assert.Equal(all, Names(a.Doc));
        AssertPasswordsReadable(a.Doc);
        var (server, _) = await ServerDocumentAsync(NewPassword);
        Assert.Equal(all, Names(server));
        AssertPasswordsReadable(server);
    }
}
