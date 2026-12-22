using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using RdpmSync;

namespace RdpmSync.Tests;

/// <summary>
/// Separazione di rete fra account (rdpm-sync 1.6.0): il server scrive in <c>run</c> le regole per
/// <c>iptables-legacy-restore --noflush</c> (catena <c>RDPM-ISOLA</c>) e il contenitore wireguard le applica. Qui: le
/// regole, la scrittura atomica, lo stato per /health, il permesso «rete di casa» e la sua migrazione.
/// </summary>
public sealed class VpnSeparazioneReteTests : IDisposable
{
    private const string ServerKey = "c2VydmVyLXB1YmxpYy1rZXktMzItYnl0ZXMtLi4uLi4=";
    private const string Pass = "frase segreta lunga";
    private static readonly string[] Casa = ["192.0.2.0/24"];

    private readonly string _run = Path.Combine(Path.GetTempPath(), "rdpm-isola-" + Guid.NewGuid().ToString("N"));

    public VpnSeparazioneReteTests() => Directory.CreateDirectory(_run);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_run, true); } catch (IOException) { }
    }

    private static VpnIsolationDevice D(long account, string address) => new(account, address);

    private static string[] Lines(string rules) => rules.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static string[] Rules(string rules) => Lines(rules).Where(l => l.StartsWith("-A ", StringComparison.Ordinal)).ToArray();

    // ---------- le regole ----------

    [Fact]
    public void I_PC_dello_stesso_account_si_parlano_quelli_di_account_diversi_no()
    {
        var text = VpnIsolation.Build([D(1, "10.66.0.2"), D(1, "10.66.0.3"), D(2, "10.66.0.4")], new HashSet<long>(), Casa, []);
        var lines = Lines(text);

        Assert.Equal("*filter", lines.First(l => !l.StartsWith('#')));
        Assert.Contains(":RDPM-ISOLA - [0:0]", lines);
        Assert.Equal("COMMIT", lines[^1]);
        var rules = Rules(text);
        Assert.Equal("-A RDPM-ISOLA -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT", rules[0]);
        Assert.Contains("-A RDPM-ISOLA -s 10.66.0.2/32 -d 10.66.0.3/32 -j ACCEPT", rules);
        Assert.Contains("-A RDPM-ISOLA -s 10.66.0.3/32 -d 10.66.0.2/32 -j ACCEPT", rules);
        Assert.DoesNotContain(rules, r => r.Contains("10.66.0.4/32"));
        // in fondo: fra PC della VPN e verso la rete di casa, tutto il resto si ferma; Internet passa (RETURN a FORWARD)
        Assert.Equal(["-A RDPM-ISOLA -o wg0 -j DROP", "-A RDPM-ISOLA -d 192.0.2.0/24 -j DROP"], rules[^2..]);
    }

    [Fact]
    public void La_rete_di_casa_solo_per_gli_account_col_permesso()
    {
        var rules = Rules(VpnIsolation.Build([D(1, "10.66.0.2"), D(1, "10.66.0.3"), D(2, "10.66.0.4")], new HashSet<long> { 1 },
            ["192.0.2.0/24", "198.51.100.0/24"], []));

        Assert.Contains("-A RDPM-ISOLA -s 10.66.0.2/32 -d 192.0.2.0/24 -j ACCEPT", rules);
        Assert.Contains("-A RDPM-ISOLA -s 10.66.0.3/32 -d 198.51.100.0/24 -j ACCEPT", rules);
        Assert.DoesNotContain(rules, r => r.Contains("-s 10.66.0.4/32"));
        Assert.Contains("-A RDPM-ISOLA -d 192.0.2.0/24 -j DROP", rules);
        Assert.Contains("-A RDPM-ISOLA -d 198.51.100.0/24 -j DROP", rules);
        // il permesso viene prima del divieto
        Assert.True(Array.IndexOf(rules, "-A RDPM-ISOLA -s 10.66.0.2/32 -d 192.0.2.0/24 -j ACCEPT")
                    < Array.IndexOf(rules, "-A RDPM-ISOLA -d 192.0.2.0/24 -j DROP"));
    }

    [Fact]
    public void Un_account_senza_PC_non_aggiunge_niente()
    {
        var without = VpnIsolation.Build([D(1, "10.66.0.2")], new HashSet<long> { 1 }, Casa, []);
        var with = VpnIsolation.Build([D(1, "10.66.0.2")], new HashSet<long> { 1, 3 }, Casa, []);

        Assert.Equal(without, with);
    }

    [Fact]
    public void Un_PC_da_solo_nell_account_non_parla_con_nessun_altro_PC()
    {
        var rules = Rules(VpnIsolation.Build([D(1, "10.66.0.2"), D(2, "10.66.0.3")], new HashSet<long>(), Casa, []));

        Assert.DoesNotContain(rules, r => r.Contains("-d 10.66.0."));
    }

    [Fact]
    public void I_peer_messi_a_mano_restano_come_prima()
    {
        var rules = Rules(VpnIsolation.Build([D(1, "10.66.0.2")], new HashSet<long>(), Casa, ["10.66.0.7"]));

        Assert.Contains("-A RDPM-ISOLA -s 10.66.0.7/32 -j ACCEPT", rules);
        Assert.Contains("-A RDPM-ISOLA -d 10.66.0.7/32 -j ACCEPT", rules);
        Assert.True(Array.IndexOf(rules, "-A RDPM-ISOLA -d 10.66.0.7/32 -j ACCEPT") < Array.IndexOf(rules, "-A RDPM-ISOLA -o wg0 -j DROP"));
    }

    [Fact]
    public void Le_stesse_regole_in_qualunque_ordine()
    {
        var a = VpnIsolation.Build([D(1, "10.66.0.2"), D(2, "10.66.0.10"), D(1, "10.66.0.3")], new HashSet<long> { 2, 1 }, ["198.51.100.0/24", "192.0.2.0/24"], ["10.66.0.9", "10.66.0.7"]);
        var b = VpnIsolation.Build([D(1, "10.66.0.3"), D(1, "10.66.0.2"), D(2, "10.66.0.10")], new HashSet<long> { 1, 2 }, ["192.0.2.0/24", "198.51.100.0/24"], ["10.66.0.7", "10.66.0.9"]);

        Assert.Equal(a, b);
        Assert.DoesNotContain("\r", a);
    }

    [Fact]
    public void Il_DNS_della_VPN_nella_rete_di_casa_resta_raggiungibile_per_tutti()
    {
        var rules = Rules(VpnIsolation.Build([D(1, "10.66.0.2")], new HashSet<long>(), Casa, [],
            dnsServers: ["192.0.2.53", "1.1.1.1", "10.66.0.1", "non-un-indirizzo"]));

        Assert.Contains("-A RDPM-ISOLA -d 192.0.2.53/32 -p udp --dport 53 -j ACCEPT", rules);
        Assert.Contains("-A RDPM-ISOLA -d 192.0.2.53/32 -p tcp --dport 53 -j ACCEPT", rules);
        Assert.True(Array.IndexOf(rules, "-A RDPM-ISOLA -d 192.0.2.53/32 -p tcp --dport 53 -j ACCEPT") < Array.IndexOf(rules, "-A RDPM-ISOLA -d 192.0.2.0/24 -j DROP"));
        // fuori dalla rete di casa non serve: Internet passa già, 10.66.0.1 è il server (INPUT)
        Assert.DoesNotContain(rules, r => r.Contains("1.1.1.1") || r.Contains("10.66.0.1/32"));
    }

    [Fact]
    public void Senza_rete_di_casa_conosciuta_niente_regole_per_la_casa()
    {
        var rules = Rules(VpnIsolation.Build([D(1, "10.66.0.2"), D(1, "10.66.0.3")], new HashSet<long> { 1 }, [], []));

        Assert.Equal("-A RDPM-ISOLA -o wg0 -j DROP", rules[^1]);
        Assert.DoesNotContain(rules, r => r.Contains("192.0.2."));
    }

    [Fact]
    public void Separazione_spenta_vuol_dire_catena_vuota()
    {
        var lines = Lines(VpnIsolation.Build([D(1, "10.66.0.2"), D(2, "10.66.0.3")], new HashSet<long>(), Casa, [], enabled: false));

        Assert.DoesNotContain(lines, l => l.StartsWith("-A ", StringComparison.Ordinal));
        Assert.Contains(":RDPM-ISOLA - [0:0]", lines);
        Assert.Equal("COMMIT", lines[^1]);
    }

    [Fact]
    public void L_interfaccia_e_quella_del_server()
    {
        var rules = Rules(VpnIsolation.Build([D(1, "10.66.0.2")], new HashSet<long>(), [], [], iface: "wg1"));

        Assert.Equal("-A RDPM-ISOLA -o wg1 -j DROP", rules[^1]);
    }

    [Theory]
    [InlineData("PostUp = iptables-legacy -A FORWARD -i %i -j ACCEPT; iptables-legacy -t nat -A POSTROUTING -s 10.66.0.0/24 -d 192.0.2.0/24 -o eth0 -j MASQUERADE", "192.0.2.0/24")]
    [InlineData("PostUp = iptables-legacy -t nat -A POSTROUTING -s 10.66.0.0/24 -d 192.0.2.0/24 -o eth0 -j MASQUERADE; iptables-legacy -t nat -A POSTROUTING -s 10.66.0.0/24 -o eth0 -j MASQUERADE", "192.0.2.0/24")]
    [InlineData("PostUp = iptables-legacy -A FORWARD -i %i -j ACCEPT", "")]
    [InlineData("PostUp = iptables-legacy -t nat -A POSTROUTING -s 10.66.0.0/24 -d __RETE_LAN__ -o eth0 -j MASQUERADE", "")]
    [InlineData("# PostUp = iptables-legacy -t nat -A POSTROUTING -s 10.66.0.0/24 -d 198.51.100.0/24 -o eth0 -j MASQUERADE", "")]
    public void La_rete_di_casa_si_legge_dal_NAT_di_wg0_conf(string postUp, string expected)
    {
        var conf = "[Interface]\nAddress = 10.66.0.1/24\nListenPort = 51820\n" + postUp + "\n\n[Peer]\nPublicKey = x\nAllowedIPs = 10.66.0.7/32\n";

        Assert.Equal(expected, string.Join(",", VpnIsolation.HomeNetworksFromConf(conf)));
    }

    [Theory]
    [InlineData("192.0.2.0/24", "192.0.2.0/24")]
    [InlineData(" 192.0.2.0/24 , 198.51.100.0/24 ", "192.0.2.0/24,198.51.100.0/24")]
    [InlineData("192.0.2.7/24", "192.0.2.0/24")]
    [InlineData("10.66.0.0/24", "")]
    [InlineData("0.0.0.0/0", "")]
    [InlineData("non-una-rete", "")]
    [InlineData("2001:db8::/32", "")]
    public void Le_reti_di_casa_si_controllano(string text, string expected) =>
        Assert.Equal(expected, string.Join(",", VpnIsolation.ParseNetworks(text)));

    // ---------- file e stato ----------

    [Fact]
    public void Il_file_delle_regole_si_scrive_in_un_colpo_solo()
    {
        var files = new VpnIsolationFiles(_run);

        var first = files.Write("*filter\n:RDPM-ISOLA - [0:0]\nCOMMIT\n");
        var second = files.Write("*filter\n:RDPM-ISOLA - [0:0]\n-A RDPM-ISOLA -o wg0 -j DROP\nCOMMIT\n");

        var path = Path.Combine(_run, VpnIsolationFiles.RulesFile);
        Assert.Equal("*filter\n:RDPM-ISOLA - [0:0]\n-A RDPM-ISOLA -o wg0 -j DROP\nCOMMIT\n", File.ReadAllText(path));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant(), second);
        Assert.NotEqual(first, second);
        Assert.Equal(new[] { VpnIsolationFiles.RulesFile }, Directory.GetFiles(_run).Select(f => Path.GetFileName(f)!).ToArray()); // nessun file temporaneo
        Assert.False(File.ReadAllBytes(path).AsSpan().StartsWith(Encoding.UTF8.Preamble));
    }

    private void Applied(string fields) => File.WriteAllText(Path.Combine(_run, VpnIsolationFiles.AppliedFile), fields);

    [Fact]
    public void Lo_stato_dice_se_le_regole_sono_applicate_e_se_sono_le_ultime()
    {
        var files = new VpnIsolationFiles(_run);
        var nothing = files.Status();
        Assert.False(nothing.Applied);
        Assert.StartsWith("separazione non applicata", nothing.Text);

        var fp = files.Write("*filter\n:RDPM-ISOLA - [0:0]\nCOMMIT\n");
        var waiting = files.Status();
        Assert.False(waiting.Applied);
        Assert.StartsWith("separazione non applicata", waiting.Text);
        Assert.Contains("contenitore wireguard", waiting.Text);

        Applied($"esito=ok\nimpronta={fp}\nora=2026-12-22T19:00:00Z\n");
        var ok = files.Status();
        Assert.True(ok.Applied);
        Assert.True(ok.Current);
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 19, 0, 0, TimeSpan.Zero), ok.AppliedUtc);
        Assert.Equal("separazione applicata", ok.Text);

        files.Write("*filter\n:RDPM-ISOLA - [0:0]\n-A RDPM-ISOLA -o wg0 -j DROP\nCOMMIT\n");
        var old = files.Status();
        Assert.True(old.Applied);
        Assert.False(old.Current);
        Assert.Contains("non l'ultima versione", old.Text);

        Applied("esito=errore\nimpronta=abc\nora=2026-12-22T19:05:00Z\nmessaggio=iptables-restore: line 3 failed\n");
        var error = files.Status();
        Assert.False(error.Applied);
        Assert.False(error.Current);
        Assert.Contains("iptables-restore: line 3 failed", error.Text);
    }

    // ---------- il server ----------

    private TestServer Server(FakeWireGuard wg, Action<SyncOptions>? more = null) =>
        new(o =>
        {
            o.VpnServerPublicKey = ServerKey;
            o.VpnEndpoint = "vpn.example.com:51820";
            o.WebKdfIterations = TestServer.KdfIterations;
            o.WebAdmins = "capo";
            o.VpnRunDir = _run;
            o.VpnHomeNetworks = "192.0.2.0/24";
            more?.Invoke(o);
        }, wireGuard: wg);

    private static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static async Task<string> UserAsync(TestServer s, string user)
    {
        await s.CreateAccountAsync(user, Pass);
        return await s.LoginAsync(user, Pass);
    }

    private static async Task<string> RegisterAsync(TestServer s, string token, string name)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/vpn/devices") { Content = JsonContent.Create(new { name, publicKey = NewKey() }) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var r = await s.Http.SendAsync(req);
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("address").GetString()!.Replace("/32", "");
    }

    private static async Task<HttpResponseMessage> SendAsync(TestServer s, string token, HttpMethod method, string path, object? body = null)
    {
        var req = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await s.Http.SendAsync(req);
    }

    private string[] WrittenRules() => Rules(File.ReadAllText(Path.Combine(_run, VpnIsolationFiles.RulesFile)));

    private static string Pair(string from, string to) => $"-A RDPM-ISOLA -s {from}/32 -d {to}/32 -j ACCEPT";

    private static string Home(string from) => $"-A RDPM-ISOLA -s {from}/32 -d 192.0.2.0/24 -j ACCEPT";

    private sealed record Web(HttpClient B, string Cookie, string Csrf);

    private static async Task<Web> WebLoginAsync(TestServer s, string user)
    {
        var b = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = s.Http.BaseAddress };
        var r = await b.PostAsync("/vpn/accesso", new FormUrlEncodedContent(new Dictionary<string, string> { ["utente"] = user, ["password"] = Pass }));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var w = new Web(b, r.Headers.GetValues("Set-Cookie").Single().Split(';')[0], "");
        return w with { Csrf = Regex.Match(await PageAsync(w), "name=csrf value=\"([0-9A-F]+)\"").Groups[1].Value };
    }

    private static async Task<string> PageAsync(Web w)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/vpn");
        req.Headers.Add("Cookie", w.Cookie);
        var r = await w.B.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await r.Content.ReadAsStringAsync();
    }

    private static async Task<HttpResponseMessage> PostAsync(Web w, string path, Dictionary<string, string> form)
    {
        form["csrf"] = w.Csrf;
        var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        req.Headers.Add("Cookie", w.Cookie);
        return await w.B.SendAsync(req);
    }

    private static async Task<long> IdOf(TestServer s, string token, string name)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/v1/vpn/overview");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var ov = await (await s.Http.SendAsync(req)).Content.ReadFromJsonAsync<JsonElement>();
        return long.Parse(ov.GetProperty("devices").EnumerateArray().Single(d => d.GetProperty("name").GetString() == name)
            .GetProperty("deviceId").GetString()!["dev-".Length..]);
    }

    private static async Task<JsonElement> HealthAsync(TestServer s) =>
        (await s.Http.GetFromJsonAsync<JsonElement>("/health")).GetProperty("isolation");

    [Fact]
    public async Task Le_regole_seguono_i_PC_aggiunti_eliminati_e_spostati()
    {
        var wg = new FakeWireGuard();
        wg.Manual.Add(new WgManualPeer(NewKey(), "10.66.0.77", "Stampante"));
        await using var s = Server(wg);
        var mario = await UserAsync(s, "mario");
        var luisa = await UserAsync(s, "luisa");
        var a = await RegisterAsync(s, mario, "A");
        var b = await RegisterAsync(s, mario, "B");
        var c = await RegisterAsync(s, luisa, "C");

        var rules = WrittenRules();
        Assert.Contains(Pair(a, b), rules);
        Assert.Contains(Pair(b, a), rules);
        Assert.DoesNotContain(rules, r => r.Contains($"{c}/32 -d 10.66.0.") || r.Contains($"-d {c}/32"));
        Assert.Contains("-A RDPM-ISOLA -d 10.66.0.77/32 -j ACCEPT", rules);
        // account nati dopo la 1.6: niente rete di casa
        Assert.DoesNotContain(rules, r => r.EndsWith("-d 192.0.2.0/24 -j ACCEPT", StringComparison.Ordinal));

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(s, mario, HttpMethod.Delete, "/v1/vpn/devices/B")).StatusCode);
        Assert.DoesNotContain(WrittenRules(), r => r.Contains($"{b}/32"));

        var moved = await SendAsync(s, luisa, HttpMethod.Post, "/v1/vpn/devices/A/sposta",
            new { fromUsername = "mario", fromSecret = TestServer.Secret("mario", Pass) });
        Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        rules = WrittenRules();
        Assert.Contains(Pair(a, c), rules);
        Assert.Contains(Pair(c, a), rules);
    }

    [Fact]
    public async Task Cambio_di_IP_e_IP_fisso_dalla_plancia_aggiornano_le_regole()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        await UserAsync(s, "capo");
        var mario = await UserAsync(s, "mario");
        var a = await RegisterAsync(s, mario, "A");
        var b = await RegisterAsync(s, mario, "B");
        var admin = await WebLoginAsync(s, "capo");

        var r = await PostAsync(admin, "/vpn/pc/modifica", new()
        {
            ["id"] = (await IdOf(s, mario, "A")).ToString(), ["nome"] = "A", ["indirizzo"] = "10.66.0.40", ["ipfisso"] = "1", ["account"] = "mario",
        });

        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var rules = WrittenRules();
        Assert.Contains(Pair("10.66.0.40", b), rules);
        Assert.Contains(Pair(b, "10.66.0.40"), rules);
        Assert.DoesNotContain(rules, x => x.Contains($"{a}/32"));
    }

    [Fact]
    public async Task Il_permesso_rete_di_casa_lo_cambia_solo_un_amministratore()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        await UserAsync(s, "capo");
        var mario = await UserAsync(s, "mario");
        await UserAsync(s, "luisa");
        var a = await RegisterAsync(s, mario, "A");
        var admin = await WebLoginAsync(s, "capo");
        Assert.Contains("Rete di casa", await PageAsync(admin));

        var on = await PostAsync(admin, "/vpn/account/retecasa", new() { ["utente"] = "mario", ["valore"] = "1" });
        Assert.Equal(HttpStatusCode.Redirect, on.StatusCode);
        Assert.Contains(Home(a), WrittenRules());
        Assert.Contains(s.Logs, l => l.Contains("rete di casa") && l.Contains("mario") && l.Contains("capo"));

        var user = await WebLoginAsync(s, "luisa");
        Assert.DoesNotContain("Rete di casa", await PageAsync(user));
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(user, "/vpn/account/retecasa", new() { ["utente"] = "luisa", ["valore"] = "1" })).StatusCode);

        var off = await PostAsync(admin, "/vpn/account/retecasa", new() { ["utente"] = "mario", ["valore"] = "0" });
        Assert.Equal(HttpStatusCode.Redirect, off.StatusCode);
        Assert.DoesNotContain(Home(a), WrittenRules());
        Assert.Equal(HttpStatusCode.NotFound,
            (await PostAsync(admin, "/vpn/account/retecasa", new() { ["utente"] = "nessuno", ["valore"] = "1" })).StatusCode);
    }

    [Fact]
    public async Task Health_dice_se_la_separazione_e_applicata_e_aggiornata()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        var mario = await UserAsync(s, "mario");
        await RegisterAsync(s, mario, "A");

        var before = await HealthAsync(s);
        Assert.False(before.GetProperty("applied").GetBoolean());
        Assert.StartsWith("separazione non applicata", before.GetProperty("text").GetString());

        // come fa il ciclo del contenitore wireguard: applica e scrive l'impronta del file
        var rules = File.ReadAllBytes(Path.Combine(_run, VpnIsolationFiles.RulesFile));
        Applied($"esito=ok\nimpronta={Convert.ToHexString(SHA256.HashData(rules)).ToLowerInvariant()}\nora=2026-12-22T19:00:00Z\n");
        var ok = await HealthAsync(s);
        Assert.True(ok.GetProperty("applied").GetBoolean());
        Assert.True(ok.GetProperty("current").GetBoolean());
        Assert.Equal("separazione applicata", ok.GetProperty("text").GetString());

        await RegisterAsync(s, mario, "B"); // regole nuove, non ancora applicate
        var stale = await HealthAsync(s);
        Assert.True(stale.GetProperty("applied").GetBoolean());
        Assert.False(stale.GetProperty("current").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await s.Http.GetAsync("/health")).StatusCode);
    }

    [Fact]
    public async Task Senza_cartella_condivisa_nessun_file_e_health_lo_dice()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg, o => o.VpnRunDir = "");
        var mario = await UserAsync(s, "mario");
        await RegisterAsync(s, mario, "A");

        Assert.Empty(Directory.GetFiles(_run));
        var health = await HealthAsync(s);
        Assert.False(health.GetProperty("applied").GetBoolean());
        Assert.StartsWith("separazione non applicata", health.GetProperty("text").GetString());
    }

    [Fact]
    public async Task Senza_RDPM_VPN_HOME_NET_la_rete_di_casa_viene_da_wg0_conf()
    {
        var conf = Path.Combine(_run, "wg0.conf");
        File.WriteAllText(conf, "[Interface]\nAddress = 10.66.0.1/24\nPostUp = iptables-legacy -A FORWARD -i %i -j ACCEPT; " +
            "iptables-legacy -t nat -A POSTROUTING -s 10.66.0.0/24 -d 198.51.100.0/24 -o eth0 -j MASQUERADE\n");
        var wg = new FakeWireGuard();
        await using var s = Server(wg, o => { o.VpnHomeNetworks = ""; o.VpnConfigPath = conf; });
        var mario = await UserAsync(s, "mario");
        await RegisterAsync(s, mario, "A");

        Assert.Equal("-A RDPM-ISOLA -d 198.51.100.0/24 -j DROP", WrittenRules()[^1]);
    }

    [Fact]
    public async Task Senza_rete_di_casa_conosciuta_health_lo_dice()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg, o => o.VpnHomeNetworks = "");
        var mario = await UserAsync(s, "mario");
        await RegisterAsync(s, mario, "A");
        var rules = File.ReadAllBytes(Path.Combine(_run, VpnIsolationFiles.RulesFile));
        Applied($"esito=ok\nimpronta={Convert.ToHexString(SHA256.HashData(rules)).ToLowerInvariant()}\nora=2026-12-22T19:00:00Z\n");

        var health = await HealthAsync(s);
        Assert.True(health.GetProperty("current").GetBoolean());
        Assert.Contains("rete di casa sconosciuta", health.GetProperty("text").GetString());
        Assert.Contains(s.Logs, l => l.Contains("rete di casa sconosciuta"));
    }

    [Fact]
    public async Task Separazione_spenta_scrive_la_catena_vuota()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg, o => o.VpnIsolation = false);
        var mario = await UserAsync(s, "mario");
        await RegisterAsync(s, mario, "A");
        await RegisterAsync(s, mario, "B");

        Assert.Empty(WrittenRules());
        Assert.StartsWith("separazione spenta", (await HealthAsync(s)).GetProperty("text").GetString());
    }

    [Fact]
    public async Task Le_regole_si_scrivono_anche_all_avvio()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        var path = Path.Combine(_run, VpnIsolationFiles.RulesFile);
        for (var i = 0; i < 100 && !File.Exists(path); i++)
            await Task.Delay(50);

        Assert.True(File.Exists(path));
        Assert.Equal(["-A RDPM-ISOLA -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT", "-A RDPM-ISOLA -o wg0 -j DROP",
            "-A RDPM-ISOLA -d 192.0.2.0/24 -j DROP"], WrittenRules());
    }

    // ---------- il permesso «rete di casa» nel database ----------

    [Fact]
    public void Gli_account_di_prima_della_1_6_hanno_la_rete_di_casa_quelli_nuovi_no()
    {
        var db = Path.Combine(_run, "vecchio.sqlite");
        using (var c = new SqliteConnection($"Data Source={db};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE accounts(
                  id INTEGER PRIMARY KEY AUTOINCREMENT,
                  username TEXT NOT NULL UNIQUE COLLATE NOCASE,
                  hash BLOB NOT NULL, salt BLOB NOT NULL, iterations INTEGER NOT NULL,
                  disabled INTEGER NOT NULL DEFAULT 0,
                  created_utc INTEGER NOT NULL);
                INSERT INTO accounts(username, hash, salt, iterations, created_utc) VALUES('vecchio', x'00', x'00', 1000, 0);
                INSERT INTO accounts(username, hash, salt, iterations, created_utc) VALUES('anziano', x'00', x'00', 1000, 0);
                """;
            cmd.ExecuteNonQuery();
        }

        var store = new Store(db, TimeProvider.System);
        Assert.True(store.CreateAccount("nuovo", TestServer.Secret("nuovo", Pass), 1000));

        Assert.Equal(["anziano", "vecchio"], store.HomeLanUsers().Order().ToArray());
        var ids = store.HomeLanAccountIds();
        Assert.Equal(2, ids.Count);
        Assert.DoesNotContain(store.FindAccount("nuovo")!.Id, ids);

        // la migrazione vale una volta sola: riaprendo, chi l'ha persa non la riprende e i nuovi restano senza
        Assert.True(store.SetHomeLan("vecchio", false));
        var again = new Store(db, TimeProvider.System);
        Assert.Equal(["anziano"], again.HomeLanUsers().ToArray());
        Assert.True(again.SetHomeLan("NUOVO", true));
        Assert.Contains("nuovo", again.HomeLanUsers());
        Assert.False(again.SetHomeLan("nessuno", true));
    }
}
