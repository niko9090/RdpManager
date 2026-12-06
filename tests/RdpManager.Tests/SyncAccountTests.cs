using Microsoft.Extensions.Hosting;
using System.Net.Http.Json;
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
            Service = new SyncService(StatePath, Iterations);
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
}
