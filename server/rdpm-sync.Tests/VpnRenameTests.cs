using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using RdpmSync;

namespace RdpmSync.Tests;

/// <summary>Rinomina di un PC dell'account (POST /v1/vpn/devices/{name}/rename).</summary>
public class VpnRenameTests
{
    private const string ServerKey = "c2VydmVyLXB1YmxpYy1rZXktMzItYnl0ZXMtLi4uLi4=";
    private const string Password = "frase segreta lunga";

    private static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static TestServer Server(IWireGuardPeers wg) =>
        new(o =>
        {
            o.VpnServerPublicKey = ServerKey;
            o.VpnEndpoint = "vpn.example.com:51820";
            o.MaxFileBytes = 1024;
        }, wireGuard: wg);

    private static async Task<string> UserAsync(TestServer s, string user)
    {
        await s.CreateAccountAsync(user, Password);
        return await s.LoginAsync(user, Password);
    }

    private static Task<HttpResponseMessage> Send(TestServer s, string token, HttpMethod m, string path, HttpContent? content = null,
        string? device = null)
    {
        var req = new HttpRequestMessage(m, path) { Content = content };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (device is not null)
            req.Headers.Add(VpnEndpoints.DeviceHeader, device);
        return s.Http.SendAsync(req);
    }

    private static Task<HttpResponseMessage> Register(TestServer s, string token, string name, string key) =>
        Send(s, token, HttpMethod.Post, "/v1/vpn/devices", JsonContent.Create(new { name, publicKey = key }));

    private static Task<HttpResponseMessage> Rename(TestServer s, string token, string name, string? newName) =>
        Send(s, token, HttpMethod.Post, $"/v1/vpn/devices/{Uri.EscapeDataString(name)}/rename", JsonContent.Create(new { name = newName }));

    private static async Task<JsonElement> Json(HttpResponseMessage r) => await r.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<JsonElement[]> Devices(TestServer s, string token)
    {
        var r = await Send(s, token, HttpMethod.Get, "/v1/vpn/devices");
        r.EnsureSuccessStatusCode();
        return (await Json(r)).EnumerateArray().ToArray();
    }

    private static async Task<string[]> Names(TestServer s, string token) =>
        (await Devices(s, token)).Select(d => d.GetProperty("name").GetString()!).ToArray();

    private static async Task<JsonElement[]> Incoming(TestServer s, string token, string device)
    {
        var r = await Send(s, token, HttpMethod.Get, "/v1/vpn/files", device: device);
        r.EnsureSuccessStatusCode();
        return (await Json(r)).GetProperty("files").EnumerateArray().ToArray();
    }

    [Fact]
    public async Task Rinomina_riuscito_cambia_l_elenco_per_tutti_i_pc_e_l_etichetta_in_wg0_conf()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rdpm-wg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // wg0.conf vero e «wg» finto (uno script che non fa nulla): si legge il file che il server scrive.
            var conf = Path.Combine(dir, "wg0.conf");
            File.WriteAllText(conf, "[Interface]\nAddress = 10.66.0.1/24\nListenPort = 51820\nPrivateKey = SEGRETA\n");
            string wgExe;
            if (OperatingSystem.IsWindows())
            {
                wgExe = Path.Combine(dir, "wg.cmd");
                File.WriteAllText(wgExe, "@echo off\r\nexit /b 0\r\n");
            }
            else
            {
                wgExe = Path.Combine(dir, "wg.sh");
                File.WriteAllText(wgExe, "#!/bin/sh\nexit 0\n");
                File.SetUnixFileMode(wgExe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            await using (var s = Server(new WgCliPeers(conf, "wg0", wgExe)))
            {
                var token = await UserAsync(s, "mario");
                var otherPc = await s.LoginAsync("mario", Password); // un altro PC dello stesso account
                var key = NewKey();
                Assert.Equal(HttpStatusCode.Created, (await Register(s, token, "Ufficio", key)).StatusCode);
                Assert.Matches(new Regex(@"# PC: \d+-Ufficio\n"), File.ReadAllText(conf));

                var r = await Rename(s, token, "Ufficio", "  Studio  ");

                Assert.Equal(HttpStatusCode.OK, r.StatusCode);
                var j = await Json(r);
                Assert.Equal("Studio", j.GetProperty("name").GetString());
                Assert.Equal("10.66.0.2/32", j.GetProperty("address").GetString());

                var pc = Assert.Single(await Devices(s, otherPc));
                Assert.Equal("Studio", pc.GetProperty("name").GetString());
                Assert.Equal("10.66.0.2/32", pc.GetProperty("address").GetString());
                Assert.Equal(key, pc.GetProperty("publicKey").GetString());

                var text = File.ReadAllText(conf);
                Assert.Matches(new Regex(@"# PC: \d+-Studio\n"), text);
                Assert.DoesNotContain("Ufficio", text);
                Assert.Equal([key], WgConfFile.ManagedKeys(text)); // stesso peer: chiave e indirizzo non cambiano
                Assert.Contains("AllowedIPs = 10.66.0.2/32", text);

                // il nome vecchio non esiste più
                Assert.Equal(HttpStatusCode.NotFound, (await Rename(s, token, "Ufficio", "Altro")).StatusCode);
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Se_wireguard_non_risponde_il_rinomina_vale_lo_stesso()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        var token = await UserAsync(s, "mario");
        await Register(s, token, "Ufficio", NewKey());
        wg.Fail = true;

        var r = await Rename(s, token, "Ufficio", "Studio");

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(["Studio"], await Names(s, token));
        Assert.EndsWith("-Ufficio", Assert.Single(wg.Peers).Label); // l'etichetta si riallinea alla prossima scrittura

        wg.Fail = false;
        await Register(s, token, "Casa", NewKey());
        Assert.Contains(wg.Peers, p => p.Label.EndsWith("-Studio"));
    }

    [Fact]
    public async Task Cambiare_solo_maiuscole_e_minuscole_dello_stesso_pc_e_permesso()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        var token = await UserAsync(s, "mario");
        await Register(s, token, "Ufficio", NewKey());

        var r = await Rename(s, token, "ufficio", "UFFICIO"); // anche il nome vecchio si cerca senza maiuscole

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("UFFICIO", (await Json(r)).GetProperty("name").GetString());
        Assert.Equal(["UFFICIO"], await Names(s, token));
        Assert.EndsWith("-UFFICIO", Assert.Single(wg.Peers).Label);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("nome/strano")]
    [InlineData("à-accentata")]
    [InlineData(null)]
    public async Task Nome_nuovo_non_valido_400_con_il_testo_della_registrazione(string? newName)
    {
        await using var s = Server(new FakeWireGuard());
        var token = await UserAsync(s, "mario");
        await Register(s, token, "Ufficio", NewKey());
        var expected = (await Json(await Register(s, token, "nome/strano", NewKey()))).GetProperty("message").GetString();

        var r = await Rename(s, token, "Ufficio", newName);

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        var j = await Json(r);
        Assert.Equal("invalid_name", j.GetProperty("error").GetString());
        Assert.Equal(expected, j.GetProperty("message").GetString());
        Assert.Equal(["Ufficio"], await Names(s, token));
    }

    [Fact]
    public async Task Nome_troppo_lungo_400()
    {
        await using var s = Server(new FakeWireGuard());
        var token = await UserAsync(s, "mario");
        await Register(s, token, "Ufficio", NewKey());

        Assert.Equal(HttpStatusCode.OK, (await Rename(s, token, "Ufficio", new string('a', 64))).StatusCode);
        var r = await Rename(s, token, new string('a', 64), new string('b', 65));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("invalid_name", (await Json(r)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Nome_gia_usato_da_un_altro_pc_dell_account_409()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        var token = await UserAsync(s, "mario");
        await Register(s, token, "Casa", NewKey());
        await Register(s, token, "Ufficio", NewKey());

        var r = await Rename(s, token, "Casa", "ufficio"); // anche con maiuscole diverse è lo stesso nome

        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        var j = await Json(r);
        Assert.Equal("name_taken", j.GetProperty("error").GetString());
        Assert.Equal("C'è già un PC con questo nome nel tuo account.", j.GetProperty("message").GetString());
        Assert.Equal(["Casa", "Ufficio"], await Names(s, token));
    }

    [Fact]
    public async Task Il_pc_di_un_altro_account_non_si_rinomina_404()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        var mario = await UserAsync(s, "mario");
        var luisa = await UserAsync(s, "luisa");
        await Register(s, mario, "Casa", NewKey());
        await Register(s, luisa, "Portatile", NewKey());

        var r = await Rename(s, luisa, "Casa", "Mia");
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        var j = await Json(r);
        Assert.Equal("not_found", j.GetProperty("error").GetString());
        Assert.Equal("Nessun PC con questo nome nel tuo account.", j.GetProperty("message").GetString());
        Assert.Equal(["Casa"], await Names(s, mario));

        // il nome usato in un altro account non conta: mario può chiamare «Portatile» il suo PC
        Assert.Equal(HttpStatusCode.OK, (await Rename(s, mario, "Casa", "Portatile")).StatusCode);
        Assert.Equal(["Portatile"], await Names(s, mario));
        Assert.Equal(["Portatile"], await Names(s, luisa));
        Assert.Equal(2, wg.Peers.Count);
    }

    [Fact]
    public async Task Un_file_in_attesa_segue_il_pc_rinominato()
    {
        await using var s = Server(new FakeWireGuard());
        var mario = await UserAsync(s, "mario");
        var luisa = await UserAsync(s, "luisa");
        foreach (var d in new[] { "Casa", "Ufficio" })
            await Register(s, mario, d, NewKey());
        foreach (var d in new[] { "Portatile", "Ufficio" }) // stesso nome di PC, altro account
            await Register(s, luisa, d, NewKey());
        var data = RandomNumberGenerator.GetBytes(300);
        var up = await Send(s, mario, HttpMethod.Post, "/v1/vpn/files?to=Ufficio&name=relazione.pdf", new ByteArrayContent(data), "Casa");
        Assert.Equal(HttpStatusCode.Created, up.StatusCode);
        var id = (await Json(up)).GetProperty("id").GetString()!;
        await Send(s, luisa, HttpMethod.Post, "/v1/vpn/files?to=Ufficio&name=suo.txt", new ByteArrayContent([1]), "Portatile");

        Assert.Equal(HttpStatusCode.OK, (await Rename(s, mario, "Ufficio", "Studio")).StatusCode);

        var item = Assert.Single(await Incoming(s, mario, "Studio"));
        Assert.Equal(id, item.GetProperty("id").GetString());
        Assert.Equal("Studio", item.GetProperty("to").GetString());
        Assert.Equal("relazione.pdf", item.GetProperty("name").GetString());
        // col nome vecchio il PC non esiste più
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(s, mario, HttpMethod.Get, "/v1/vpn/files", device: "Ufficio")).StatusCode);
        // il file di luisa per il suo «Ufficio» resta dov'era
        Assert.Equal("suo.txt", Assert.Single(await Incoming(s, luisa, "Ufficio")).GetProperty("name").GetString());

        var acc = await Send(s, mario, HttpMethod.Post, $"/v1/vpn/files/{id}/accept", device: "Studio");
        Assert.Equal(HttpStatusCode.OK, acc.StatusCode);
        Assert.Equal(data, await acc.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Registrazione_ripetuta_col_nome_vecchio_e_la_stessa_chiave_da_il_profilo_col_nome_nuovo()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        var token = await UserAsync(s, "mario");
        var key = NewKey();
        var first = await Json(await Register(s, token, "Ufficio", key));
        await Rename(s, token, "Ufficio", "Studio");

        // il PC rinominato da un altro non lo sa ancora e si registra di nuovo col suo nome vecchio
        var again = await Register(s, token, "Ufficio", key);

        Assert.Equal(HttpStatusCode.OK, again.StatusCode); // 200: già presente, nessun PC nuovo
        var j = await Json(again);
        Assert.Equal("Studio", j.GetProperty("name").GetString());
        Assert.Equal(first.GetProperty("address").GetString(), j.GetProperty("address").GetString());
        Assert.Equal(["Studio"], await Names(s, token));
        var peer = Assert.Single(wg.Peers);
        Assert.Equal(key, peer.PublicKey);
        Assert.EndsWith("-Studio", peer.Label);
    }

    [Fact]
    public async Task Senza_token_o_con_token_falso_401()
    {
        await using var s = Server(new FakeWireGuard());
        var token = await UserAsync(s, "mario");
        await Register(s, token, "Ufficio", NewKey());

        var anon = await s.Http.PostAsJsonAsync("/v1/vpn/devices/Ufficio/rename", new { name = "Studio" });
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Rename(s, "rdpm_falso", "Ufficio", "Studio")).StatusCode);
        Assert.Equal(["Ufficio"], await Names(s, token));
    }
}
