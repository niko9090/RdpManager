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

    private static TestServer Server() => new(o =>
    {
        o.VpnServerPublicKey = ServerKey;
        o.VpnEndpoint = "vpn.example.com:51820";
    }, wireGuard: new FakeWireGuard());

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

    private static Task<HttpResponseMessage> Move(TestServer s, string token, string name, string fromUser, string fromPassword) =>
        Send(s, token, HttpMethod.Post, $"/v1/vpn/devices/{Uri.EscapeDataString(name)}/sposta",
            new { fromUsername = fromUser, fromSecret = TestServer.Secret(fromUser, fromPassword) });

    private static async Task<JsonElement[]> Overview(TestServer s, string token)
    {
        var r = await Send(s, token, HttpMethod.Get, "/v1/vpn/overview");
        r.EnsureSuccessStatusCode();
        return (await Json(r)).GetProperty("devices").EnumerateArray().ToArray();
    }

    private static async Task<JsonElement> Register(TestServer s, string token, string name)
    {
        var r = await Send(s, token, HttpMethod.Post, "/v1/vpn/devices", new { name, publicKey = NewKey() });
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
        Assert.Contains(await Overview(s, newToken), d => d.GetProperty("name").GetString() == "Cucina" && d.GetProperty("owner").GetString() == "vecchio");

        var ok = await Move(s, newToken, "Studio", "vecchio", Password);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var j = await Json(ok);
        Assert.Equal("Studio", j.GetProperty("name").GetString());
        Assert.Equal(pc.GetProperty("address").GetString(), j.GetProperty("address").GetString());
        var moved = (await Overview(s, newToken)).Single(d => d.GetProperty("name").GetString() == "Studio");
        Assert.Equal("nuovo", moved.GetProperty("owner").GetString());
        Assert.Equal(pc.GetProperty("address").GetString(), moved.GetProperty("address").GetString() + "/32");
    }
}
