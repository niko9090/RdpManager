using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using RdpmSync;

namespace RdpmSync.Tests;

/// <summary>
/// rdpm-sync 1.6.0: l'elenco dei PC e la plancia web solo attraverso il tunnel. «Via VPN» vuol dire che la connessione TCP
/// arriva da un indirizzo della rete della VPN (<see cref="VpnEndpoints.Network"/>); X-Forwarded-For non conta mai.
/// </summary>
public class VpnSoloDallaVpnTests
{
    private const string ServerKey = "c2VydmVyLXB1YmxpYy1rZXktMzItYnl0ZXMtLi4uLi4=";
    private const string Pass = "frase segreta lunga";
    private const string Fuori = "203.0.113.9";
    private const string Blocco = "La plancia si apre solo da un PC o da un telefono con la VPN accesa.";

    private static TestServer Server(FakeWireGuard wg, bool realAddress = false, Action<SyncOptions>? more = null) =>
        new(o =>
        {
            o.VpnServerPublicKey = ServerKey;
            o.VpnEndpoint = "vpn.example.com:51820";
            o.VpnLanEndpoint = "192.0.2.10:51820";
            o.WebKdfIterations = TestServer.KdfIterations;
            o.WebAdmins = "capo";
            more?.Invoke(o);
        }, wireGuard: wg, realAddress: realAddress);

    private static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static async Task<string> UserAsync(TestServer s, string user)
    {
        await s.CreateAccountAsync(user, Pass);
        return await s.LoginAsync(user, Pass);
    }

    private static async Task RegisterAsync(TestServer s, string token, string name)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/vpn/devices") { Content = JsonContent.Create(new { name, publicKey = NewKey() }) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        (await s.Http.SendAsync(req)).EnsureSuccessStatusCode();
    }

    /// <param name="from">Da dove arriva la connessione per il server (null = come dice il <see cref="TestServer"/>).</param>
    private static Task<HttpResponseMessage> SendAsync(TestServer s, HttpMethod method, string path, string? token = null,
        string? from = null, string? forwardedFor = null, HttpContent? content = null, string? cookie = null)
    {
        var req = new HttpRequestMessage(method, path) { Content = content };
        if (token is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (from is not null)
            req.Headers.Add(TestServer.FromHeader, from);
        if (forwardedFor is not null)
            req.Headers.Add("X-Forwarded-For", forwardedFor);
        if (cookie is not null)
            req.Headers.Add("Cookie", cookie);
        return Browser(s).SendAsync(req);
    }

    private static HttpClient Browser(TestServer s) =>
        new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = s.Http.BaseAddress };

    private static async Task<JsonElement> OverviewAsync(TestServer s, string token, string? from = null, string? forwardedFor = null)
    {
        var r = await SendAsync(s, HttpMethod.Get, "/v1/vpn/overview", token, from, forwardedFor);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await r.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static FormUrlEncodedContent Form(params (string Key, string Value)[] fields) =>
        new(fields.ToDictionary(f => f.Key, f => f.Value));

    private static async Task<string> LoginCookieAsync(TestServer s, string user)
    {
        var r = await SendAsync(s, HttpMethod.Post, "/vpn/accesso", content: Form(("utente", user), ("password", Pass)));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        return r.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
    }

    private static async Task<string> CsrfAsync(TestServer s, string cookie)
    {
        var html = await (await SendAsync(s, HttpMethod.Get, "/vpn", cookie: cookie)).Content.ReadAsStringAsync();
        return Regex.Match(html, "name=csrf value=\"([^\"]+)\"").Groups[1].Value;
    }

    private static async Task AssertBlockedAsync(HttpResponseMessage r)
    {
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.False(r.Headers.Contains("Set-Cookie"));
        var html = await r.Content.ReadAsStringAsync();
        Assert.Contains(WebUtility.HtmlEncode(Blocco), html);
        Assert.DoesNotContain("<form", html);
        Assert.DoesNotContain("10.66.0.", html);
    }

    // ---------- chi è «via VPN» ----------

    [Theory]
    [InlineData("10.66.0.2", true)]
    [InlineData("10.66.0.254", true)]
    [InlineData("::ffff:10.66.0.7", true)]
    [InlineData("10.66.0.1", false)]   // il server stesso: nessun PC arriva da lì
    [InlineData("::ffff:10.66.0.1", false)]
    [InlineData("10.66.0.0", false)]
    [InlineData("10.66.0.255", false)]
    [InlineData("10.66.1.5", false)]
    [InlineData("10.65.0.5", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("172.17.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("203.0.113.9", false)]
    public void Via_VPN_e_un_indirizzo_della_rete_della_VPN(string address, bool inside) =>
        Assert.Equal(inside, VpnEndpoints.FromVpn(IPAddress.Parse(address)));

    [Fact]
    public void Senza_indirizzo_non_e_via_VPN() => Assert.False(VpnEndpoints.FromVpn(null));

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("false", false)]
    [InlineData("1", false)] // ASP.NET accende le intestazioni inoltrate solo con «true»
    [InlineData(null, false)]
    public void Con_le_intestazioni_inoltrate_di_ASP_NET_accese_un_avviso_all_avvio(string? value, bool warn) =>
        Assert.Equal(warn, SyncApp.ForwardedHeadersOn(value));

    [Fact]
    public void In_produzione_conta_l_indirizzo_della_connessione()
    {
        var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("10.66.0.8");
        ctx.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
        Assert.Equal(IPAddress.Parse("10.66.0.8"), new SyncOptions().ConnectionAddress(ctx));
    }

    // ---------- GET /v1/vpn/overview ----------

    [Fact]
    public async Task Elenco_via_VPN_come_prima_con_vpnRequired_falso()
    {
        await using var s = Server(new FakeWireGuard());
        var token = await UserAsync(s, "mario");
        await RegisterAsync(s, token, "Ufficio");

        var ov = await OverviewAsync(s, token, from: "10.66.0.2");

        Assert.False(ov.GetProperty("vpnRequired").GetBoolean());
        Assert.Equal("Ufficio", Assert.Single(ov.GetProperty("devices").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal("10.66.0.0/24", ov.GetProperty("network").GetString());
        Assert.Equal("192.0.2.10:51820", ov.GetProperty("lanEndpoint").GetString());
    }

    [Fact]
    public async Task Elenco_da_fuori_vuoto_con_vpnRequired_ma_rete_e_indirizzo_di_casa_restano()
    {
        await using var s = Server(new FakeWireGuard(), realAddress: true);
        var token = await UserAsync(s, "mario");
        await RegisterAsync(s, token, "Ufficio");

        var ov = await OverviewAsync(s, token); // la connessione vera viene da 127.0.0.1: per esempio da Caddy

        Assert.True(ov.GetProperty("vpnRequired").GetBoolean());
        Assert.Equal(0, ov.GetProperty("devices").GetArrayLength());
        Assert.Equal("10.66.0.0/24", ov.GetProperty("network").GetString());
        Assert.Equal("192.0.2.10:51820", ov.GetProperty("lanEndpoint").GetString());
    }

    [Theory]
    [InlineData("10.66.0.5")]
    [InlineData("203.0.113.7, 10.66.0.5")]
    [InlineData("10.66.0.5, 10.66.0.6")]
    public async Task X_Forwarded_For_falso_non_fa_entrare(string forwardedFor)
    {
        await using var s = Server(new FakeWireGuard(), realAddress: true);
        var token = await UserAsync(s, "mario");
        await RegisterAsync(s, token, "Ufficio");

        var ov = await OverviewAsync(s, token, forwardedFor: forwardedFor);

        Assert.True(ov.GetProperty("vpnRequired").GetBoolean());
        Assert.Equal(0, ov.GetProperty("devices").GetArrayLength());
    }

    [Theory]
    [InlineData("::ffff:10.66.0.7", false)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("172.18.0.1", true)]
    public async Task Indirizzi_IPv4_in_IPv6_e_rete_di_Docker(string from, bool vpnRequired)
    {
        await using var s = Server(new FakeWireGuard());
        var token = await UserAsync(s, "mario");
        await RegisterAsync(s, token, "Ufficio");

        var ov = await OverviewAsync(s, token, from: from);

        Assert.Equal(vpnRequired, ov.GetProperty("vpnRequired").GetBoolean());
        Assert.Equal(vpnRequired ? 0 : 1, ov.GetProperty("devices").GetArrayLength());
    }

    [Fact]
    public async Task Elenco_senza_token_resta_401_anche_da_fuori()
    {
        await using var s = Server(new FakeWireGuard(), realAddress: true);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(s, HttpMethod.Get, "/v1/vpn/overview")).StatusCode);
    }

    // ---------- quello che resta pubblico ----------

    [Fact]
    public async Task I_PC_dell_account_login_e_salute_restano_pubblici()
    {
        await using var s = Server(new FakeWireGuard(), realAddress: true);
        var token = await UserAsync(s, "mario");
        await RegisterAsync(s, token, "Ufficio");

        var mine = await SendAsync(s, HttpMethod.Get, "/v1/vpn/devices", token);
        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
        var list = await mine.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Ufficio", Assert.Single(list.EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(s, HttpMethod.Get, "/health")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await s.LoginRawAsync("mario", Pass)).StatusCode);
        var link = await SendAsync(s, HttpMethod.Post, "/v1/web/link", token);
        Assert.Equal(HttpStatusCode.OK, link.StatusCode); // il codice si chiede da fuori; la pagina si apre dall'indirizzo interno
    }

    // ---------- plancia web ----------

    [Theory]
    [InlineData("/vpn")]
    [InlineData("/vpn/")]
    [InlineData("/vpn/accesso")]
    [InlineData("/VPN/Accesso")]
    [InlineData("/vpn/entra?c=qualcosa")]
    [InlineData("/vpn/qualunque")]
    public async Task Plancia_web_da_fuori_403_senza_modulo_ne_elenco(string path)
    {
        await using var s = Server(new FakeWireGuard());
        await AssertBlockedAsync(await SendAsync(s, HttpMethod.Get, path, from: Fuori));
    }

    [Fact]
    public async Task Plancia_web_da_fuori_vera_403_anche_con_X_Forwarded_For_della_VPN()
    {
        await using var s = Server(new FakeWireGuard(), realAddress: true);
        await AssertBlockedAsync(await SendAsync(s, HttpMethod.Get, "/vpn/accesso", forwardedFor: "10.66.0.5"));
    }

    [Fact]
    public async Task Plancia_web_da_dentro_si_apre()
    {
        await using var s = Server(new FakeWireGuard());
        var token = await UserAsync(s, "mario");
        await RegisterAsync(s, token, "Ufficio");

        var login = await SendAsync(s, HttpMethod.Get, "/vpn/accesso", from: "10.66.0.3");
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Contains("<form", await login.Content.ReadAsStringAsync());
        var cookie = await LoginCookieAsync(s, "mario");
        var page = await SendAsync(s, HttpMethod.Get, "/vpn", from: "::ffff:10.66.0.3", cookie: cookie);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("Ufficio", await page.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Accesso_da_fuori_non_conta_come_tentativo_sbagliato()
    {
        await using var s = Server(new FakeWireGuard());
        await s.CreateAccountAsync("mario", Pass);

        for (int i = 0; i < 40; i++)
        {
            var r = await SendAsync(s, HttpMethod.Post, "/vpn/accesso", from: Fuori,
                content: Form(("utente", "mario"), ("password", "sbagliata sbagliata")));
            await AssertBlockedAsync(r);
        }

        // Dallo stesso indirizzo vero (127.0.0.1) ma dentro la VPN: nessun blocco per troppi tentativi.
        Assert.StartsWith("rdpm_web=", await LoginCookieAsync(s, "mario"));
    }

    [Fact]
    public async Task Accesso_giusto_da_fuori_non_da_la_sessione()
    {
        await using var s = Server(new FakeWireGuard());
        await s.CreateAccountAsync("mario", Pass);
        await AssertBlockedAsync(await SendAsync(s, HttpMethod.Post, "/vpn/accesso", from: Fuori,
            content: Form(("utente", "mario"), ("password", Pass))));
    }

    [Fact]
    public async Task Il_collegamento_dall_app_aperto_da_fuori_non_si_consuma()
    {
        await using var s = Server(new FakeWireGuard());
        var token = await UserAsync(s, "mario");
        var link = await SendAsync(s, HttpMethod.Post, "/v1/web/link", token, from: Fuori);
        var path = (await link.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("path").GetString()!;

        await AssertBlockedAsync(await SendAsync(s, HttpMethod.Get, path, from: Fuori));

        var inside = await SendAsync(s, HttpMethod.Get, path, from: "10.66.0.4");
        Assert.Equal(HttpStatusCode.OK, inside.StatusCode);
        Assert.StartsWith("rdpm_web=", inside.Headers.GetValues("Set-Cookie").Single());
    }

    [Theory]
    [InlineData("/vpn/pc/elimina")]
    [InlineData("/vpn/revoca")]
    [InlineData("/vpn/pc/modifica")]
    [InlineData("/vpn/impostazioni")]
    [InlineData("/vpn/account/reimposta")]
    [InlineData("/vpn/esci")]
    public async Task Le_modifiche_da_fuori_non_passano_neanche_con_la_sessione(string path)
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        await s.CreateAccountAsync("capo", Pass);
        var token = await s.LoginAsync("capo", Pass);
        await RegisterAsync(s, token, "Ufficio");
        await s.CreateAccountAsync("luisa", Pass);
        var cookie = await LoginCookieAsync(s, "capo");
        var csrf = await CsrfAsync(s, cookie);
        Assert.NotEqual("", csrf);
        var before = await OverviewAsync(s, token);
        var id = before.GetProperty("devices")[0].GetProperty("deviceId").GetString()!["dev-".Length..];

        var r = await SendAsync(s, HttpMethod.Post, path, from: Fuori, cookie: cookie, content: Form(
            ("csrf", csrf), ("id", id), ("nome", "Altro"), ("indirizzo", "10.66.0.9"), ("account", "luisa"),
            ("giorni", "5"), ("utente", "luisa")));

        await AssertBlockedAsync(r);
        var after = await OverviewAsync(s, token);
        var pc = Assert.Single(after.GetProperty("devices").EnumerateArray());
        Assert.Equal("Ufficio", pc.GetProperty("name").GetString());
        Assert.Equal("10.66.0.2", pc.GetProperty("address").GetString());
        Assert.Equal("capo", pc.GetProperty("owner").GetString());
        Assert.Single(wg.Peers);
        // La sessione è ancora buona: «esci» da fuori non l'ha chiusa.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(s, HttpMethod.Get, "/vpn", cookie: cookie)).StatusCode);
    }
}
