using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using RdpmSync;

namespace RdpmSync.Tests;

/// <summary>
/// rdpm-sync 1.6.0: <c>GET /v1/vpn/hosts</c>, i nomi dei PC per il file hosts di marshmelloVPN. Senza token: il PC si
/// riconosce dall'indirizzo vero della connessione nel tunnel, e riceve solo i PC del suo account. Da fuori 403.
/// </summary>
public class VpnNomiHostsTests
{
    private const string ServerKey = "c2VydmVyLXB1YmxpYy1rZXktMzItYnl0ZXMtLi4uLi4=";
    private const string Pass = "frase segreta lunga";

    private static TestServer Server(FakeWireGuard? wg = null, bool realAddress = false) =>
        new(o =>
        {
            o.VpnServerPublicKey = ServerKey;
            o.VpnEndpoint = "vpn.example.com:51820";
            o.WebKdfIterations = TestServer.KdfIterations;
        }, wireGuard: wg ?? new FakeWireGuard(), realAddress: realAddress);

    private static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static async Task<string> UserAsync(TestServer s, string user)
    {
        await s.CreateAccountAsync(user, Pass);
        return await s.LoginAsync(user, Pass);
    }

    /// <summary>Registra il PC e dà il suo indirizzo, senza «/32».</summary>
    private static async Task<string> RegisterAsync(TestServer s, string token, string name)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/vpn/devices") { Content = JsonContent.Create(new { name, publicKey = NewKey() }) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var r = await s.Http.SendAsync(req);
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("address").GetString()!.Split('/')[0];
    }

    /// <param name="from">Da dove arriva la connessione per il server (null = come dice il <see cref="TestServer"/>).</param>
    private static Task<HttpResponseMessage> HostsAsync(TestServer s, string? from = null, string? forwardedFor = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/v1/vpn/hosts");
        if (from is not null)
            req.Headers.Add(TestServer.FromHeader, from);
        if (forwardedFor is not null)
            req.Headers.Add("X-Forwarded-For", forwardedFor);
        return s.Http.SendAsync(req);
    }

    /// <summary>L'elenco come «nome=indirizzo», nell'ordine della risposta.</summary>
    private static async Task<string[]> HostListAsync(TestServer s, string from)
    {
        var r = await HostsAsync(s, from);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var body = await r.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("hosts").EnumerateArray()
            .Select(h => h.GetProperty("name").GetString() + "=" + h.GetProperty("address").GetString())
            .ToArray();
    }

    private static async Task AssertVpnRequiredAsync(HttpResponseMessage r)
    {
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        var body = await r.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("vpn_required", body.GetProperty("error").GetString());
        Assert.Equal(VpnEndpoints.HostsOnlyFromVpn, body.GetProperty("message").GetString());
        Assert.True(body.GetProperty("vpnRequired").GetBoolean());
        Assert.False(body.TryGetProperty("hosts", out _));
    }

    [Fact]
    public async Task Dalla_VPN_solo_i_PC_dello_stesso_account_senza_token()
    {
        var wg = new FakeWireGuard();
        wg.Manual.Add(new WgManualPeer(NewKey(), "10.66.0.77", "Server-NAS"));
        await using var s = Server(wg);
        var mario = await UserAsync(s, "mario");
        var luisa = await UserAsync(s, "luisa");
        var ufficio = await RegisterAsync(s, mario, "Ufficio");
        var casa = await RegisterAsync(s, mario, "casa");
        var portatile = await RegisterAsync(s, luisa, "Portatile");

        Assert.Equal([$"casa={casa}", $"Ufficio={ufficio}"], await HostListAsync(s, ufficio));
        Assert.Equal([$"casa={casa}", $"Ufficio={ufficio}"], await HostListAsync(s, casa));
        Assert.Equal([$"Portatile={portatile}"], await HostListAsync(s, portatile));
        Assert.Equal([$"Portatile={portatile}"], await HostListAsync(s, "::ffff:" + portatile));
    }

    [Theory]
    [InlineData("10.66.0.200")]   // nessun PC con questo indirizzo
    [InlineData("10.66.0.77")]    // un peer messo a mano: non è di nessun account
    public async Task Un_indirizzo_che_non_e_di_un_PC_gestito_riceve_un_elenco_vuoto(string from)
    {
        var wg = new FakeWireGuard();
        wg.Manual.Add(new WgManualPeer(NewKey(), "10.66.0.77", "Server-NAS"));
        await using var s = Server(wg);
        await RegisterAsync(s, await UserAsync(s, "mario"), "Ufficio");

        var r = await HostsAsync(s, from);

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("{\"hosts\":[]}", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Un_PC_spostato_di_account_passa_all_altro_elenco()
    {
        await using var s = Server();
        var mario = await UserAsync(s, "mario");
        var luisa = await UserAsync(s, "luisa");
        var ufficio = await RegisterAsync(s, mario, "Ufficio");
        var casa = await RegisterAsync(s, mario, "Casa");
        var portatile = await RegisterAsync(s, luisa, "Portatile");

        var move = new HttpRequestMessage(HttpMethod.Post, "/v1/vpn/devices/Casa/sposta")
        {
            Content = JsonContent.Create(new { fromUsername = "mario", fromSecret = TestServer.Secret("mario", Pass) }),
        };
        move.Headers.Authorization = new AuthenticationHeaderValue("Bearer", luisa);
        Assert.Equal(HttpStatusCode.OK, (await s.Http.SendAsync(move)).StatusCode);

        Assert.Equal([$"Ufficio={ufficio}"], await HostListAsync(s, ufficio));
        Assert.Equal([$"Casa={casa}", $"Portatile={portatile}"], await HostListAsync(s, casa));
        Assert.Equal([$"Casa={casa}", $"Portatile={portatile}"], await HostListAsync(s, portatile));
    }

    [Theory]
    [InlineData("203.0.113.9")]       // da Internet
    [InlineData("127.0.0.1")]         // da Caddy
    [InlineData("172.18.0.1")]        // dalla rete dei contenitori
    [InlineData("10.66.0.1")]         // il server stesso
    [InlineData("::ffff:10.66.0.1")]
    public async Task Da_fuori_e_dal_server_stesso_403(string from)
    {
        await using var s = Server();
        await RegisterAsync(s, await UserAsync(s, "mario"), "Ufficio");

        await AssertVpnRequiredAsync(await HostsAsync(s, from));
    }

    [Theory]
    [InlineData("10.66.0.2")]
    [InlineData("203.0.113.7, 10.66.0.2")]
    public async Task X_Forwarded_For_falso_da_127_0_0_1_non_fa_entrare(string forwardedFor)
    {
        await using var s = Server(realAddress: true); // la connessione vera, da 127.0.0.1
        var address = await RegisterAsync(s, await UserAsync(s, "mario"), "Ufficio");
        Assert.Equal("10.66.0.2", address);

        await AssertVpnRequiredAsync(await HostsAsync(s, forwardedFor: forwardedFor));
    }

    [Fact]
    public async Task Un_token_non_serve_e_non_cambia_niente()
    {
        await using var s = Server();
        var mario = await UserAsync(s, "mario");
        var luisa = await UserAsync(s, "luisa");
        var ufficio = await RegisterAsync(s, mario, "Ufficio");
        await RegisterAsync(s, luisa, "Portatile");

        // col token di un altro account conta lo stesso solo l'indirizzo del tunnel
        var req = new HttpRequestMessage(HttpMethod.Get, "/v1/vpn/hosts");
        req.Headers.Add(TestServer.FromHeader, ufficio);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", luisa);
        var r = await s.Http.SendAsync(req);

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var hosts = (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("hosts");
        Assert.Equal("Ufficio", Assert.Single(hosts.EnumerateArray()).GetProperty("name").GetString());
    }
}
