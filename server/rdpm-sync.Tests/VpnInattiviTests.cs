using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using RdpmSync;

namespace RdpmSync.Tests;

/// <summary>Scadenza dei PC senza contatto: il giro periodico del server, provato direttamente su VpnEndpoints.</summary>
public class VpnScadenzaTests
{
    internal const string ServerKey = "c2VydmVyLXB1YmxpYy1rZXktMzItYnl0ZXMtLi4uLi4=";

    internal static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    internal static async Task WaitFor(Func<bool> condition)
    {
        for (int i = 0; i < 250 && !condition(); i++)
            await Task.Delay(20);
        Assert.True(condition());
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "rdpm-scadenza-" + Guid.NewGuid().ToString("N"));
        public ManualTime Time { get; }
        public FakeWireGuard Wg { get; } = new();
        public Store Store { get; }
        public ConcurrentQueue<string> Logs { get; } = new();
        public VpnEndpoints Vpn { get; }

        public Fixture(int expiryDays = 30, bool timers = false)
        {
            Time = new ManualTime(timers);
            var options = new SyncOptions
            {
                DatabasePath = Path.Combine(_dir, "db.sqlite"),
                VpnEndpoint = "vpn.example.com:51820",
                VpnExpiryDays = expiryDays,
            };
            Store = new Store(options.DatabasePath, Time);
            Vpn = new VpnEndpoints(options, Store, Wg, ServerKey, new CaptureLoggerProvider(Logs).CreateLogger("prova"), Time);
        }

        public long Account(string user)
        {
            Store.CreateAccount(user, "segreto-di-prova-abbastanza-lungo", 1000);
            return Store.FindAccount(user)!.Id;
        }

        /// <summary>Un PC registrato adesso (senza ultimo contatto, come quelli di prima della colonna).</summary>
        public VpnDevice Pc(long account, string name, string address)
        {
            Store.InsertDevice(account, name, NewKey(), address);
            return Store.FindDevice(account, name)!;
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task Al_primo_avvio_della_1_4_il_conto_dei_pc_di_prima_riparte_da_adesso()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rdpm-scadenza-" + Guid.NewGuid().ToString("N"));
        var db = Path.Combine(dir, "db.sqlite");
        var time = new ManualTime();
        var options = new SyncOptions { DatabasePath = db, VpnEndpoint = "vpn.example.com:51820", VpnExpiryDays = 30 };
        var log = new CaptureLoggerProvider(new ConcurrentQueue<string>()).CreateLogger("prova");
        try
        {
            // Un database della 1.3 (senza fixed_ip): un PC visto 90 giorni fa e uno registrato 90 giorni fa e mai visto.
            var old = new Store(db, time);
            old.CreateAccount("mario", "segreto-di-prova-abbastanza-lungo", 1000);
            var account = old.FindAccount("mario")!.Id;
            old.InsertDevice(account, "Ufficio", NewKey(), "10.66.0.2");
            old.InsertDevice(account, "Mai visto", NewKey(), "10.66.0.3");
            using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString()))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = """
                    UPDATE vpn_devices SET created_utc = $t;
                    UPDATE vpn_devices SET last_seen_utc = $t WHERE name = 'Ufficio';
                    ALTER TABLE vpn_devices DROP COLUMN fixed_ip;
                    """;
                cmd.Parameters.AddWithValue("$t", time.GetUtcNow().AddDays(-90).ToUnixTimeSeconds());
                cmd.ExecuteNonQuery();
            }

            // La 1.4 aggiunge la colonna: il conto di tutti i PC riparte da adesso, e il primo giro non toglie nessuno.
            var start = time.GetUtcNow();
            var store = new Store(db, time);
            Assert.All(store.ListDevices(), d => Assert.Equal(start, d.LastSeenUtc));
            var vpn = new VpnEndpoints(options, store, new FakeWireGuard(), ServerKey, log, time);
            Assert.Equal(0, (await vpn.MaintenanceAsync()).Removed);
            Assert.Equal(2, store.ListDevices().Count);

            // Una volta sola: un riavvio dopo 20 giorni non fa ripartire di nuovo il conto.
            time.Advance(TimeSpan.FromDays(20));
            store = new Store(db, time);
            Assert.All(store.ListDevices(), d => Assert.Equal(start, d.LastSeenUtc));

            // Dopo 30 giorni senza contatto si tolgono.
            time.Advance(TimeSpan.FromDays(11));
            vpn = new VpnEndpoints(options, store, new FakeWireGuard(), ServerKey, log, time);
            Assert.Equal(2, (await vpn.MaintenanceAsync()).Removed);
            Assert.Empty(store.ListDevices());
        }
        finally
        {
            try { Directory.Delete(dir, true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task Un_pc_senza_contatto_da_piu_dei_giorni_impostati_si_toglie_e_libera_l_indirizzo()
    {
        using var fx = new Fixture();
        var mario = fx.Account("mario");
        var vecchio = fx.Pc(mario, "Vecchio", "10.66.0.2"); // senza last_seen_utc: conta la registrazione
        fx.Time.Advance(TimeSpan.FromDays(20));
        var nuovo = fx.Pc(mario, "Nuovo", "10.66.0.3");
        fx.Wg.Manual.Add(new WgManualPeer(NewKey(), "10.66.0.7", "Stampante"));
        fx.Wg.Reserved = ["10.66.0.7"];

        fx.Time.Advance(TimeSpan.FromDays(10)); // 30 giorni esatti: non ancora oltre la soglia
        Assert.Equal(0, (await fx.Vpn.MaintenanceAsync()).Removed);
        Assert.NotNull(fx.Store.GetDevice(vecchio.Id));

        fx.Time.Advance(TimeSpan.FromMinutes(5));
        var r = await fx.Vpn.MaintenanceAsync();
        Assert.True(r.HandshakesRead);
        Assert.Equal(1, r.Removed);
        Assert.Null(fx.Store.GetDevice(vecchio.Id));
        Assert.NotNull(fx.Store.GetDevice(nuovo.Id));
        Assert.Equal(nuovo.PublicKey, Assert.Single(fx.Wg.Peers).PublicKey);
        Assert.Contains(fx.Logs, l => l.StartsWith("VPN: tolto mario/Vecchio (10.66.0.2): nessun contatto dal 01/01/2026"));
        // l'indirizzo è di nuovo libero; il peer messo a mano non scade e non si tocca
        Assert.Equal("10.66.0.2", VpnEndpoints.NextFree(fx.Store.ListDevices().Select(d => d.Address).Concat(fx.Wg.ReservedAddresses())));
        Assert.Single(fx.Wg.Manual);
        Assert.DoesNotContain(fx.Logs, l => l.Contains("Stampante"));
    }

    [Fact]
    public async Task Con_ip_fisso_non_si_toglie_mai()
    {
        using var fx = new Fixture();
        var mario = fx.Account("mario");
        var pc = fx.Pc(mario, "Server", "10.66.0.2");
        Assert.True(fx.Store.UpdateDevice(pc.Id, mario, pc.Name, pc.Address, fixedIp: true));

        fx.Time.Advance(TimeSpan.FromDays(400));
        Assert.Equal(0, (await fx.Vpn.MaintenanceAsync()).Removed);
        Assert.True(fx.Store.GetDevice(pc.Id)!.FixedIp);
    }

    [Fact]
    public async Task Con_zero_giorni_non_si_toglie_niente()
    {
        using var fx = new Fixture(expiryDays: 0);
        var pc = fx.Pc(fx.Account("mario"), "PC", "10.66.0.2");
        fx.Time.Advance(TimeSpan.FromDays(3650));
        Assert.Equal(0, (await fx.Vpn.MaintenanceAsync()).Removed);
        Assert.NotNull(fx.Store.GetDevice(pc.Id));
    }

    [Fact]
    public async Task Se_gli_handshake_non_si_leggono_il_giro_non_toglie_niente()
    {
        using var fx = new Fixture();
        var pc = fx.Pc(fx.Account("mario"), "PC", "10.66.0.2");
        fx.Time.Advance(TimeSpan.FromDays(60));
        fx.Wg.HandshakesUnreadable = true;

        var r = await fx.Vpn.MaintenanceAsync();
        Assert.False(r.HandshakesRead);
        Assert.Equal(0, r.Removed);
        Assert.NotNull(fx.Store.GetDevice(pc.Id));
        Assert.Equal(0, fx.Wg.Applications);
        Assert.Contains(fx.Logs, l => l.Contains("handshake") && l.Contains("nessun PC"));

        // wg risponde di nuovo: al giro dopo si toglie
        fx.Wg.HandshakesUnreadable = false;
        Assert.Equal(1, (await fx.Vpn.MaintenanceAsync()).Removed);
        Assert.Null(fx.Store.GetDevice(pc.Id));
    }

    [Fact]
    public async Task L_handshake_si_salva_in_last_seen_e_tiene_vivo_il_pc_anche_dopo_il_riavvio_del_tunnel()
    {
        using var fx = new Fixture();
        var pc = fx.Pc(fx.Account("mario"), "PC", "10.66.0.2");
        fx.Time.Advance(TimeSpan.FromDays(20));
        var hs = fx.Time.GetUtcNow().AddMinutes(-2);
        fx.Wg.Handshakes[pc.PublicKey] = hs;

        var r = await fx.Vpn.MaintenanceAsync();
        Assert.Equal(1, r.Saved);
        Assert.Equal(hs, fx.Store.GetDevice(pc.Id)!.LastSeenUtc);

        // un handshake più vecchio non porta indietro l'ultimo contatto
        fx.Wg.Handshakes[pc.PublicKey] = hs.AddDays(-5);
        Assert.Equal(0, (await fx.Vpn.MaintenanceAsync()).Saved);
        Assert.Equal(hs, fx.Store.GetDevice(pc.Id)!.LastSeenUtc);

        // il tunnel riparte e perde gli handshake: vale quello salvato, non la registrazione di 45 giorni fa
        fx.Wg.Handshakes.Clear();
        fx.Time.Advance(TimeSpan.FromDays(25));
        Assert.Equal(0, (await fx.Vpn.MaintenanceAsync()).Removed);
        fx.Time.Advance(TimeSpan.FromDays(6));
        Assert.Equal(1, (await fx.Vpn.MaintenanceAsync()).Removed);
    }

    [Fact]
    public async Task Se_wireguard_non_risponde_nessun_pc_si_toglie_e_si_riprova_al_giro_dopo()
    {
        using var fx = new Fixture();
        var pc = fx.Pc(fx.Account("mario"), "PC", "10.66.0.2");
        fx.Time.Advance(TimeSpan.FromDays(31));
        fx.Wg.Fail = true;

        Assert.Equal(0, (await fx.Vpn.MaintenanceAsync()).Removed);
        Assert.NotNull(fx.Store.GetDevice(pc.Id));

        fx.Wg.Fail = false;
        Assert.Equal(1, (await fx.Vpn.MaintenanceAsync()).Removed);
        Assert.Null(fx.Store.GetDevice(pc.Id));
        Assert.Empty(fx.Wg.Peers);
    }

    [Fact]
    public async Task Il_valore_della_plancia_vale_piu_della_variabile()
    {
        using var fx = new Fixture(expiryDays: 30);
        Assert.Equal(30, fx.Vpn.ExpiryDays);
        fx.Vpn.SetExpiryDays(10);
        Assert.Equal(10, fx.Vpn.ExpiryDays);

        var pc = fx.Pc(fx.Account("mario"), "PC", "10.66.0.2");
        fx.Time.Advance(TimeSpan.FromDays(11));
        Assert.Equal(1, (await fx.Vpn.MaintenanceAsync()).Removed);
        Assert.Null(fx.Store.GetDevice(pc.Id));

        fx.Vpn.SetExpiryDays(0);
        Assert.Equal(0, fx.Vpn.ExpiryDays);
        fx.Vpn.SetExpiryDays(null); // di nuovo il valore della variabile
        Assert.Equal(30, fx.Vpn.ExpiryDays);
    }

    [Fact]
    public async Task Il_giro_parte_un_minuto_dopo_l_avvio_e_poi_ogni_cinque_minuti()
    {
        using var fx = new Fixture(timers: true);
        using var stop = new CancellationTokenSource();
        var loop = fx.Vpn.RunMaintenanceAsync(stop.Token);

        fx.Time.Advance(TimeSpan.FromSeconds(59));
        await Task.Delay(200);
        Assert.Equal(0, fx.Wg.HandshakeReads);
        fx.Time.Advance(TimeSpan.FromSeconds(1));
        await WaitFor(() => fx.Wg.HandshakeReads == 1);

        fx.Time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        await Task.Delay(200);
        Assert.Equal(1, fx.Wg.HandshakeReads);
        fx.Time.Advance(TimeSpan.FromSeconds(1));
        await WaitFor(() => fx.Wg.HandshakeReads == 2);

        fx.Time.Advance(TimeSpan.FromMinutes(5));
        await WaitFor(() => fx.Wg.HandshakeReads == 3);

        stop.Cancel();
        await loop; // si ferma senza eccezioni
    }

    [Fact]
    public async Task Il_server_avvia_da_solo_il_giro_e_toglie_i_pc_inattivi()
    {
        var wg = new FakeWireGuard();
        await using var s = new TestServer(o =>
        {
            o.VpnServerPublicKey = ServerKey;
            o.VpnEndpoint = "vpn.example.com:51820";
        }, wireGuard: wg, time: new ManualTime(timers: true));
        await s.CreateAccountAsync("mario", "frase segreta lunga");
        var token = await s.LoginAsync("mario", "frase segreta lunga");
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/vpn/devices") { Content = JsonContent.Create(new { name = "Ufficio", publicKey = NewKey() }) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Created, (await s.Http.SendAsync(req)).StatusCode);
        await WaitFor(() => wg.Peers.Count == 1);

        s.Time.Advance(TimeSpan.FromDays(31));
        await WaitFor(() => wg.Peers.Count == 0);
        await WaitFor(() => s.Logs.Any(l => l.StartsWith("VPN: tolto mario/Ufficio (10.66.0.2): nessun contatto dal")));
    }

    [Fact]
    public void La_soglia_si_legge_da_RDPM_SYNC_VPN_EXPIRY_DAYS()
    {
        Assert.Equal(30, new SyncOptions().VpnExpiryDays);
        try
        {
            foreach (var (value, expected) in new[] { ("7", 7), ("0", 0), ("3650", 3650), ("3651", 30), ("-1", 30), ("abc", 30) })
            {
                Environment.SetEnvironmentVariable("RDPM_SYNC_VPN_EXPIRY_DAYS", value);
                Assert.Equal(expected, SyncOptions.FromEnvironment().VpnExpiryDays);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("RDPM_SYNC_VPN_EXPIRY_DAYS", null);
        }
    }

    [Fact]
    public async Task Gli_handshake_illeggibili_danno_null_quelli_letti_un_elenco()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rdpm-wg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var conf = Path.Combine(dir, "wg0.conf");
            string Script(string name, string windows, string unix)
            {
                var path = Path.Combine(dir, name + (OperatingSystem.IsWindows() ? ".cmd" : ".sh"));
                File.WriteAllText(path, OperatingSystem.IsWindows() ? "@echo off\r\n" + windows + "\r\n" : "#!/bin/sh\n" + unix + "\n");
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                return path;
            }

            // wg assente
            var missing = new WgCliPeers(conf, "wg0", Path.Combine(dir, "wg-che-non-esiste"));
            Assert.Null(await missing.TryReadHandshakesAsync());
            Assert.Empty(await missing.HandshakesAsync());

            // wg che esce con un errore
            var failing = new WgCliPeers(conf, "wg0", Script("errore", "exit /b 1", "exit 1"));
            Assert.Null(await failing.TryReadHandshakesAsync());

            // wg che non risponde in tempo
            var slow = new WgCliPeers(conf, "wg0", Script("lento", "ping -n 30 127.0.0.1 >nul", "sleep 30"), TimeSpan.FromMilliseconds(500));
            Assert.Null(await slow.TryReadHandshakesAsync());

            // wg che risponde: 0 = mai, quindi nessun handshake per quella chiave
            var ok = new WgCliPeers(conf, "wg0", Script("ok", "echo AAAA 1767268800\r\necho BBBB 0", "printf 'AAAA\\t1767268800\\nBBBB\\t0\\n'"));
            var read = await ok.TryReadHandshakesAsync();
            Assert.NotNull(read);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1767268800), Assert.Single(read).Value);
            Assert.Equal("AAAA", read.Single().Key);
        }
        finally
        {
            try { Directory.Delete(dir, true); }
            catch (IOException) { }
        }
    }
}

/// <summary>
/// La plancia /vpn per i PC: modifica (nome, indirizzo, IP fisso, account), eliminazione, impostazione dei giorni; e i campi
/// nuovi dell'API (indirizzo chiesto alla registrazione, fixedIp ed expiresUtc nell'elenco).
/// </summary>
public class VpnPlanciaPcTests
{
    private const string Pass = "frase segreta lunga";
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static string NewKey() => VpnScadenzaTests.NewKey();

    private static TestServer Server(FakeWireGuard wg, Action<SyncOptions>? configure = null) =>
        new(o =>
        {
            o.VpnServerPublicKey = VpnScadenzaTests.ServerKey;
            o.VpnEndpoint = "vpn.example.com:51820";
            o.WebKdfIterations = TestServer.KdfIterations;
            o.WebAdmins = "capo";
            configure?.Invoke(o);
        }, wireGuard: wg);

    private static async Task<string> UserAsync(TestServer s, string user)
    {
        await s.CreateAccountAsync(user, Pass);
        return await s.LoginAsync(user, Pass);
    }

    private static Task<HttpResponseMessage> Register(TestServer s, string token, string name, string key, string? address = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/vpn/devices")
        {
            Content = address is null ? JsonContent.Create(new { name, publicKey = key }) : JsonContent.Create(new { name, publicKey = key, address }),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return s.Http.SendAsync(req);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r)
    {
        await r.Content.LoadIntoBufferAsync(); // si legge anche più volte
        return JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
    }

    private static async Task<string> Address(HttpResponseMessage r) => (await Json(r)).GetProperty("address").GetString()!;

    private static async Task<JsonElement[]> Overview(TestServer s, string token)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/v1/vpn/overview");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var r = await s.Http.SendAsync(req);
        r.EnsureSuccessStatusCode();
        return (await Json(r)).GetProperty("devices").EnumerateArray().ToArray();
    }

    private static async Task<JsonElement> Device(TestServer s, string token, string name) =>
        (await Overview(s, token)).Single(d => d.GetProperty("name").GetString() == name);

    private static async Task<long> IdOf(TestServer s, string token, string name, string? owner = null) =>
        long.Parse((await Overview(s, token))
            .Single(d => d.GetProperty("name").GetString() == name && (owner is null || d.GetProperty("owner").GetString() == owner))
            .GetProperty("deviceId").GetString()!["dev-".Length..]);

    private sealed record Web(HttpClient B, string Cookie, string Csrf);

    private static async Task<Web> WebLoginAsync(TestServer s, string user)
    {
        var b = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = s.Http.BaseAddress };
        var r = await b.PostAsync("/vpn/accesso", new FormUrlEncodedContent(new Dictionary<string, string> { ["utente"] = user, ["password"] = Pass }));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        var cookie = r.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        var w = new Web(b, cookie, "");
        var html = await RawPageAsync(w, "/vpn");
        return w with { Csrf = Regex.Match(html, "name=csrf value=\"([0-9A-F]+)\"").Groups[1].Value };
    }

    private static async Task<string> RawPageAsync(Web w, string path)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Add("Cookie", w.Cookie);
        var r = await w.B.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await r.Content.ReadAsStringAsync();
    }

    /// <summary>Il testo della pagina, con le entità HTML già sciolte (per cercare le frasi così come si leggono).</summary>
    private static async Task<string> PageAsync(Web w, string path = "/vpn") => WebUtility.HtmlDecode(await RawPageAsync(w, path));

    private static async Task<HttpResponseMessage> PostAsync(Web w, string path, Dictionary<string, string> form, string? csrf = null)
    {
        form["csrf"] = csrf ?? w.Csrf;
        var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        req.Headers.Add("Cookie", w.Cookie);
        return await w.B.SendAsync(req);
    }

    private static Dictionary<string, string> Edit(long id, string name, string address, bool fixedIp = false, string? account = null)
    {
        var f = new Dictionary<string, string> { ["id"] = id.ToString(), ["nome"] = name, ["indirizzo"] = address };
        if (fixedIp)
            f["ipfisso"] = "1";
        if (account is not null)
            f["account"] = account;
        return f;
    }

    private static async Task<string> TextOf(HttpResponseMessage r) => WebUtility.HtmlDecode(await r.Content.ReadAsStringAsync());

    // ---------- API: indirizzo chiesto alla registrazione ----------

    [Fact]
    public async Task Il_pc_che_torna_riprende_l_indirizzo_che_chiede_se_e_libero()
    {
        var wg = new FakeWireGuard { Reserved = ["10.66.0.7"] };
        await using var s = Server(wg);
        var t = await UserAsync(s, "mario");
        Assert.Equal("10.66.0.2/32", await Address(await Register(s, t, "A", NewKey())));
        // libero: si usa, con o senza /32
        var b = await Register(s, t, "B", NewKey(), "10.66.0.9");
        Assert.Equal(HttpStatusCode.Created, b.StatusCode);
        Assert.Equal("10.66.0.9/32", await Address(b));
        Assert.Equal("10.66.0.10/32", await Address(await Register(s, t, "C", NewKey(), "10.66.0.10/32")));
        // occupato da un altro PC: il primo libero
        Assert.Equal("10.66.0.3/32", await Address(await Register(s, t, "D", NewKey(), "10.66.0.9")));
        // occupato da un peer messo a mano in wg0.conf: il primo libero
        Assert.Equal("10.66.0.4/32", await Address(await Register(s, t, "E", NewKey(), "10.66.0.7")));
        // fuori rete o non valido: il primo libero, senza errore
        var expected = new[] { "10.66.0.5", "10.66.0.6", "10.66.0.8", "10.66.0.11", "10.66.0.12", "10.66.0.13" };
        var bad = new[] { "10.66.1.20", "10.66.0.1", "10.66.0.255", "ciao", "10.66.0.0", "" };
        for (int i = 0; i < bad.Length; i++)
        {
            var r = await Register(s, t, "F" + i, NewKey(), bad[i]);
            Assert.Equal(HttpStatusCode.Created, r.StatusCode);
            Assert.Equal(expected[i] + "/32", await Address(r));
        }
        Assert.Equal(11, wg.Peers.Count);
    }

    [Fact]
    public async Task L_indirizzo_chiesto_vale_solo_per_un_pc_nuovo()
    {
        await using var s = Server(new FakeWireGuard());
        var t = await UserAsync(s, "mario");
        var key = NewKey();
        Assert.Equal("10.66.0.2/32", await Address(await Register(s, t, "Casa", key)));

        // stessa chiave (riconferma): l'indirizzo resta quello del server
        var again = await Register(s, t, "Casa", key, "10.66.0.50");
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal("10.66.0.2/32", await Address(again));
        // stesso nome con chiave nuova senza indirizzo (PC reinstallato): stesso indirizzo di prima
        Assert.Equal("10.66.0.2/32", await Address(await Register(s, t, "Casa", NewKey())));
        // con l'indirizzo è un altro PC che torna: riga nuova, e l'indirizzo chiesto vale
        Assert.Equal("10.66.0.50/32", await Address(await Register(s, t, "Casa", NewKey(), "10.66.0.50")));
    }

    [Fact]
    public async Task La_chiave_di_un_peer_messo_a_mano_non_si_registra()
    {
        var wg = new FakeWireGuard();
        var manual = NewKey();
        wg.Manual.Add(new WgManualPeer(manual, "10.66.0.9", "Telefono"));
        await using var s = Server(wg);
        var t = await UserAsync(s, "mario");
        var key = NewKey();
        Assert.Equal(HttpStatusCode.Created, (await Register(s, t, "Casa", key)).StatusCode);
        var applied = wg.Applications;

        // prima registrazione, riconferma con indirizzo, o «PC reinstallato» sul nome di un PC che c'è già: sempre 409
        foreach (var (name, address) in new[] { ("Telefono", (string?)null), ("Telefono", "10.66.0.9"), ("Casa", null) })
        {
            var r = await Register(s, t, name, manual, address);
            Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
            var body = await Json(r);
            Assert.Equal("key_in_use", body.GetProperty("error").GetString());
            Assert.Equal("Questa chiave è di un PC messo a mano nel server.", body.GetProperty("message").GetString());
        }
        // non si è creato né cambiato niente
        Assert.Equal(applied, wg.Applications);
        Assert.Equal([key], wg.Peers.Select(p => p.PublicKey));
        // (il peer messo a mano «Telefono» non è di nessun account: dalla 1.6 non compare nell'elenco dell'app)
        Assert.Equal(new[] { "Casa" }, (await Overview(s, t)).Select(d => d.GetProperty("name").GetString()).Order());

        // wg0.conf che non si legge: 503 per una chiave nuova, la riconferma di un PC già registrato va avanti
        wg.ManualUnreadable = true;
        var down = await Register(s, t, "Studio", NewKey());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, down.StatusCode);
        Assert.Equal("vpn_unavailable", (await Json(down)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Register(s, t, "Casa", key, "10.66.0.2")).StatusCode);
        Assert.Single(wg.Peers);
    }

    [Fact]
    public async Task La_riconferma_non_ruba_la_chiave_a_un_altro_pc_con_lo_stesso_nome()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        var t = await UserAsync(s, "mario");
        string k1 = NewKey(), k2 = NewKey(), k3 = NewKey();
        Assert.Equal("10.66.0.2/32", await Address(await Register(s, t, "Ufficio", k1)));

        // un PC tolto per inattività torna col suo nome, che intanto è di un altro PC: riga nuova col primo nome libero
        var back = await Register(s, t, "Ufficio", k2, "10.66.0.7");
        Assert.Equal(HttpStatusCode.Created, back.StatusCode);
        Assert.Equal("Ufficio-2", (await Json(back)).GetProperty("name").GetString());
        Assert.Equal("10.66.0.7/32", await Address(back));
        // ognuno tiene la sua chiave, anche ai giri dopo: niente furti a vicenda
        for (int i = 0; i < 2; i++)
        {
            var one = await Register(s, t, "Ufficio", k1, "10.66.0.2");
            Assert.Equal(HttpStatusCode.OK, one.StatusCode);
            Assert.Equal("Ufficio", (await Json(one)).GetProperty("name").GetString());
            var two = await Register(s, t, "Ufficio", k2, "10.66.0.7");
            Assert.Equal(HttpStatusCode.OK, two.StatusCode);
            Assert.Equal("Ufficio-2", (await Json(two)).GetProperty("name").GetString());
            Assert.Equal("10.66.0.7/32", await Address(two));
        }
        Assert.Equal(new[] { k1, k2 }.Order(), wg.Peers.Select(p => p.PublicKey).Order());

        // il nome libero dopo: -3 (anche con le maiuscole diverse); nomi lunghi accorciati a 64 caratteri
        Assert.Equal("ufficio-3", (await Json(await Register(s, t, "ufficio", k3, "10.66.0.30"))).GetProperty("name").GetString());
        var longName = new string('L', 64);
        await Register(s, t, longName, NewKey());
        var shortened = (await Json(await Register(s, t, longName, NewKey(), "10.66.0.40"))).GetProperty("name").GetString()!;
        Assert.Equal(new string('L', 62) + "-2", shortened);

        // senza indirizzo (prima registrazione) resta il caso «PC reinstallato»: la chiave si sostituisce
        var reinstalled = NewKey();
        var r = await Register(s, t, "Ufficio", reinstalled);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("Ufficio", (await Json(r)).GetProperty("name").GetString());
        Assert.Equal("10.66.0.2/32", await Address(r));
        Assert.DoesNotContain(wg.Peers, p => p.PublicKey == k1);
    }

    // ---------- API: fixedIp ed expiresUtc nell'elenco ----------

    [Fact]
    public async Task L_elenco_dei_pc_dice_ip_fisso_e_quando_scade()
    {
        var wg = new FakeWireGuard();
        wg.Manual.Add(new WgManualPeer(NewKey(), "10.66.0.7", "Stampante"));
        await using var s = Server(wg);
        var t = await UserAsync(s, "mario");
        var key = NewKey();
        await Register(s, t, "Casa", key);

        var casa = await Device(s, t, "Casa");
        Assert.False(casa.GetProperty("fixedIp").GetBoolean());
        Assert.Equal(T0.AddDays(30), casa.GetProperty("expiresUtc").GetDateTimeOffset());
        // il peer messo a mano non è di nessun account: dalla 1.6 non compare nell'elenco dell'app
        Assert.DoesNotContain(await Overview(s, t), d => d.GetProperty("name").GetString() == "Stampante");

        // un handshake più recente sposta la scadenza
        s.Time.Advance(TimeSpan.FromDays(2));
        wg.Handshakes[key] = s.Time.GetUtcNow();
        Assert.Equal(T0.AddDays(32), (await Device(s, t, "Casa")).GetProperty("expiresUtc").GetDateTimeOffset());

        // IP fisso dalla plancia: non scade
        var w = await WebLoginAsync(s, "mario");
        var id = await IdOf(s, t, "Casa");
        Assert.Equal(HttpStatusCode.Redirect, (await PostAsync(w, "/vpn/pc/modifica", Edit(id, "Casa", "10.66.0.2", fixedIp: true))).StatusCode);
        casa = await Device(s, t, "Casa");
        Assert.True(casa.GetProperty("fixedIp").GetBoolean());
        Assert.Equal(JsonValueKind.Null, casa.GetProperty("expiresUtc").ValueKind);
    }

    // ---------- plancia: modifica ----------

    [Fact]
    public async Task Il_proprietario_cambia_nome_indirizzo_e_ip_fisso_dalla_plancia()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        var t = await UserAsync(s, "mario");
        var key = NewKey();
        await Register(s, t, "Ufficio", key);
        await Register(s, t, "Casa", NewKey());
        // un file in attesa per Ufficio: segue il nome nuovo
        var up = new HttpRequestMessage(HttpMethod.Post, "/v1/vpn/files?to=Ufficio&name=nota.txt") { Content = new ByteArrayContent([1, 2, 3]) };
        up.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t);
        up.Headers.Add(VpnEndpoints.DeviceHeader, "Casa");
        Assert.Equal(HttpStatusCode.Created, (await s.Http.SendAsync(up)).StatusCode);

        var w = await WebLoginAsync(s, "mario");
        var page = await PageAsync(w);
        Assert.Contains("/vpn/pc/modifica", page);
        Assert.Contains("/vpn/pc/elimina", page);
        Assert.Contains("Si toglie dalla rete il 31/01/2026", page);
        Assert.DoesNotContain("Account:", page); // l'account lo vedono solo gli amministratori
        Assert.DoesNotContain("name=account", page);

        var id = await IdOf(s, t, "Ufficio");
        var r = await PostAsync(w, "/vpn/pc/modifica", Edit(id, " Studio ", "10.66.0.20", fixedIp: true));
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal("/vpn?esito=indirizzo", r.Headers.Location!.OriginalString);
        page = await PageAsync(w, r.Headers.Location.OriginalString);
        Assert.Contains("Il PC prende l'indirizzo nuovo alla prossima riconferma (entro 15 minuti) o al riavvio della VPN", page);
        Assert.Contains("<span class=tag>IP fisso</span>", page);

        var studio = await Device(s, t, "Studio");
        Assert.Equal("10.66.0.20", studio.GetProperty("address").GetString());
        Assert.True(studio.GetProperty("fixedIp").GetBoolean());
        var peer = wg.Peers.Single(p => p.PublicKey == key);
        Assert.Equal("10.66.0.20/32", peer.Address);
        Assert.EndsWith("-Studio", peer.Label);
        Assert.Contains(s.Logs, l => l.Contains("modificato") && l.Contains("Studio"));

        var files = new HttpRequestMessage(HttpMethod.Get, "/v1/vpn/files");
        files.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t);
        files.Headers.Add(VpnEndpoints.DeviceHeader, "Studio");
        var list = await Json(await s.Http.SendAsync(files));
        Assert.Equal("nota.txt", Assert.Single(list.GetProperty("files").EnumerateArray().ToArray()).GetProperty("name").GetString());

        // la riconferma del PC (nome vecchio, stessa chiave, indirizzo vecchio) riceve il nome e l'indirizzo nuovi
        var again = await Register(s, t, "Ufficio", key, "10.66.0.2");
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var profile = await Json(again);
        Assert.Equal("Studio", profile.GetProperty("name").GetString());
        Assert.Equal("10.66.0.20/32", profile.GetProperty("address").GetString());

        // solo il nome: nessun avviso sull'indirizzo
        var r2 = await PostAsync(w, "/vpn/pc/modifica", Edit(id, "Studio 2", "10.66.0.20", fixedIp: true));
        Assert.Equal("/vpn?esito=modificato", r2.Headers.Location!.OriginalString);
        Assert.Contains("Modifiche salvate", await PageAsync(w, "/vpn?esito=modificato"));
        // togliere l'IP fisso: torna a scadere
        await PostAsync(w, "/vpn/pc/modifica", Edit(id, "Studio 2", "10.66.0.20"));
        Assert.False((await Device(s, t, "Studio 2")).GetProperty("fixedIp").GetBoolean());
    }

    [Fact]
    public async Task Chi_non_e_amministratore_modifica_ed_elimina_solo_i_suoi_pc()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        var mario = await UserAsync(s, "mario");
        var luisa = await UserAsync(s, "luisa");
        await Register(s, mario, "PC", NewKey());
        await Register(s, luisa, "Suo", NewKey());
        long marioPc = await IdOf(s, mario, "PC"), luisaPc = await IdOf(s, luisa, "Suo");

        var w = await WebLoginAsync(s, "luisa");
        var raw = await RawPageAsync(w, "/vpn");
        Assert.Contains($"name=id value=\"{luisaPc}\"", raw);
        Assert.DoesNotContain($"name=id value=\"{marioPc}\"", raw);

        // i PC degli altri sono «inesistenti», come quelli che non ci sono: lo stesso 404, lo stesso messaggio
        var edit = await PostAsync(w, "/vpn/pc/modifica", Edit(marioPc, "Rubato", "10.66.0.40"));
        Assert.Equal(HttpStatusCode.NotFound, edit.StatusCode);
        Assert.Contains("PC non trovato.", await TextOf(edit));
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(w, "/vpn/pc/elimina", new() { ["id"] = marioPc.ToString() })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(w, "/vpn/revoca", new() { ["id"] = marioPc.ToString() })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(w, "/vpn/pc/elimina", new() { ["id"] = "999" })).StatusCode);
        // e non può passare un suo PC a un altro account
        var move = await PostAsync(w, "/vpn/pc/modifica", Edit(luisaPc, "Suo", "10.66.0.3", account: "mario"));
        Assert.Equal(HttpStatusCode.Forbidden, move.StatusCode);
        Assert.Contains("Solo gli amministratori", await TextOf(move));

        Assert.Equal("10.66.0.2", (await Device(s, mario, "PC")).GetProperty("address").GetString());
        Assert.Equal("luisa", (await Device(s, luisa, "Suo")).GetProperty("owner").GetString());
        Assert.Equal(2, wg.Peers.Count);
    }

    [Fact]
    public async Task L_amministratore_passa_un_pc_a_un_altro_account_se_li_il_nome_e_libero()
    {
        var wg = new FakeWireGuard();
        wg.Manual.Add(new WgManualPeer(NewKey(), "10.66.0.7", "Stampante"));
        await using var s = Server(wg);
        var mario = await UserAsync(s, "mario");
        var luisa = await UserAsync(s, "luisa");
        await UserAsync(s, "capo");
        var key = NewKey();
        await Register(s, mario, "PC", key);
        await Register(s, luisa, "PC", NewKey());
        var id = await IdOf(s, mario, "PC", owner: "mario");

        var w = await WebLoginAsync(s, "capo");
        var page = await PageAsync(w);
        Assert.Contains("Account: mario", page);
        Assert.Contains("<select name=account", page);
        Assert.Contains("<option selected>mario</option>", page);
        Assert.Contains("messo a mano in wg0.conf: si modifica solo lì", page);
        Assert.Contains("Togli i PC senza contatto da", page);

        var taken = await PostAsync(w, "/vpn/pc/modifica", Edit(id, "pc", "10.66.0.2", account: "luisa"));
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.Contains("C'è già un PC con questo nome nell'account luisa", await TextOf(taken));
        var nobody = await PostAsync(w, "/vpn/pc/modifica", Edit(id, "PC", "10.66.0.2", account: "nessuno"));
        Assert.Equal(HttpStatusCode.NotFound, nobody.StatusCode);
        Assert.Contains("Account non trovato", await TextOf(nobody));
        // non si è spostato niente: ognuno ha ancora il suo PC
        Assert.Equal("mario", Assert.Single(await Overview(s, mario)).GetProperty("owner").GetString());
        Assert.Equal("luisa", Assert.Single(await Overview(s, luisa)).GetProperty("owner").GetString());

        var ok = await PostAsync(w, "/vpn/pc/modifica", Edit(id, "PC di Mario", "10.66.0.2", account: "luisa"));
        Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
        var moved = await Device(s, luisa, "PC di Mario");
        Assert.Equal("luisa", moved.GetProperty("owner").GetString());
        Assert.Empty(await Overview(s, mario)); // nell'elenco di mario non c'è più
        Assert.Equal("10.66.0.2", moved.GetProperty("address").GetString());
        var devices = new HttpRequestMessage(HttpMethod.Get, "/v1/vpn/devices");
        devices.Headers.Authorization = new AuthenticationHeaderValue("Bearer", mario);
        Assert.Equal(0, (await Json(await s.Http.SendAsync(devices))).GetArrayLength());
        Assert.EndsWith("-PC di Mario", wg.Peers.Single(p => p.PublicKey == key).Label);
        // il PC che si riconferma col token di mario ora è di un altro account
        var back = await Register(s, mario, "PC", key);
        Assert.Equal(HttpStatusCode.Conflict, back.StatusCode);
        Assert.Equal("key_in_use", (await Json(back)).GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("a/b", "10.66.0.2", 400, "Nome non valido")]
    [InlineData("", "10.66.0.2", 400, "Nome non valido")]
    [InlineData("b", "10.66.0.2", 409, "C'è già un PC con questo nome nel tuo account")]
    [InlineData("A", "10.66.0.3", 409, "Indirizzo non disponibile")] // chi non è amministratore non sa chi lo usa
    [InlineData("A", "10.66.0.7", 409, "Indirizzo non disponibile")]
    [InlineData("A", "10.66.1.3", 400, "Indirizzo non valido")]
    [InlineData("A", "10.66.0.1", 400, "Indirizzo non valido")]
    [InlineData("A", "10.66.0.255", 400, "Indirizzo non valido")]
    [InlineData("A", "", 400, "Indirizzo non valido")]
    public async Task Errori_della_modifica_tornano_alla_plancia_con_un_messaggio_e_niente_cambia(string name, string address, int status, string message)
    {
        var wg = new FakeWireGuard { Reserved = ["10.66.0.7"] };
        await using var s = Server(wg);
        var t = await UserAsync(s, "mario");
        await Register(s, t, "A", NewKey());
        await Register(s, t, "B", NewKey());
        var applied = wg.Applications;
        var w = await WebLoginAsync(s, "mario");

        var r = await PostAsync(w, "/vpn/pc/modifica", Edit(await IdOf(s, t, "A"), name, address, fixedIp: true));
        Assert.Equal(status, (int)r.StatusCode);
        var text = await TextOf(r);
        Assert.Contains(message, text);
        Assert.Contains("<h2>Dispositivi", text); // si resta sulla plancia

        var a = await Device(s, t, "A");
        Assert.Equal("10.66.0.2", a.GetProperty("address").GetString());
        Assert.False(a.GetProperty("fixedIp").GetBoolean());
        Assert.Equal(applied, wg.Applications);
    }

    [Theory]
    [InlineData("10.66.0.3", "L'indirizzo 10.66.0.3 è già usato da un altro PC")]
    [InlineData("10.66.0.7", "L'indirizzo 10.66.0.7 è già usato da un peer messo a mano in wg0.conf")]
    public async Task L_amministratore_sa_perche_un_indirizzo_non_va(string address, string message)
    {
        var wg = new FakeWireGuard { Reserved = ["10.66.0.7"] };
        await using var s = Server(wg);
        await UserAsync(s, "capo");
        var t = await UserAsync(s, "mario");
        await Register(s, t, "A", NewKey());
        await Register(s, t, "B", NewKey());
        var w = await WebLoginAsync(s, "capo");

        var r = await PostAsync(w, "/vpn/pc/modifica", Edit(await IdOf(s, t, "A"), "A", address));

        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains(message, await TextOf(r));
    }

    [Fact]
    public async Task Modifica_con_token_sbagliato_o_di_un_pc_che_non_c_e()
    {
        await using var s = Server(new FakeWireGuard());
        var t = await UserAsync(s, "mario");
        await Register(s, t, "A", NewKey());
        var w = await WebLoginAsync(s, "mario");
        var id = await IdOf(s, t, "A");

        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(w, "/vpn/pc/modifica", Edit(id, "Z", "10.66.0.9"), csrf: "ABCD")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(w, "/vpn/pc/elimina", new() { ["id"] = id.ToString() }, csrf: "ABCD")).StatusCode);
        var missing = await PostAsync(w, "/vpn/pc/modifica", Edit(999, "Z", "10.66.0.9"));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("PC non trovato", await TextOf(missing));
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(w, "/vpn/pc/elimina", new() { ["id"] = "999" })).StatusCode);
        Assert.Equal("10.66.0.2", (await Device(s, t, "A")).GetProperty("address").GetString());

        // senza accesso: alla pagina di accesso
        var anon = await w.B.PostAsync("/vpn/pc/modifica", new FormUrlEncodedContent(Edit(id, "Z", "10.66.0.9")));
        Assert.Equal(HttpStatusCode.Redirect, anon.StatusCode);
        Assert.Equal("/vpn/accesso", anon.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Se_wireguard_non_risponde_la_modifica_non_resta_nel_database()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        var t = await UserAsync(s, "mario");
        var key = NewKey();
        await Register(s, t, "A", key);
        await Register(s, t, "B", NewKey());
        var up = new HttpRequestMessage(HttpMethod.Post, "/v1/vpn/files?to=A&name=nota.txt") { Content = new ByteArrayContent([1]) };
        up.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t);
        up.Headers.Add(VpnEndpoints.DeviceHeader, "B");
        Assert.Equal(HttpStatusCode.Created, (await s.Http.SendAsync(up)).StatusCode);
        var w = await WebLoginAsync(s, "mario");
        var id = await IdOf(s, t, "A");

        wg.Fail = true;
        var r = await PostAsync(w, "/vpn/pc/modifica", Edit(id, "Z", "10.66.0.9", fixedIp: true));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.Contains("WireGuard non risponde", await TextOf(r));
        wg.Fail = false;

        var a = await Device(s, t, "A");
        Assert.Equal("10.66.0.2", a.GetProperty("address").GetString());
        Assert.False(a.GetProperty("fixedIp").GetBoolean());
        Assert.Equal("10.66.0.2/32", wg.Peers.Single(p => p.PublicKey == key).Address);
        // il file in attesa resta per il nome di prima
        var files = new HttpRequestMessage(HttpMethod.Get, "/v1/vpn/files");
        files.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t);
        files.Headers.Add(VpnEndpoints.DeviceHeader, "A");
        Assert.Single((await Json(await s.Http.SendAsync(files))).GetProperty("files").EnumerateArray());
    }

    // ---------- plancia: eliminazione ----------

    [Fact]
    public async Task Il_proprietario_e_l_amministratore_eliminano_un_pc()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        var mario = await UserAsync(s, "mario");
        var luisa = await UserAsync(s, "luisa");
        await UserAsync(s, "capo");
        await Register(s, mario, "A", NewKey());
        await Register(s, luisa, "C", NewKey());

        var w = await WebLoginAsync(s, "mario");
        Assert.Contains("Se il PC è ancora acceso e collegato all", await PageAsync(w)); // nella conferma
        var r = await PostAsync(w, "/vpn/pc/elimina", new() { ["id"] = (await IdOf(s, mario, "A")).ToString() });
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Equal("/vpn?esito=eliminato", r.Headers.Location!.OriginalString);
        Assert.Contains("PC eliminato. Se il PC è ancora acceso e collegato all'account, si registrerà di nuovo da solo.",
            await PageAsync(w, r.Headers.Location.OriginalString));
        Assert.DoesNotContain(await Overview(s, mario), d => d.GetProperty("name").GetString() == "A");
        Assert.Contains(s.Logs, l => l.Contains("eliminato") && l.Contains("mario/A"));

        var admin = await WebLoginAsync(s, "capo");
        Assert.Equal(HttpStatusCode.Redirect, (await PostAsync(admin, "/vpn/pc/elimina", new() { ["id"] = (await IdOf(s, luisa, "C")).ToString() })).StatusCode);
        Assert.Empty(await Overview(s, mario));
        Assert.Empty(await Overview(s, luisa));
        Assert.Empty(wg.Peers);
    }

    [Fact]
    public async Task La_vecchia_rotta_revoca_fa_la_stessa_cosa()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        var mario = await UserAsync(s, "mario");
        await Register(s, mario, "A", NewKey());
        var w = await WebLoginAsync(s, "mario");
        var r = await PostAsync(w, "/vpn/revoca", new() { ["id"] = (await IdOf(s, mario, "A")).ToString() });
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.Empty(await Overview(s, mario));
        Assert.Empty(wg.Peers);
    }

    [Fact]
    public async Task Se_wireguard_non_risponde_l_eliminazione_non_toglie_niente()
    {
        var wg = new FakeWireGuard();
        await using var s = Server(wg);
        var mario = await UserAsync(s, "mario");
        await Register(s, mario, "A", NewKey());
        var w = await WebLoginAsync(s, "mario");

        wg.Fail = true;
        var r = await PostAsync(w, "/vpn/pc/elimina", new() { ["id"] = (await IdOf(s, mario, "A")).ToString() });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.Contains("WireGuard non risponde", await TextOf(r));
        wg.Fail = false;
        Assert.Single(await Overview(s, mario));
        Assert.Single(wg.Peers);
    }

    // ---------- plancia: impostazioni ----------

    [Fact]
    public async Task I_giorni_li_imposta_solo_un_amministratore_e_valgono_piu_della_variabile()
    {
        await using var s = Server(new FakeWireGuard(), o => o.VpnExpiryDays = 30);
        var mario = await UserAsync(s, "mario");
        await UserAsync(s, "capo");
        await Register(s, mario, "PC", NewKey());
        DateTimeOffset? Expires(JsonElement d) =>
            d.GetProperty("expiresUtc").ValueKind == JsonValueKind.Null ? null : d.GetProperty("expiresUtc").GetDateTimeOffset();

        var user = await WebLoginAsync(s, "mario");
        var userPage = await PageAsync(user);
        Assert.DoesNotContain("/vpn/impostazioni", userPage);
        Assert.Contains("I PC senza contatto da 30 giorni si tolgono dalla rete da soli", userPage);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(user, "/vpn/impostazioni", new() { ["giorni"] = "5" })).StatusCode);

        var admin = await WebLoginAsync(s, "capo");
        var adminPage = await PageAsync(admin);
        Assert.Contains("Togli i PC senza contatto da N giorni (0 = mai)", adminPage);
        Assert.Contains("name=giorni type=number min=0 max=3650 value=\"30\"", adminPage);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(admin, "/vpn/impostazioni", new() { ["giorni"] = "5" }, csrf: "ABCD")).StatusCode);
        foreach (var bad in new[] { "abc", "3651", "-1", "1.5" })
        {
            var r = await PostAsync(admin, "/vpn/impostazioni", new() { ["giorni"] = bad });
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Contains("da 0 a 3650", await TextOf(r));
        }
        Assert.Equal(T0.AddDays(30), Expires(await Device(s, mario, "PC")));

        var ok = await PostAsync(admin, "/vpn/impostazioni", new() { ["giorni"] = "10" });
        Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
        Assert.Equal("/vpn?esito=impostazioni", ok.Headers.Location!.OriginalString);
        Assert.Equal(T0.AddDays(10), Expires(await Device(s, mario, "PC")));
        Assert.Contains("value=\"10\"", await PageAsync(admin));
        Assert.Contains(s.Logs, l => l.Contains("10 giorni") && l.Contains("capo"));

        await PostAsync(admin, "/vpn/impostazioni", new() { ["giorni"] = "0" });
        Assert.Null(Expires(await Device(s, mario, "PC")));
        Assert.Contains("Nessun PC viene tolto dalla rete per inattività", await PageAsync(user));
        Assert.DoesNotContain("Si toglie dalla rete il", await PageAsync(user));

        // vuoto: di nuovo il valore della variabile
        await PostAsync(admin, "/vpn/impostazioni", new() { ["giorni"] = "" });
        Assert.Equal(T0.AddDays(30), Expires(await Device(s, mario, "PC")));
    }
}
