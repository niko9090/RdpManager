using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using RdpmSync;

namespace RdpmSync.Tests;

/// <summary>
/// rdpm-sync 1.6.0: ogni account vede solo i suoi PC. L'elenco per le app (<c>GET /v1/vpn/overview</c>) dà solo i PC
/// dell'account del token, anche agli amministratori; nella plancia web un utente normale vede solo i suoi, gli
/// amministratori (<c>RDPM_SYNC_WEB_ADMINS</c>) tutti, per gestirli.
/// </summary>
public class VpnAccountSeparatiTests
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

    private static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static async Task<string> UserAsync(TestServer s, string user)
    {
        await s.CreateAccountAsync(user, Pass);
        return await s.LoginAsync(user, Pass);
    }

    private static async Task<string> RegisterAsync(TestServer s, string token, string name, string? key = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/vpn/devices") { Content = JsonContent.Create(new { name, publicKey = key ?? NewKey() }) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var r = await s.Http.SendAsync(req);
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("address").GetString()!.Replace("/32", "");
    }

    private static async Task<List<JsonElement>> DevicesAsync(TestServer s, string token, string from = TestServer.VpnPc)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/v1/vpn/overview");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add(TestServer.FromHeader, from);
        var r = await s.Http.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var ov = await r.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(ov.GetProperty("vpnRequired").GetBoolean());
        return ov.GetProperty("devices").EnumerateArray().ToList();
    }

    private static string[] Names(List<JsonElement> devices) =>
        devices.Select(d => d.GetProperty("name").GetString()!).Order().ToArray();

    private static async Task<string> WebPageAsync(TestServer s, string user, string from = TestServer.VpnPc)
    {
        using var browser = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = s.Http.BaseAddress };
        var login = new HttpRequestMessage(HttpMethod.Post, "/vpn/accesso")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["utente"] = user, ["password"] = Pass }),
        };
        login.Headers.Add(TestServer.FromHeader, from);
        var r = await browser.SendAsync(login);
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var cookie = r.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        var page = new HttpRequestMessage(HttpMethod.Get, "/vpn");
        page.Headers.Add("Cookie", cookie);
        page.Headers.Add(TestServer.FromHeader, from);
        var html = await browser.SendAsync(page);
        Assert.Equal(HttpStatusCode.OK, html.StatusCode);
        return await html.Content.ReadAsStringAsync();
    }

    // ---------- elenco per le app ----------

    [Fact]
    public async Task Via_VPN_ogni_account_vede_solo_i_suoi_PC()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        var mario = await UserAsync(s, "mario");
        var luisa = await UserAsync(s, "luisa");
        await RegisterAsync(s, mario, "Casa-Mario");
        await RegisterAsync(s, mario, "Portatile-Mario");
        var ufficio = await RegisterAsync(s, luisa, "Ufficio-Luisa");

        // da due PC diversi della VPN, ognuno col suo account
        Assert.Equal(["Casa-Mario", "Portatile-Mario"], Names(await DevicesAsync(s, mario, "10.66.0.2")));
        var dellaLuisa = await DevicesAsync(s, luisa, ufficio);
        Assert.Equal(["Ufficio-Luisa"], Names(dellaLuisa));
        Assert.Equal("luisa", dellaLuisa.Single().GetProperty("owner").GetString());
    }

    [Fact]
    public async Task Anche_l_amministratore_nell_app_vede_solo_i_suoi()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        var capo = await UserAsync(s, "capo");
        var mario = await UserAsync(s, "mario");
        await RegisterAsync(s, capo, "PC-Capo");
        await RegisterAsync(s, mario, "Casa-Mario");

        Assert.Equal(["PC-Capo"], Names(await DevicesAsync(s, capo)));
    }

    [Fact]
    public async Task Un_account_senza_PC_ha_l_elenco_vuoto()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        var mario = await UserAsync(s, "mario");
        var luisa = await UserAsync(s, "luisa");
        await RegisterAsync(s, mario, "Casa-Mario");

        Assert.Empty(await DevicesAsync(s, luisa));
    }

    [Fact]
    public async Task I_peer_messi_a_mano_non_sono_di_nessun_account_e_non_compaiono()
    {
        var wg = new FakeWireGuard();
        wg.Manual.Add(new WgManualPeer(NewKey(), "10.66.0.7", "Server-NAS"));
        await using var s = Server(wg);
        var mario = await UserAsync(s, "mario");
        await RegisterAsync(s, mario, "Casa-Mario");

        Assert.Equal(["Casa-Mario"], Names(await DevicesAsync(s, mario)));
    }

    [Fact]
    public async Task Un_PC_spostato_passa_nell_elenco_del_nuovo_account()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        var mario = await UserAsync(s, "mario");
        var luisa = await UserAsync(s, "luisa");
        await RegisterAsync(s, mario, "Vecchio-PC");
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/vpn/devices/Vecchio-PC/sposta")
        {
            Content = JsonContent.Create(new { fromUsername = "mario", fromSecret = TestServer.Secret("mario", Pass) }),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", luisa);
        Assert.Equal(HttpStatusCode.OK, (await s.Http.SendAsync(req)).StatusCode);

        Assert.Empty(await DevicesAsync(s, mario));
        Assert.Equal(["Vecchio-PC"], Names(await DevicesAsync(s, luisa)));
    }

    // ---------- plancia web ----------

    [Fact]
    public async Task Nella_plancia_web_un_utente_vede_solo_i_suoi_PC()
    {
        var wg = new FakeWireGuard();
        wg.Manual.Add(new WgManualPeer(NewKey(), "10.66.0.77", "Server-NAS"));
        await using var s = Server(wg);
        var mario = await UserAsync(s, "mario");
        var luisa = await UserAsync(s, "luisa");
        var casa = await RegisterAsync(s, mario, "Casa-Mario");
        var ufficio = await RegisterAsync(s, luisa, "Ufficio-Luisa");

        var html = await WebPageAsync(s, "luisa");

        Assert.Contains("Ufficio-Luisa", html);
        Assert.Contains(ufficio, html);
        Assert.DoesNotContain("Casa-Mario", html);
        Assert.DoesNotContain(casa + "<", html);
        Assert.DoesNotContain("Server-NAS", html);
        Assert.Contains("Dispositivi (1)", html);
    }

    [Fact]
    public async Task Nella_plancia_web_l_amministratore_vede_tutti_i_PC_per_gestirli()
    {
        var wg = new FakeWireGuard();
        var nas = NewKey();
        wg.Manual.Add(new WgManualPeer(nas, "10.66.0.77", "Server-NAS"));
        wg.Manual.Add(new WgManualPeer(NewKey(), "10.66.0.78", "Stampante"));
        await using var s = Server(wg);
        wg.Handshakes[nas] = s.Time.GetUtcNow().AddSeconds(-20); // lo stato dei peer a mano viene dal loro handshake
        await UserAsync(s, "capo");
        var mario = await UserAsync(s, "mario");
        var luisa = await UserAsync(s, "luisa");
        await RegisterAsync(s, mario, "Casa-Mario");
        await RegisterAsync(s, luisa, "Ufficio-Luisa");

        var html = await WebPageAsync(s, "capo");

        Assert.Contains("Casa-Mario", html);
        Assert.Contains("Ufficio-Luisa", html);
        Assert.Contains("Server-NAS</b><span class=\"on\">Connesso", html);
        Assert.Contains("Stampante</b><span class=\"off\">Non connesso", html);
        Assert.Contains("Dispositivi (4)", html);
    }
}
