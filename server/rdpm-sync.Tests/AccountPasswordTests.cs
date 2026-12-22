using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace RdpmSync.Tests;

/// <summary>Accesso con generazione, cambio password (POST /v1/account/password) e spostamento di un PC tra account.</summary>
public class AccountPasswordTests
{
    private const string ServerKey = "c2VydmVyLXB1YmxpYy1rZXktMzItYnl0ZXMtLi4uLi4=";
    private const string Password = "frase segreta lunga";
    private const string NewPassword = "un'altra frase segreta";

    private static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static TestServer Server(FakeWireGuard? wg = null) => new(o =>
    {
        o.VpnServerPublicKey = ServerKey;
        o.VpnEndpoint = "vpn.example.com:51820";
    }, wireGuard: wg ?? new FakeWireGuard());

    private static async Task<JsonElement> Json(HttpResponseMessage r) => await r.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<string> Code(HttpResponseMessage r) => (await Json(r)).GetProperty("error").GetString()!;

    private static Task<HttpResponseMessage> Send(TestServer s, string token, HttpMethod m, string path, object? body = null)
    {
        var req = new HttpRequestMessage(m, path) { Content = body is null ? null : JsonContent.Create(body) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return s.Http.SendAsync(req);
    }

    private static Task<HttpResponseMessage> ChangePassword(TestServer s, string token, string user, string current, string next,
        byte[]? document = null, string? etag = null) =>
        Send(s, token, HttpMethod.Post, "/v1/account/password", new
        {
            currentSecret = TestServer.Secret(user, current),
            newSecret = TestServer.Secret(user, next),
            document = document is null ? null : Convert.ToBase64String(document),
            documentEtag = etag,
        });

    private static string Generation(HttpResponseMessage r) => r.Headers.GetValues("X-Rdpm-Generation").Single();

    [Fact]
    public async Task Il_login_dice_generazione_e_se_va_cambiata_la_password()
    {
        await using var s = Server();
        await s.CreateAccountAsync("anna", Password);
        var r = await s.LoginRawAsync("anna", Password);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var j = await Json(r);
        Assert.False(j.GetProperty("mustChangePassword").GetBoolean());
        Assert.Equal(1, j.GetProperty("generation").GetInt64());
    }

    [Fact]
    public async Task Il_segreto_vecchio_dice_password_changed_e_non_blocca_l_account()
    {
        await using var s = Server();
        await s.CreateAccountAsync("anna", Password);
        var token = await s.LoginAsync("anna", Password);
        Assert.Equal(HttpStatusCode.OK, (await ChangePassword(s, token, "anna", Password, NewPassword)).StatusCode);

        for (int i = 0; i < 40; i++)
        {
            var r = await s.LoginRawAsync("anna", Password);
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
            Assert.Equal("password_changed", await Code(r));
        }
        var ok = await s.LoginRawAsync("anna", NewPassword);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(2, (await Json(ok)).GetProperty("generation").GetInt64());
    }

    [Fact]
    public async Task Cambia_password()
    {
        await using var s = Server();
        await s.CreateAccountAsync("anna", Password);
        var token = await s.LoginAsync("anna", Password);
        var other = await s.LoginAsync("anna", Password);

        Assert.Equal(HttpStatusCode.Unauthorized, (await ChangePassword(s, token, "anna", "sbagliata davvero", NewPassword)).StatusCode);
        var same = await ChangePassword(s, token, "anna", Password, Password);
        Assert.Equal(HttpStatusCode.BadRequest, same.StatusCode);
        Assert.Equal("same_password", await Code(same));

        var done = await ChangePassword(s, token, "anna", Password, NewPassword);
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        var j = await Json(done);
        Assert.Equal(JsonValueKind.Null, j.GetProperty("etag").ValueKind);
        Assert.Equal(2, j.GetProperty("generation").GetInt64());
        Assert.Equal("2", Generation(done));

        Assert.Equal(HttpStatusCode.OK, (await Send(s, token, HttpMethod.Get, "/v1/session")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(s, other, HttpMethod.Get, "/v1/session")).StatusCode);

        // Anche il segreto precedente non si può riusare come «nuovo».
        var back = await ChangePassword(s, token, "anna", NewPassword, Password);
        Assert.Equal("same_password", await Code(back));
    }

    [Fact]
    public async Task Con_documento_della_generazione_attuale_serve_il_documento_nuovo()
    {
        await using var s = Server();
        await s.CreateAccountAsync("anna", Password);
        var token = await s.LoginAsync("anna", Password);
        var put = await s.PutAsync(token, TestServer.Blob("vecchio"), ifNoneMatch: "*");
        Assert.Equal(HttpStatusCode.Created, put.StatusCode);
        var etag = put.Headers.ETag!.Tag;

        var noDoc = await ChangePassword(s, token, "anna", Password, NewPassword);
        Assert.Equal(HttpStatusCode.Conflict, noDoc.StatusCode);
        Assert.Equal("document_required", await Code(noDoc));

        var fresh = TestServer.Blob("nuovo");
        var stale = await ChangePassword(s, token, "anna", Password, NewPassword, fresh, "\"v99\"");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var body = await Json(stale);
        Assert.Equal("conflict", body.GetProperty("error").GetString());
        Assert.Equal(etag, body.GetProperty("currentEtag").GetString());

        var ok = await ChangePassword(s, token, "anna", Password, NewPassword, fresh, etag);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.NotNull((await Json(ok)).GetProperty("etag").GetString());

        var get = await s.GetDocAsync(token);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Equal(fresh, await get.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Il_documento_porta_la_generazione_nell_intestazione()
    {
        await using var s = Server();
        await s.CreateAccountAsync("anna", Password);
        var token = await s.LoginAsync("anna", Password);

        var none = await s.GetDocAsync(token);
        Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
        Assert.Equal("1", Generation(none));

        var put = await s.PutAsync(token, TestServer.Blob("a"), ifNoneMatch: "*");
        Assert.Equal("1", Generation(put));
        var stale = await s.PutAsync(token, TestServer.Blob("b"), ifMatch: "\"v99\"");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("1", Generation(stale));

        var get = await s.GetDocAsync(token);
        Assert.Equal("1", Generation(get));
        var req = new HttpRequestMessage(HttpMethod.Get, "/v1/document");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.TryAddWithoutValidation("If-None-Match", get.Headers.ETag!.Tag);
        var notModified = await s.Http.SendAsync(req);
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
        Assert.Equal("1", Generation(notModified));

        var done = await ChangePassword(s, token, "anna", Password, NewPassword, TestServer.Blob("c"), get.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        Assert.Equal("2", Generation(await s.GetDocAsync(token)));
    }

    private static string? DocumentGeneration(HttpResponseMessage r) =>
        r.Headers.TryGetValues("X-Rdpm-Document-Generation", out var v) ? v.Single() : null;

    private static void Reset(TestServer s, string user, string temporary)
    {
        var store = new Store(s.Options.DatabasePath, TimeProvider.System);
        Assert.True(store.ResetPassword(store.FindAccount(user)!.Id, TestServer.Secret(user, temporary), 1000, out _));
    }

    [Fact]
    public async Task Il_documento_porta_la_generazione_con_cui_e_stato_scritto()
    {
        await using var s = Server();
        await s.CreateAccountAsync("anna", Password);
        var token = await s.LoginAsync("anna", Password);

        var none = await s.GetDocAsync(token);
        Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
        Assert.Null(DocumentGeneration(none));

        var put = await s.PutAsync(token, TestServer.Blob("a"), ifNoneMatch: "*");
        Assert.Equal(HttpStatusCode.Created, put.StatusCode);
        Assert.Equal("1", DocumentGeneration(put));
        var get = await s.GetDocAsync(token);
        Assert.Equal("1", DocumentGeneration(get));
        var notModified = await s.SendAsync(token, HttpMethod.Get, "/v1/document", ifNoneMatch: get.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
        Assert.Equal("1", DocumentGeneration(notModified));

        // Dopo la reimpostazione il documento resta quello di prima: generazione del documento 1, dell'account 2.
        Reset(s, "anna", "provvisoria lunga");
        var temp = await s.LoginAsync("anna", "provvisoria lunga");
        var old = await s.GetDocAsync(temp);
        Assert.Equal(HttpStatusCode.OK, old.StatusCode);
        Assert.Equal("2", Generation(old));
        Assert.Equal("1", DocumentGeneration(old));

        var rewritten = await s.PutAsync(temp, TestServer.Blob("b"), ifMatch: old.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK, rewritten.StatusCode);
        Assert.Equal("2", DocumentGeneration(rewritten));
        Assert.Equal("2", DocumentGeneration(await s.GetDocAsync(temp)));
    }

    [Fact]
    public async Task Dopo_la_reimpostazione_e_la_password_scelta_la_password_di_prima_dice_password_changed()
    {
        const string Temporary = "provvisoria lunga";
        await using var s = Server();
        await s.CreateAccountAsync("anna", Password);
        Reset(s, "anna", Temporary);

        // Percorso normale: accesso con la provvisoria e subito la password scelta dall'utente.
        var temp = await s.LoginAsync("anna", Temporary);
        Assert.Equal(HttpStatusCode.OK, (await ChangePassword(s, temp, "anna", Temporary, NewPassword)).StatusCode);

        // Gli altri PC hanno ancora la password di prima della reimpostazione: «cambiata», mai un tentativo sbagliato.
        for (int i = 0; i < 40; i++)
        {
            var r = await s.LoginRawAsync("anna", Password);
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
            Assert.Equal("password_changed", await Code(r));
        }
        var ok = await s.LoginRawAsync("anna", NewPassword);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var j = await Json(ok);
        Assert.Equal(3, j.GetProperty("generation").GetInt64());
        Assert.False(j.GetProperty("mustChangePassword").GetBoolean());

        // La password di prima resta «già usata».
        var back = await ChangePassword(s, await s.LoginAsync("anna", NewPassword), "anna", NewPassword, Password);
        Assert.Equal("same_password", await Code(back));
    }

    [Fact]
    public async Task Due_reimpostazioni_di_fila_non_fanno_perdere_la_password_di_prima()
    {
        await using var s = Server();
        await s.CreateAccountAsync("anna", Password);
        Reset(s, "anna", "prima provvisoria");
        Reset(s, "anna", "seconda provvisoria"); // per esempio la pagina di risultato ricaricata

        for (int i = 0; i < 25; i++)
            Assert.Equal("password_changed", await Code(await s.LoginRawAsync("anna", Password)));

        var temp = await s.LoginAsync("anna", "seconda provvisoria");
        Assert.Equal(HttpStatusCode.OK, (await ChangePassword(s, temp, "anna", "seconda provvisoria", NewPassword)).StatusCode);
        for (int i = 0; i < 25; i++)
            Assert.Equal("password_changed", await Code(await s.LoginRawAsync("anna", Password)));
        Assert.Equal(HttpStatusCode.OK, (await s.LoginRawAsync("anna", NewPassword)).StatusCode);
    }

    [Fact]
    public async Task Dalla_provvisoria_si_cambia_senza_documento_se_quello_del_server_e_di_prima()
    {
        const string Temporary = "provvisoria lunga";
        await using var s = Server();
        await s.CreateAccountAsync("anna", Password);
        var token = await s.LoginAsync("anna", Password);
        var old = TestServer.Blob("di prima");
        Assert.Equal(HttpStatusCode.Created, (await s.PutAsync(token, old, ifNoneMatch: "*")).StatusCode);
        Reset(s, "anna", Temporary);

        // Come marshmelloVPN, che il documento non lo sa rifare: è della generazione 1, l'account della 2.
        var temp = await s.LoginAsync("anna", Temporary);
        var done = await ChangePassword(s, temp, "anna", Temporary, NewPassword);
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await Json(done)).GetProperty("etag").ValueKind);

        // Il documento resta quello di prima (illeggibile con la password nuova): lo sostituirà il primo RdpManager.
        var get = await s.GetDocAsync(temp);
        Assert.Equal(old, await get.Content.ReadAsByteArrayAsync());
        Assert.Equal("1", DocumentGeneration(get));
        Assert.Equal("3", Generation(get));
    }

    [Fact]
    public async Task Dalla_provvisoria_senza_documento_serve_quello_nuovo_se_quello_del_server_e_della_generazione_attuale()
    {
        const string Temporary = "provvisoria lunga";
        await using var s = Server();
        await s.CreateAccountAsync("anna", Password);
        Reset(s, "anna", Temporary);
        var temp = await s.LoginAsync("anna", Temporary);
        Assert.Equal(HttpStatusCode.Created, (await s.PutAsync(temp, TestServer.Blob("attuale"), ifNoneMatch: "*")).StatusCode);

        var refused = await ChangePassword(s, temp, "anna", Temporary, NewPassword);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("document_required", await Code(refused));
        Assert.Equal(HttpStatusCode.OK, (await s.LoginRawAsync("anna", Temporary)).StatusCode);
    }

    [Fact]
    public async Task Un_client_vecchio_non_tocca_il_documento_dopo_un_cambio_di_password()
    {
        const string TooOld = "Questa versione di RdpManager è troppo vecchia per questo account: aggiornala (serve la 1.23 o più nuova).";
        await using var s = Server();
        await s.CreateAccountAsync("anna", Password);
        var token = await s.LoginAsync("anna", Password);

        // Generazione 1: un RdpManager vecchio (senza X-Rdpm-Sync) lavora come sempre.
        var created = await s.PutAsync(token, TestServer.Blob("vecchio"), ifNoneMatch: "*", oldClient: true);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var read = await s.GetDocAsync(token, oldClient: true);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var updated = await s.PutAsync(token, TestServer.Blob("vecchio 2"), ifMatch: read.Headers.ETag!.Tag, oldClient: true);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);

        var fresh = TestServer.Blob("nuovo");
        Assert.Equal(HttpStatusCode.OK,
            (await ChangePassword(s, token, "anna", Password, NewPassword, fresh, updated.Headers.ETag!.Tag)).StatusCode);

        // Generazione 2: il cliente vecchio è respinto, sia in lettura sia in scrittura, e niente cambia.
        var get = await s.GetDocAsync(token, oldClient: true);
        Assert.Equal(HttpStatusCode.Conflict, get.StatusCode);
        var refused = await Json(get);
        Assert.Equal("client_too_old", refused.GetProperty("error").GetString());
        Assert.Equal(TooOld, refused.GetProperty("message").GetString());
        var current = await s.GetDocAsync(token);
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        var put = await s.PutAsync(token, TestServer.Blob("dal vecchio"), ifMatch: current.Headers.ETag!.Tag, oldClient: true);
        Assert.Equal(HttpStatusCode.Conflict, put.StatusCode);
        Assert.Equal("client_too_old", await Code(put));
        Assert.Equal(fresh, await (await s.GetDocAsync(token)).Content.ReadAsByteArrayAsync());

        // Il cliente nuovo (X-Rdpm-Sync: 2) legge e scrive.
        var ok = await s.PutAsync(token, TestServer.Blob("dal nuovo"), ifMatch: current.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        // Anche senza documento: alla generazione 2 il cliente vecchio non lo crea.
        await s.CreateAccountAsync("bruno", Password);
        var bruno = await s.LoginAsync("bruno", Password);
        Assert.Equal(HttpStatusCode.OK, (await ChangePassword(s, bruno, "bruno", Password, NewPassword)).StatusCode);
        Assert.Equal("client_too_old", await Code(await s.GetDocAsync(bruno, oldClient: true)));
        var create = await s.PutAsync(bruno, TestServer.Blob("x"), ifNoneMatch: "*", oldClient: true);
        Assert.Equal("client_too_old", await Code(create));
        Assert.Equal(HttpStatusCode.NotFound, (await s.GetDocAsync(bruno)).StatusCode);
    }

    private static Task<HttpResponseMessage> Move(TestServer s, string token, string name, string fromUser, string fromPassword) =>
        Send(s, token, HttpMethod.Post, $"/v1/vpn/devices/{Uri.EscapeDataString(name)}/sposta",
            new { fromUsername = fromUser, fromSecret = TestServer.Secret(fromUser, fromPassword) });

    private static async Task<JsonElement[]> Overview(TestServer s, string token)
    {
        var r = await Send(s, token, HttpMethod.Get, "/v1/vpn/overview");
        r.EnsureSuccessStatusCode();
        return (await Json(r)).GetProperty("devices").EnumerateArray().ToArray();
    }

    private static async Task<JsonElement> Register(TestServer s, string token, string name, string? key = null)
    {
        var r = await Send(s, token, HttpMethod.Post, "/v1/vpn/devices", new { name, publicKey = key ?? NewKey() });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        return await Json(r);
    }

    [Fact]
    public async Task Sposta()
    {
        await using var s = Server();
        await s.CreateAccountAsync("vecchio", Password);
        await s.CreateAccountAsync("nuovo", Password);
        var oldToken = await s.LoginAsync("vecchio", Password);
        var newToken = await s.LoginAsync("nuovo", Password);
        var pc = await Register(s, oldToken, "Studio");
        await Register(s, oldToken, "Cucina");
        await Register(s, newToken, "Cucina");

        // Segreto vecchio sbagliato → 401, niente si muove.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Move(s, newToken, "Studio", "vecchio", "sbagliata davvero")).StatusCode);
        // Stesso account → 400.
        var same = await Move(s, newToken, "Studio", "NUOVO", Password);
        Assert.Equal(HttpStatusCode.BadRequest, same.StatusCode);
        Assert.Equal("same_account", await Code(same));
        // Dispositivo inesistente nel vecchio account → 404.
        var missing = await Move(s, newToken, "Nulla", "vecchio", Password);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("not_found", await Code(missing));

        // Nome già presente nel nuovo account → 409 e il PC resta dov'era.
        var taken = await Move(s, newToken, "Cucina", "vecchio", Password);
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.Equal("name_taken", await Code(taken));
        // (dalla 1.6 ogni account vede solo i suoi PC: il Cucina del vecchio account si vede col suo token)
        Assert.Contains(await Overview(s, oldToken), d => d.GetProperty("name").GetString() == "Cucina" && d.GetProperty("owner").GetString() == "vecchio");

        var ok = await Move(s, newToken, "Studio", "vecchio", Password);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var j = await Json(ok);
        Assert.Equal("Studio", j.GetProperty("name").GetString());
        Assert.Equal(pc.GetProperty("address").GetString(), j.GetProperty("address").GetString());
        var moved = (await Overview(s, newToken)).Single(d => d.GetProperty("name").GetString() == "Studio");
        Assert.Equal("nuovo", moved.GetProperty("owner").GetString());
        Assert.Equal(pc.GetProperty("address").GetString(), moved.GetProperty("address").GetString() + "/32");
    }

    private static Task<HttpResponseMessage> RawChange(TestServer s, string token, object body) =>
        Send(s, token, HttpMethod.Post, "/v1/account/password", body);

    [Fact]
    public async Task Il_cambio_password_rifiuta_i_corpi_non_validi()
    {
        await using var s = Server();
        await s.CreateAccountAsync("anna", Password);
        var token = await s.LoginAsync("anna", Password);
        var cur = TestServer.Secret("anna", Password);
        var next = TestServer.Secret("anna", NewPassword);

        async Task Expect(object body, HttpStatusCode status, string code)
        {
            var r = await RawChange(s, token, body);
            Assert.Equal(status, r.StatusCode);
            Assert.Equal(code, await Code(r));
        }

        await Expect(new { newSecret = next }, HttpStatusCode.BadRequest, "invalid_request");
        await Expect(new { currentSecret = cur }, HttpStatusCode.BadRequest, "invalid_request");
        await Expect(new { currentSecret = "corto", newSecret = next }, HttpStatusCode.BadRequest, "invalid_request");
        await Expect(new { currentSecret = cur, newSecret = "corto" }, HttpStatusCode.BadRequest, "invalid_request");
        await Expect(new { currentSecret = cur, newSecret = next, document = "!!non base64!!" }, HttpStatusCode.BadRequest, "invalid_document");
        await Expect(new { currentSecret = cur, newSecret = next, document = Convert.ToBase64String(new byte[28]) },
            HttpStatusCode.BadRequest, "invalid_document");
        await Expect(new { currentSecret = cur, newSecret = next, document = Convert.ToBase64String(new byte[s.Options.MaxDocumentBytes + 1]) },
            HttpStatusCode.RequestEntityTooLarge, "too_large");
        await Expect(new { currentSecret = cur, newSecret = next, documentEtag = "v1" }, HttpStatusCode.BadRequest, "invalid_etag");

        // Nulla è cambiato: la password vecchia vale ancora.
        Assert.Equal(HttpStatusCode.OK, (await s.LoginRawAsync("anna", Password)).StatusCode);
    }

    [Fact]
    public async Task Il_documento_senza_etag_con_un_documento_esistente_e_un_conflitto()
    {
        await using var s = Server();
        await s.CreateAccountAsync("anna", Password);
        var token = await s.LoginAsync("anna", Password);
        var put = await s.PutAsync(token, TestServer.Blob("vecchio"), ifNoneMatch: "*");
        var r = await ChangePassword(s, token, "anna", Password, NewPassword, TestServer.Blob("nuovo"));
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        var j = await Json(r);
        Assert.Equal("conflict", j.GetProperty("error").GetString());
        Assert.Equal(put.Headers.ETag!.Tag, j.GetProperty("currentEtag").GetString());
        Assert.Equal(HttpStatusCode.OK, (await s.LoginRawAsync("anna", Password)).StatusCode);
    }

    [Fact]
    public async Task Sposta_rifiuta_corpi_non_validi_e_passa_gli_errori_delle_credenziali()
    {
        await using var s = Server();
        await s.CreateAccountAsync("vecchio", Password);
        await s.CreateAccountAsync("nuovo", Password);
        var oldToken = await s.LoginAsync("vecchio", Password);
        var newToken = await s.LoginAsync("nuovo", Password);
        await Register(s, oldToken, "Studio");
        var path = "/v1/vpn/devices/Studio/sposta";

        foreach (var body in new object[]
                 {
                     new { fromSecret = TestServer.Secret("vecchio", Password) },
                     new { fromUsername = "vecchio" },
                     new { fromUsername = "vecchio", fromSecret = "corto" },
                 })
        {
            var r = await Send(s, newToken, HttpMethod.Post, path, body);
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Equal("invalid_request", await Code(r));
        }

        // Il vecchio account ha cambiato password: il segreto di prima dice password_changed, senza blocchi.
        Assert.Equal(HttpStatusCode.OK, (await ChangePassword(s, oldToken, "vecchio", Password, NewPassword)).StatusCode);
        var changed = await Move(s, newToken, "Studio", "vecchio", Password);
        Assert.Equal(HttpStatusCode.Unauthorized, changed.StatusCode);
        Assert.Equal("password_changed", await Code(changed));

        // Tentativi sbagliati ripetuti: il limite dell'accesso vale anche qui.
        HttpResponseMessage last = changed;
        for (int i = 0; i < 6; i++)
            last = await Move(s, newToken, "Studio", "vecchio", "sbagliata davvero " + i);
        Assert.Equal((HttpStatusCode)429, last.StatusCode);
        Assert.Equal("too_many_attempts", await Code(last));
    }

    [Fact]
    public async Task Sposta_non_cambia_il_tunnel()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        await s.CreateAccountAsync("vecchio", Password);
        await s.CreateAccountAsync("nuovo", Password);
        var oldToken = await s.LoginAsync("vecchio", Password);
        var newToken = await s.LoginAsync("nuovo", Password);
        var key = NewKey();
        await Register(s, oldToken, "Studio", key);
        await Register(s, oldToken, "Cucina");
        var before = wg.Peers.Select(p => (p.PublicKey, p.Address)).OrderBy(p => p.PublicKey).ToList();
        Assert.Equal(2, before.Count);

        Assert.Equal(HttpStatusCode.OK, (await Move(s, newToken, "Studio", "vecchio", Password)).StatusCode);

        var after = wg.Peers.Select(p => (p.PublicKey, p.Address)).OrderBy(p => p.PublicKey).ToList();
        Assert.Equal(before, after);
        Assert.Contains(wg.Peers, p => p.PublicKey == key);
    }

    [Fact]
    public void La_password_provvisoria_si_detta_facilmente()
    {
        var shape = new System.Text.RegularExpressions.Regex("^[a-hjkmnp-z2-9]{4}(-[a-hjkmnp-z2-9]{4}){3}$");
        var all = Enumerable.Range(0, 200).Select(_ => TemporaryPassword.New()).ToList();
        Assert.All(all, p => Assert.Matches(shape, p));
        Assert.Equal(200, all.Distinct().Count());
    }
}
