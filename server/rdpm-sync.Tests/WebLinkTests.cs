using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using RdpmSync;

namespace RdpmSync.Tests;

/// <summary>
/// La plancia web aperta dall'app (rdpm-sync 1.5.0): POST /v1/web/link dà un codice monouso di 60 secondi,
/// GET /vpn/entra?c=… lo scambia con la stessa sessione web di un accesso con utente e password.
/// </summary>
public class WebLinkTests
{
    private const string ServerKey = "c2VydmVyLXB1YmxpYy1rZXktMzItYnl0ZXMtLi4uLi4=";
    private const string Pass = "frase segreta lunga";
    private const string Expired = "Il collegamento &#232; scaduto: accedi con utente e password, oppure riaprilo dall&#39;app";

    private static TestServer Server(FakeWireGuard? wg = null, Action<SyncOptions>? more = null) =>
        new(o =>
        {
            o.VpnServerPublicKey = ServerKey;
            o.VpnEndpoint = "vpn.example.com:51820";
            o.WebKdfIterations = TestServer.KdfIterations;
            o.WebAdmins = "capo";
            more?.Invoke(o);
        }, wireGuard: wg ?? new FakeWireGuard());

    private static HttpClient Browser(TestServer s) =>
        new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = s.Http.BaseAddress };

    private static Task<HttpResponseMessage> Get(HttpClient b, string path, string? cookie = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        if (cookie is not null)
            req.Headers.Add("Cookie", cookie);
        return b.SendAsync(req);
    }

    private static Task<HttpResponseMessage> LinkRawAsync(TestServer s, string? token, string device = "PC-AZIENDA")
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/web/link");
        if (token is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("X-Device-Name", device);
        return s.Http.SendAsync(req);
    }

    /// <summary>Il percorso «/vpn/entra?c=…» che l'app apre nel browser.</summary>
    private static async Task<string> LinkAsync(TestServer s, string token, string device = "PC-AZIENDA")
    {
        var r = await LinkRawAsync(s, token, device);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("path").GetString()!;
    }

    private static string CodeOf(string path) => path["/vpn/entra?c=".Length..];

    /// <summary>Apre il collegamento come farebbe il browser e restituisce il cookie della sessione.</summary>
    private static async Task<string> OpenAsync(HttpClient b, string path)
    {
        var r = await Get(b, path);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return r.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
    }

    private static async Task<string> LoginCookieAsync(HttpClient b, string user)
    {
        var r = await b.PostAsync("/vpn/accesso", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["utente"] = user, ["password"] = Pass }));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        return r.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
    }

    private static async Task RegisterAsync(TestServer s, string token, string name)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/vpn/devices")
        {
            Content = JsonContent.Create(new { name, publicKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        (await s.Http.SendAsync(req)).EnsureSuccessStatusCode();
    }

    private static async Task<string> DashboardAsync(HttpClient b, string cookie)
    {
        var r = await Get(b, "/vpn", cookie);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await r.Content.ReadAsStringAsync();
    }

    private static async Task AssertRefusedAsync(HttpResponseMessage r)
    {
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.False(r.Headers.Contains("Set-Cookie"));
        var html = await r.Content.ReadAsStringAsync();
        Assert.Contains(Expired, html);
        Assert.Contains("action=\"/vpn/accesso\"", html);
    }

    [Fact]
    public async Task Il_collegamento_apre_la_plancia_una_volta_sola()
    {
        await using var s = Server();
        await s.CreateAccountAsync("mario", Pass);
        var token = await s.LoginAsync("mario", Pass);
        await RegisterAsync(s, token, "Ufficio");

        var r = await LinkRawAsync(s, token);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("no-store", r.Headers.CacheControl!.ToString());
        var json = await r.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(60, json.GetProperty("expiresInSeconds").GetInt32());
        var path = json.GetProperty("path").GetString()!;
        Assert.StartsWith("/vpn/entra?c=", path);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", CodeOf(path)); // 32 byte in base64url, senza «=»

        var b = Browser(s);
        var open = await Get(b, path);
        Assert.Equal(HttpStatusCode.OK, open.StatusCode);
        Assert.Contains("no-store", open.Headers.CacheControl!.ToString());
        Assert.Equal("no-referrer", open.Headers.GetValues("Referrer-Policy").Single());
        var set = open.Headers.GetValues("Set-Cookie").Single();
        Assert.StartsWith("rdpm_web=rdpm_", set);
        Assert.Contains("httponly", set, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", set, StringComparison.OrdinalIgnoreCase);
        // Niente 302: il cookie è SameSite=Strict, la pagina va a /vpn da sola.
        var page = await open.Content.ReadAsStringAsync();
        Assert.Contains("<meta http-equiv=\"refresh\" content=\"0;url=/vpn\">", page);
        Assert.Contains("<a href=\"/vpn\">Apri la plancia</a>", page);

        Assert.Contains("Ufficio", await DashboardAsync(b, set.Split(';')[0]));

        // La seconda volta il codice non vale più.
        var again = await Get(Browser(s), path);
        await AssertRefusedAsync(again);
        Assert.Contains("no-store", again.Headers.CacheControl!.ToString());
        Assert.Equal("no-referrer", again.Headers.GetValues("Referrer-Policy").Single());
    }

    [Fact]
    public async Task Il_collegamento_scade_dopo_60_secondi()
    {
        await using var s = Server();
        await s.CreateAccountAsync("mario", Pass);
        var token = await s.LoginAsync("mario", Pass);

        var early = await LinkAsync(s, token);
        s.Time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(HttpStatusCode.OK, (await Get(Browser(s), early)).StatusCode);

        var late = await LinkAsync(s, token);
        s.Time.Advance(TimeSpan.FromSeconds(60));
        await AssertRefusedAsync(await Get(Browser(s), late));
    }

    [Theory]
    [InlineData("/vpn/entra")]
    [InlineData("/vpn/entra?c=")]
    [InlineData("/vpn/entra?c=codice-inventato-che-non-esiste-aaaaaaaaaaaaaa")]
    public async Task Un_codice_mancante_o_inventato_non_entra(string path)
    {
        await using var s = Server();
        await AssertRefusedAsync(await Get(Browser(s), path));
    }

    [Fact]
    public async Task Il_collegamento_di_un_account_non_apre_un_altro_account()
    {
        await using var s = Server();
        await s.CreateAccountAsync("mario", Pass);
        await s.CreateAccountAsync("luigi", Pass);
        var mario = await s.LoginAsync("mario", Pass);
        var luigi = await s.LoginAsync("luigi", Pass);
        await RegisterAsync(s, mario, "Casa-di-Mario");
        await RegisterAsync(s, luigi, "Casa-di-Luigi");

        // Ognuno vede tutti i PC ma modifica solo i suoi: il modulo di modifica c'è solo nella scheda del proprio PC.
        var b = Browser(s);
        var html = await DashboardAsync(b, await OpenAsync(b, await LinkAsync(s, mario)));
        Assert.Contains("Utente: <b>mario</b>", html);
        Assert.Equal(new[] { "Casa-di-Mario" }, EditableNames(html));

        html = await DashboardAsync(b, await OpenAsync(b, await LinkAsync(s, luigi)));
        Assert.Contains("Utente: <b>luigi</b>", html);
        Assert.Equal(new[] { "Casa-di-Luigi" }, EditableNames(html));
    }

    /// <summary>I nomi dei PC che la pagina lascia modificare (il campo «nome» del modulo di modifica).</summary>
    private static string[] EditableNames(string html) =>
        Regex.Matches(html, "action=\"/vpn/pc/modifica\".*?name=nome[^>]*value=\"([^\"]*)\"").Select(m => m.Groups[1].Value).ToArray();

    [Fact]
    public async Task Senza_token_valido_niente_collegamento()
    {
        await using var s = Server();
        var none = await LinkRawAsync(s, null);
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.Equal("Bearer", none.Headers.WwwAuthenticate.Single().Scheme);
        Assert.Equal("unauthorized", (await none.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await LinkRawAsync(s, "rdpm_finto")).StatusCode);

        // Il cookie della plancia web non basta: la rotta è per le app.
        await s.CreateAccountAsync("mario", Pass);
        var b = Browser(s);
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/web/link");
        req.Headers.Add("Cookie", await LoginCookieAsync(b, "mario"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await b.SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task Dopo_un_riavvio_del_server_il_codice_non_vale()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rdpm-sync-test-" + Guid.NewGuid().ToString("N"));
        var db = Path.Combine(dir, "db.sqlite");
        try
        {
            string token, path;
            await using (var s1 = Server(more: o => o.DatabasePath = db))
            {
                await s1.CreateAccountAsync("mario", Pass);
                token = await s1.LoginAsync("mario", Pass);
                path = await LinkAsync(s1, token);
            }

            await using var s2 = Server(more: o => o.DatabasePath = db);
            // Il database c'è ancora (il token dell'app vale), il codice no: stava solo in memoria.
            Assert.Equal(HttpStatusCode.OK, (await s2.SendAsync(token, HttpMethod.Get, "/v1/session")).StatusCode);
            await AssertRefusedAsync(await Get(Browser(s2), path));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Il_codice_non_finisce_mai_nel_registro()
    {
        await using var s = Server();
        await s.CreateAccountAsync("mario", Pass);
        var token = await s.LoginAsync("mario", Pass);
        var path = await LinkAsync(s, token, "PC-AZIENDA");
        var code = CodeOf(path);

        await OpenAsync(Browser(s), path);
        await AssertRefusedAsync(await Get(Browser(s), path)); // anche quando è già usato

        Assert.Contains(s.Logs, l => l.Contains("Plancia web aperta dall'app") && l.Contains("mario") && l.Contains("PC-AZIENDA"));
        Assert.DoesNotContain(s.Logs, l => l.Contains(code));
        // Neanche l'impronta: è quello che il server conserva.
        var hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(code)));
        Assert.DoesNotContain(s.Logs, l => l.Contains(hash, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Il_sesto_codice_butta_il_piu_vecchio()
    {
        await using var s = Server();
        await s.CreateAccountAsync("mario", Pass);
        await s.CreateAccountAsync("luigi", Pass);
        var mario = await s.LoginAsync("mario", Pass);
        var luigi = await s.LoginAsync("luigi", Pass);

        var ofLuigi = await LinkAsync(s, luigi);
        var paths = new List<string>();
        for (var i = 0; i < 6; i++)
            paths.Add(await LinkAsync(s, mario));

        await AssertRefusedAsync(await Get(Browser(s), paths[0]));
        foreach (var p in paths.Skip(1))
            Assert.Equal(HttpStatusCode.OK, (await Get(Browser(s), p)).StatusCode);
        // Il limite è per account: i codici degli altri restano.
        Assert.Equal(HttpStatusCode.OK, (await Get(Browser(s), ofLuigi)).StatusCode);
    }

    [Fact]
    public async Task I_codici_sbagliati_contano_nei_tentativi_di_accesso()
    {
        await using var s = Server(more: o => o.MaxFailuresPerIp = 3);
        await s.CreateAccountAsync("mario", Pass);
        var token = await s.LoginAsync("mario", Pass);
        var good = await LinkAsync(s, token);

        var b = Browser(s);
        for (var i = 0; i < 3; i++)
            await AssertRefusedAsync(await Get(b, "/vpn/entra?c=sbagliato" + i));

        // Bloccato: né il collegamento giusto né la password entrano, finché la finestra non passa.
        var blocked = await Get(b, good);
        Assert.Equal((HttpStatusCode)429, blocked.StatusCode);
        Assert.False(blocked.Headers.Contains("Set-Cookie"));
        Assert.Contains("Troppi tentativi sbagliati", await blocked.Content.ReadAsStringAsync());
        var login = await b.PostAsync("/vpn/accesso", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["utente"] = "mario", ["password"] = Pass }));
        Assert.Equal((HttpStatusCode)429, login.StatusCode);

        s.Time.Advance(s.Options.FailureWindow + TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.OK, (await Get(b, await LinkAsync(s, token))).StatusCode);
    }

    [Theory]
    [InlineData("mario")]
    [InlineData("capo")]
    public async Task La_sessione_aperta_dall_app_vale_come_quella_con_la_password(string user)
    {
        await using var s = Server();
        await s.CreateAccountAsync("mario", Pass);
        await s.CreateAccountAsync("capo", Pass);
        await RegisterAsync(s, await s.LoginAsync("mario", Pass), "Ufficio");
        await RegisterAsync(s, await s.LoginAsync("capo", Pass), "Server-di-casa");

        var b = Browser(s);
        var withPassword = await DashboardAsync(b, await LoginCookieAsync(b, user));
        var fromApp = await DashboardAsync(b, await OpenAsync(b, await LinkAsync(s, await s.LoginAsync(user, Pass))));

        // Stessa pagina, a parte il token anti-falsificazione che è legato alla sessione.
        static string Normalize(string html) => Regex.Replace(html, "name=csrf value=\"[0-9A-F]+\"", "name=csrf value=\"…\"");
        Assert.Equal(Normalize(withPassword), Normalize(fromApp));
        if (user == "capo")
        {
            Assert.Contains("Reimposta password", fromApp);
            Assert.Equal(new[] { "Server-di-casa", "Ufficio" }, EditableNames(fromApp).Order());
        }
        else
        {
            Assert.DoesNotContain("Reimposta password", fromApp);
            Assert.Equal(new[] { "Ufficio" }, EditableNames(fromApp));
        }
    }

    [Fact]
    public async Task Un_collegamento_di_un_account_eliminato_non_entra_neanche_se_il_nome_torna()
    {
        await using var s = Server();
        await s.CreateAccountAsync("mario", Pass);
        var path = await LinkAsync(s, await s.LoginAsync("mario", Pass));

        var req = new HttpRequestMessage(HttpMethod.Delete, "/v1/admin/accounts/mario");
        req.Headers.Add("X-Admin-Key", TestServer.AdminKey);
        Assert.Equal(HttpStatusCode.NoContent, (await s.Http.SendAsync(req)).StatusCode);
        // Un account nuovo con lo stesso nome è un altro account.
        Assert.Equal(HttpStatusCode.Created, (await s.CreateAccountAsync("mario", Pass)).StatusCode);

        await AssertRefusedAsync(await Get(Browser(s), path));
    }
}
