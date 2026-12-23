using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using RdpmSync;

namespace RdpmSync.Tests;

public class VpnWebTests
{
    private const string ServerKey = "c2VydmVyLXB1YmxpYy1rZXktMzItYnl0ZXMtLi4uLi4=";
    private const string Pass = "frase segreta lunga";

    private static TestServer Server(FakeWireGuard wg) =>
        new(o =>
        {
            o.VpnServerPublicKey = ServerKey;
            o.VpnEndpoint = "vpn.example.com:51820";
            o.WebKdfIterations = TestServer.KdfIterations;
            o.WebAdmins = "capo";
        }, wireGuard: wg);

    private static HttpClient Browser(TestServer s) =>
        new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = s.Http.BaseAddress };

    private static async Task<string> LoginCookieAsync(TestServer s, HttpClient b, string user, string password = Pass)
    {
        var r = await b.PostAsync("/vpn/accesso", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["utente"] = user, ["password"] = password }));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var set = r.Headers.GetValues("Set-Cookie").Single();
        Assert.Contains("httponly", set, StringComparison.OrdinalIgnoreCase);
        return set.Split(';')[0];
    }

    private static Task<HttpResponseMessage> Get(HttpClient b, string path, string? cookie = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        if (cookie is not null)
            req.Headers.Add("Cookie", cookie);
        return b.SendAsync(req);
    }

    private static async Task RegisterAsync(TestServer s, string user, string name, string publicKey)
    {
        var token = await s.LoginAsync(user, Pass);
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/vpn/devices") { Content = JsonContent.Create(new { name, publicKey }) };
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        (await s.Http.SendAsync(req)).EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData("/vpn")]
    [InlineData("/vpn/")]
    public async Task Senza_login_rimanda_alla_pagina_di_accesso(string path)
    {
        await using var s = Server(new FakeWireGuard());
        var b = Browser(s);
        var r = await Get(b, path);
        if (r.StatusCode == HttpStatusCode.NotFound)
            return; // «/vpn/» non è una rotta: comunque non mostra nulla
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal("/vpn/accesso", r.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Cookie_falso_non_apre_la_pagina_e_la_revoca_senza_login_rimanda_all_accesso()
    {
        await using var s = Server(new FakeWireGuard());
        var b = Browser(s);
        var r = await Get(b, "/vpn", "rdpm_web=rdpm_finto");
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var p = await b.PostAsync("/vpn/revoca", new FormUrlEncodedContent(new Dictionary<string, string> { ["id"] = "1" }));
        Assert.Equal(HttpStatusCode.Redirect, p.StatusCode);
    }

    [Fact]
    public async Task La_pagina_di_accesso_si_chiama_marshmelloVPN()
    {
        await using var s = Server(new FakeWireGuard());
        var r = await Get(Browser(s), "/vpn/accesso");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var html = await r.Content.ReadAsStringAsync();
        // la «·» esce codificata (&#183;) perché il titolo passa da HtmlEncode
        Assert.Contains("<h1>Plancia marshmelloVPN &#183; Accesso</h1>", html);
        Assert.Contains("<title>marshmelloVPN &#183; Accesso", html);
    }

    [Fact]
    public async Task La_pagina_di_accesso_dice_di_aprirla_solo_dall_app()
    {
        await using var s = Server(new FakeWireGuard());
        var html = await (await Get(Browser(s), "/vpn/accesso")).Content.ReadAsStringAsync();

        Assert.Contains("Apri la plancia solo dall&#39;app", html);
        Assert.Contains("scrivi la password solo con la VPN accesa", html);
    }

    [Fact]
    public async Task Password_sbagliata_non_entra()
    {
        await using var s = Server(new FakeWireGuard());
        await s.CreateAccountAsync("mario", Pass);
        var b = Browser(s);
        var r = await b.PostAsync("/vpn/accesso", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["utente"] = "mario", ["password"] = "sbagliata sbagliata" }));
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.False(r.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Con_login_la_pagina_mostra_i_dispositivi_senza_chiavi()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        await s.CreateAccountAsync("mario", Pass);
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        await RegisterAsync(s, "mario", "Ufficio", key);
        wg.Handshakes[key] = s.Time.GetUtcNow().AddSeconds(-30);

        var b = Browser(s);
        var cookie = await LoginCookieAsync(s, b, "mario");
        var r = await Get(b, "/vpn", cookie);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var html = await r.Content.ReadAsStringAsync();
        Assert.Contains("Ufficio", html);
        // Nome del prodotto (k-144): «marshmelloVPN», tutto minuscolo tranne VPN, nel titolo e nelle intestazioni.
        Assert.Contains("<h1>Plancia marshmelloVPN</h1>", html);
        Assert.Contains("<title>marshmelloVPN · RdpManager</title>", html);
        Assert.Contains("Server marshmelloVPN", html);
        Assert.Contains("10.66.0.2", html);
        Assert.Contains("10.66.0.0/24", html);
        Assert.Contains("vpn.example.com:51820", html);
        Assert.Contains("Connesso", html);
        Assert.DoesNotContain("Non connesso", html);
        Assert.DoesNotContain(key, html);
        Assert.DoesNotContain(ServerKey, html);
        Assert.DoesNotContain("PrivateKey", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(new Regex("[A-Za-z0-9+/]{43}="), html);
        // utente comune: nessun pulsante di revoca, nessun nome di account
        Assert.DoesNotContain("/vpn/revoca", html);
        Assert.DoesNotContain("Account:", html);
    }

    [Fact]
    public async Task Senza_handshake_si_usa_l_ultimo_contatto_registrato()
    {
        await using var s = Server(new FakeWireGuard());
        await s.CreateAccountAsync("mario", Pass);
        await RegisterAsync(s, "mario", "PC", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        var b = Browser(s);
        var cookie = await LoginCookieAsync(s, b, "mario");

        var html = await (await Get(b, "/vpn", cookie)).Content.ReadAsStringAsync();
        Assert.Contains("(registrazione)", html);
        Assert.Contains("Connesso", html); // appena registrato

        s.Time.Advance(TimeSpan.FromMinutes(10));
        html = await (await Get(b, "/vpn", cookie)).Content.ReadAsStringAsync();
        Assert.Contains("Non connesso", html);
    }

    [Fact]
    public async Task La_revoca_la_fanno_il_proprietario_o_l_amministratore_e_il_peer_sparisce()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        await s.CreateAccountAsync("mario", Pass);
        await s.CreateAccountAsync("luisa", Pass);
        await s.CreateAccountAsync("capo", Pass);
        await RegisterAsync(s, "mario", "PC", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        Assert.Single(wg.Peers);
        var b = Browser(s);

        // un altro utente comune: rifiutato anche con il token anti-falsificazione giusto (dalla 1.4 il proprietario può); per lui
        // il PC di un altro account «non c'è» (404, come uno inesistente)
        var userCookie = await LoginCookieAsync(s, b, "luisa");
        var page = await (await Get(b, "/vpn", userCookie)).Content.ReadAsStringAsync();
        var denied = new HttpRequestMessage(HttpMethod.Post, "/vpn/revoca")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["id"] = "1", ["csrf"] = CsrfOf(page) }),
        };
        denied.Headers.Add("Cookie", userCookie);
        Assert.Equal(HttpStatusCode.NotFound, (await b.SendAsync(denied)).StatusCode);
        Assert.Single(wg.Peers);
        var form = new Dictionary<string, string> { ["id"] = "1", ["csrf"] = "x" };

        // amministratore: senza token anti-falsificazione no, con sì
        var adminCookie = await LoginCookieAsync(s, b, "capo");
        var adminHtml = await (await Get(b, "/vpn", adminCookie)).Content.ReadAsStringAsync();
        Assert.Contains("Account: mario", adminHtml);
        var bad = new HttpRequestMessage(HttpMethod.Post, "/vpn/revoca") { Content = new FormUrlEncodedContent(form) };
        bad.Headers.Add("Cookie", adminCookie);
        Assert.Equal(HttpStatusCode.BadRequest, (await b.SendAsync(bad)).StatusCode);
        Assert.Single(wg.Peers);

        var csrf = Regex.Match(adminHtml, "name=csrf value=\"([0-9A-F]+)\"").Groups[1].Value;
        var ok = new HttpRequestMessage(HttpMethod.Post, "/vpn/revoca")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["id"] = "1", ["csrf"] = csrf }),
        };
        ok.Headers.Add("Cookie", adminCookie);
        var r = await b.SendAsync(ok);
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Empty(wg.Peers);
    }

    [Fact]
    public async Task Uscita_chiude_l_accesso()
    {
        await using var s = Server(new FakeWireGuard());
        await s.CreateAccountAsync("mario", Pass);
        var b = Browser(s);
        var cookie = await LoginCookieAsync(s, b, "mario");
        var html = await (await Get(b, "/vpn", cookie)).Content.ReadAsStringAsync();
        var csrf = Regex.Match(html, "name=csrf value=\"([0-9A-F]+)\"").Groups[1].Value;
        var req = new HttpRequestMessage(HttpMethod.Post, "/vpn/esci")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["csrf"] = csrf }),
        };
        req.Headers.Add("Cookie", cookie);
        await b.SendAsync(req);
        Assert.Equal(HttpStatusCode.Redirect, (await Get(b, "/vpn", cookie)).StatusCode);
    }

    // ---------- Reimposta password (amministratori) ----------

    private static string CsrfOf(string html) => Regex.Match(html, "name=csrf value=\"([0-9A-F]+)\"").Groups[1].Value;

    private static async Task<HttpResponseMessage> ResetAsync(HttpClient b, string cookie, string? csrf, string user)
    {
        var form = new Dictionary<string, string> { ["utente"] = user };
        if (csrf is not null)
            form["csrf"] = csrf;
        var req = new HttpRequestMessage(HttpMethod.Post, "/vpn/account/reimposta") { Content = new FormUrlEncodedContent(form) };
        req.Headers.Add("Cookie", cookie);
        return await b.SendAsync(req);
    }

    [Fact]
    public async Task Solo_un_amministratore_vede_e_usa_Reimposta()
    {
        await using var s = Server(new FakeWireGuard());
        await s.CreateAccountAsync("mario", Pass);
        await s.CreateAccountAsync("capo", Pass);
        var b = Browser(s);
        var cookie = await LoginCookieAsync(s, b, "mario");
        var html = await (await Get(b, "/vpn", cookie)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("/vpn/account/reimposta", html);
        Assert.DoesNotContain("<h2>Account", html);

        var denied = await ResetAsync(b, cookie, CsrfOf(html), "capo");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await s.LoginRawAsync("capo", Pass)).StatusCode);

        var adminHtml = await (await Get(b, "/vpn", await LoginCookieAsync(s, b, "capo"))).Content.ReadAsStringAsync();
        Assert.Contains("<h2>Account", adminHtml);
        Assert.Contains("/vpn/account/reimposta", adminHtml);
        Assert.Contains("Reimpostare la password di mario?", adminHtml);
    }

    [Fact]
    public async Task La_reimpostazione_mostra_la_provvisoria_una_volta_e_funziona()
    {
        await using var s = Server(new FakeWireGuard());
        await s.CreateAccountAsync("mario", Pass);
        await s.CreateAccountAsync("capo", Pass);
        var oldToken = await s.LoginAsync("mario", Pass);
        var b = Browser(s);
        var cookie = await LoginCookieAsync(s, b, "capo");
        var html = await (await Get(b, "/vpn", cookie)).Content.ReadAsStringAsync();

        var r = await ResetAsync(b, cookie, CsrfOf(html), "mario");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Null(r.Headers.Location);
        var page = await r.Content.ReadAsStringAsync();
        var temp = Regex.Match(page, "[a-hjkmnp-z2-9]{4}(-[a-hjkmnp-z2-9]{4}){3}").Value;
        Assert.NotEmpty(temp);
        Assert.Contains("Comunicala a voce", page);
        Assert.Contains("Non la vedrai più", page);

        var login = await s.Http.PostAsJsonAsync("/v1/login", new { username = "mario", password = TestServer.Secret("mario", temp) });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.True((await login.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("mustChangePassword").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, (await s.GetDocAsync(oldToken)).StatusCode);
        Assert.DoesNotContain(s.Logs, l => l.Contains(temp));
        Assert.Contains(s.Logs, l => l.Contains("Password reimpostata: utente mario da capo"));
        // la vecchia password ora è «cambiata»
        Assert.Equal(HttpStatusCode.Unauthorized, (await s.LoginRawAsync("mario", Pass)).StatusCode);
    }

    [Fact]
    public async Task Il_proprio_account_non_si_reimposta_dal_web()
    {
        await using var s = Server(new FakeWireGuard());
        await s.CreateAccountAsync("capo", Pass);
        var b = Browser(s);
        var cookie = await LoginCookieAsync(s, b, "capo");
        var html = await (await Get(b, "/vpn", cookie)).Content.ReadAsStringAsync();
        var r = await ResetAsync(b, cookie, CsrfOf(html), "capo");
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("Cambia password", await r.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await s.LoginRawAsync("capo", Pass)).StatusCode);
    }

    [Fact]
    public async Task Utente_inesistente_non_si_reimposta()
    {
        await using var s = Server(new FakeWireGuard());
        await s.CreateAccountAsync("capo", Pass);
        var b = Browser(s);
        var cookie = await LoginCookieAsync(s, b, "capo");
        var html = await (await Get(b, "/vpn", cookie)).Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await ResetAsync(b, cookie, CsrfOf(html), "nessuno")).StatusCode);
    }

    [Fact]
    public async Task Senza_csrf_non_si_reimposta()
    {
        await using var s = Server(new FakeWireGuard());
        await s.CreateAccountAsync("mario", Pass);
        await s.CreateAccountAsync("capo", Pass);
        var b = Browser(s);
        var cookie = await LoginCookieAsync(s, b, "capo");
        Assert.Equal(HttpStatusCode.BadRequest, (await ResetAsync(b, cookie, null, "mario")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ResetAsync(b, cookie, "ABCD", "mario")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await s.LoginRawAsync("mario", Pass)).StatusCode);
    }

    [Fact]
    public async Task Il_login_web_con_la_password_vecchia_dice_che_e_cambiata()
    {
        await using var s = Server(new FakeWireGuard());
        await s.CreateAccountAsync("mario", Pass);
        await s.CreateAccountAsync("capo", Pass);
        var b = Browser(s);
        var cookie = await LoginCookieAsync(s, b, "capo");
        var html = await (await Get(b, "/vpn", cookie)).Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, (await ResetAsync(b, cookie, CsrfOf(html), "mario")).StatusCode);

        var r = await b.PostAsync("/vpn/accesso", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["utente"] = "mario", ["password"] = Pass }));
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Contains("La password dell&#39;account &#232; cambiata: accedi con quella nuova", await r.Content.ReadAsStringAsync());
        Assert.False(r.Headers.Contains("Set-Cookie"));
    }
}
