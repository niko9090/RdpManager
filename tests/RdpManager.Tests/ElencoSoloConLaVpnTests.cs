using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using RdpManager.Core;

namespace RdpManager.Tests;

/// <summary>
/// L'elenco dei PC solo con la VPN accesa (client per rdpm-sync 1.6.0): si legge sempre e solo dall'indirizzo interno del
/// server, con lo stesso token; se non risponde niente elenco, e mai dall'indirizzo pubblico. Contro il server vero in
/// memoria: se una richiesta arriva «dalla VPN» lo decide la prova (<see cref="_inside"/>).
/// </summary>
public sealed class ElencoSoloConLaVpnTests : IAsyncLifetime
{
    private const int Iterations = 1000;
    private const string AdminKey = "chiave-amministrazione-di-prova";
    private const string Password = "frase segreta lunga";

    /// <summary>Qui non ascolta nessuno: come l'indirizzo interno con la VPN spenta.</summary>
    private const string Closed = "http://127.0.0.1:1";

    private sealed class FakeWg : RdpmSync.IWireGuardPeers
    {
        public IReadOnlyCollection<string> ReservedAddresses() => [];
        public Task ApplyAsync(IReadOnlyCollection<RdpmSync.WgPeer> desired, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeAccess : ISyncDocumentAccess
    {
        public ConnectionsDocument Doc { get; } = new();
        public ConnectionsDocument Snapshot() => SyncMerge.Snapshot(Doc);
        public bool Apply(Func<ConnectionsDocument, bool> change) => change(Doc);
    }

    private sealed class FakeBrowser : IUrlOpener
    {
        public List<string> Urls { get; } = [];

        public bool OpenUrl(string url)
        {
            Urls.Add(url);
            return true;
        }
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rdpm-elenco-vpn-" + Guid.NewGuid().ToString("N"));
    private WebApplication _app = null!;
    private string _url = "";
    private readonly List<SyncService> _services = [];
    private readonly List<string> _log = [];

    /// <summary>Vero: il server vede le richieste arrivare da un PC nella VPN (10.66.0.20); falso: da 127.0.0.1, cioè da fuori.</summary>
    private volatile bool _inside;

    private int _overviews, _accountDevices, _links, _logins;

    /// <summary>Vero: l'elenco risponde 401, come un token rifiutato (o un falso server su 10.66.0.1).</summary>
    private volatile bool _overview401;

    public Task InitializeAsync()
    {
        var options = new RdpmSync.SyncOptions
        {
            DatabasePath = Path.Combine(_dir, "db.sqlite"),
            AdminKey = AdminKey,
            ServerHashIterations = 1000,
            WebKdfIterations = 1000,
            VpnServerPublicKey = WireGuardKeys.Generate().PublicKey,
            VpnEndpoint = "vpn.example.com:51820",
            VpnLanEndpoint = "192.0.2.10:51820",
            VpnRelayStartupCheck = false,
            ConnectionAddress = ctx => _inside ? IPAddress.Parse("10.66.0.20") : ctx.Connection.RemoteIpAddress,
        };
        _app = RdpmSync.SyncApp.Build(options, null, "http://127.0.0.1:0", new FakeWg());
        _app.Use(async (HttpContext ctx, RequestDelegate next) =>
        {
            if (ctx.Request.Path.Equals("/v1/vpn/overview", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _overviews);
                if (_overview401)
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
            }
            if (ctx.Request.Path.Equals("/v1/login", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref _logins);
            if (HttpMethods.IsGet(ctx.Request.Method) && ctx.Request.Path.Equals("/v1/vpn/devices", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref _accountDevices);
            if (ctx.Request.Path.Equals("/v1/web/link", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref _links);
            await next(ctx);
        });
        _app.Start();
        _url = _app.Urls.First();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var s in _services)
            s.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        SqliteConnection.ClearAllPools();
        // il server appena chiuso può tenere aperto il database ancora un momento: si riprova, senza lasciare avanzi
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(_dir, true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (IOException) when (attempt < 50)
            {
                await Task.Delay(100);
                SqliteConnection.ClearAllPools();
            }
            catch (IOException)
            {
                return;
            }
        }
    }

    /// <summary>Un PC con l'accesso fatto e il PC «Ufficio» (10.66.0.2) registrato nella VPN dell'account.</summary>
    /// <param name="vpn">
    /// Vero: la scheda «marshmelloVPN» di questo PC ha 10.66.0.20 (tunnel su) e l'indirizzo interno si chiama senza legare il
    /// socket, perché sul PC delle prove 10.66.0.20 non c'è. Falso: solo la scheda della LAN (tunnel giù).
    /// </param>
    /// <param name="nics">Le schede di questo PC, al posto di quelle scelte da <paramref name="vpn"/>.</param>
    private async Task<SyncService> SignedInAsync(string insideUrl, bool vpn = true, LocalNic[]? nics = null)
    {
        using (var http = new HttpClient { BaseAddress = new Uri(_url) })
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/v1/admin/accounts")
            {
                Content = System.Net.Http.Json.JsonContent.Create(new { username = "mario", password = SyncCrypto.Derive("mario", Password, Iterations).AuthSecret }),
            };
            req.Headers.Add("X-Admin-Key", AdminKey);
            (await http.SendAsync(req)).EnsureSuccessStatusCode();
        }
        var s = new SyncService(Path.Combine(_dir, "pc-" + Guid.NewGuid().ToString("N"), "sync.json"), Iterations)
        {
            VpnInsideUrl = insideUrl,
            VpnListLog = line => { lock (_log) _log.Add(line); },
            VpnAddresses = () => VpnThisDevice.VpnAddresses(nics ?? (vpn ? [Lan, new("marshmelloVPN", "WireGuard Tunnel", null, ["10.66.0.20"])] : [Lan])),
            InsideHandler = _ => new SocketsHttpHandler { UseProxy = false },
            ProfileVpnAddress = () => null,
        };
        _services.Add(s);
        await s.SignInAsync(_url, "mario", Password);
        var grant = await s.RequestVpnAsync("Ufficio", WireGuardKeys.Generate().PublicKey, null, null);
        Assert.Equal("10.66.0.2/32", grant.Address);
        return s;
    }

    /// <summary>La scheda della rete locale di questo PC.</summary>
    private static readonly LocalNic Lan = new("Ethernet", "Intel(R) Ethernet Connection", null, ["192.0.2.33"]);

    private string[] Log()
    {
        lock (_log)
            return [.. _log];
    }

    [Fact]
    public async Task Con_la_VPN_accesa_l_elenco_arriva_dall_indirizzo_interno()
    {
        _inside = true;
        var sync = await SignedInAsync(_url);

        var devices = await sync.GetVpnDevicesAsync();

        Assert.Equal("Ufficio", Assert.Single(devices).Name);
        Assert.Equal("192.0.2.10:51820", sync.VpnServerLanEndpoint);
        Assert.Equal(1, _overviews);
        Assert.Empty(Log());
    }

    [Fact]
    public async Task Senza_scheda_nella_VPN_l_indirizzo_interno_non_riceve_nessuna_richiesta()
    {
        _inside = true; // anche se rispondesse: il token non deve partire
        var sync = await SignedInAsync(_url, vpn: false);
        var browser = new FakeBrowser();

        var ex = await Assert.ThrowsAsync<VpnListNeedsVpnException>(() => sync.GetVpnDevicesAsync());
        var admin = await sync.OpenVpnWebAdminAsync(browser);

        Assert.Equal(VpnListProblem.NoVpn, ex.Problem);
        Assert.Equal("L'elenco dei PC si vede solo con la VPN accesa.", ex.Message);
        Assert.Equal(0, _overviews);
        Assert.False(sync.VpnUp);
        Assert.Equal(VpnWebAdminOutcome.Failed, admin.Outcome);
        Assert.Equal(VpnWebAdmin.VpnOffMessage, admin.Message);
        Assert.Equal(0, _links);
        Assert.Empty(browser.Urls);

        // un indirizzo interno qualunque: nessuno ci si collega
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        sync.VpnInsideUrl = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        await Assert.ThrowsAsync<VpnListNeedsVpnException>(() => sync.GetVpnDevicesAsync());
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task Un_indirizzo_della_VPN_su_una_scheda_che_non_e_della_VPN_non_conta()
    {
        // marshmelloVPN spento, e una LAN aziendale (o un'altra VPN) con la stessa rete: lì 10.66.0.1 è un altro
        _inside = true;
        var sync = await SignedInAsync(_url, nics:
        [
            Lan,
            new("Ethernet 2", "Realtek USB GbE Family Controller", null, ["10.66.0.5"]),
            new("wg-azienda", "WireGuard Tunnel", null, ["10.66.0.6"]),
        ]);
        var browser = new FakeBrowser();

        var ex = await Assert.ThrowsAsync<VpnListNeedsVpnException>(() => sync.GetVpnDevicesAsync());
        var admin = await sync.OpenVpnWebAdminAsync(browser);

        Assert.Equal(VpnListProblem.NoVpn, ex.Problem);
        Assert.False(sync.VpnUp);
        Assert.Equal(0, _overviews);
        Assert.Equal(VpnWebAdminOutcome.Failed, admin.Outcome);
        Assert.Equal(0, _links);
        Assert.Empty(browser.Urls);

        // nessuna connessione verso l'indirizzo interno
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        sync.VpnInsideUrl = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        await Assert.ThrowsAsync<VpnListNeedsVpnException>(() => sync.GetVpnDevicesAsync());
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task Con_la_VPN_spenta_niente_elenco_e_mai_quello_dell_indirizzo_pubblico()
    {
        _inside = true; // anche se l'indirizzo pubblico desse l'elenco (un server di prima), non si usa
        var sync = await SignedInAsync(Closed, vpn: false);

        var ex = await Assert.ThrowsAsync<VpnListNeedsVpnException>(() => sync.GetVpnDevicesAsync());

        Assert.Equal("L'elenco dei PC si vede solo con la VPN accesa.", ex.Message);
        Assert.False(ex.ServerRefused);
        var view = VpnDashboardModel.FromError(ex);
        Assert.Equal(VpnDashboardStatus.VpnOff, view.Status);
        Assert.Equal("L'elenco dei PC si vede solo con la VPN accesa.", view.Message);
        Assert.Empty(view.Rows);
        Assert.Equal("", VpnDashboardModel.Summary(view));
    }

    [Fact]
    public async Task Con_la_scheda_nella_VPN_ma_senza_risposta_il_server_non_risponde()
    {
        var sync = await SignedInAsync(Closed);

        var ex = await Assert.ThrowsAsync<VpnListNeedsVpnException>(() => sync.GetVpnDevicesAsync());

        Assert.Equal(VpnListProblem.NoAnswer, ex.Problem);
        Assert.Equal("Il server non risponde dentro la VPN: riprova fra poco.", ex.Message);
        var view = VpnDashboardModel.FromError(ex);
        Assert.Equal(VpnDashboardStatus.Unreachable, view.Status);
        Assert.Equal(ex.Message, view.Message);
        // la VPN c'è: «Amministrazione» resta acceso
        Assert.True(sync.VpnUp);
        Assert.True(VpnWebAdmin.CanOpen(signedIn: true, sync.VpnUp));
    }

    [Fact]
    public async Task Un_401_dall_indirizzo_interno_non_fa_rifare_l_accesso()
    {
        _inside = true;
        var sync = await SignedInAsync(_url);
        _overview401 = true;
        var logins = _logins;

        var ex = await Assert.ThrowsAsync<VpnListNeedsVpnException>(() => sync.GetVpnDevicesAsync());
        await Assert.ThrowsAsync<VpnListNeedsVpnException>(() => sync.GetVpnDevicesAsync());

        Assert.Equal(VpnListProblem.Refused, ex.Problem);
        Assert.True(ex.ServerRefused);
        Assert.Equal(logins, _logins); // nessun accesso nuovo, quindi nessun token nuovo a chi ha risposto
        Assert.Equal(2, _overviews);   // una richiesta per lettura, senza ripetizioni
        Assert.Contains("401", Assert.Single(Log()));
    }

    [Fact]
    public async Task Con_la_VPN_spenta_l_indirizzo_di_casa_del_server_si_legge_lo_stesso()
    {
        _inside = false; // server 1.6.0 da fuori: elenco vuoto, indirizzo di casa sì
        var sync = await SignedInAsync(Closed, vpn: false);

        await Assert.ThrowsAsync<VpnListNeedsVpnException>(() => sync.GetVpnDevicesAsync());

        Assert.Equal("192.0.2.10:51820", sync.VpnServerLanEndpoint);
        Assert.Equal(1, _overviews); // solo la lettura pubblica per l'indirizzo di casa
    }

    [Fact]
    public async Task Se_il_server_non_riconosce_la_VPN_stesso_messaggio_e_una_riga_nel_registro()
    {
        _inside = false; // l'indirizzo interno risponde, ma il server lo vede da fuori
        var sync = await SignedInAsync(_url);

        var ex = await Assert.ThrowsAsync<VpnListNeedsVpnException>(() => sync.GetVpnDevicesAsync());
        await Assert.ThrowsAsync<VpnListNeedsVpnException>(() => sync.GetVpnDevicesAsync());

        Assert.True(ex.ServerRefused);
        Assert.Equal(VpnListProblem.Refused, ex.Problem);
        Assert.Equal("Il server non riconosce la VPN di questo PC: riprova fra poco.", ex.Message);
        Assert.Equal(VpnDashboardStatus.Error, VpnDashboardModel.FromError(ex).Status);
        var line = Assert.Single(Log()); // una riga sola, non una a ogni lettura
        Assert.Contains("il server non riconosce la VPN", line);

        _inside = true;
        Assert.Single(await sync.GetVpnDevicesAsync());
        _inside = false;
        await Assert.ThrowsAsync<VpnListNeedsVpnException>(() => sync.GetVpnDevicesAsync());
        Assert.Equal(2, Log().Length); // di nuovo dopo un elenco letto bene
    }

    [Fact]
    public async Task L_indirizzo_interno_ha_un_tempo_massimo_breve()
    {
        Assert.InRange(VpnInsideServer.Timeout, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));
        using var silent = new TcpListener(IPAddress.Loopback, 0); // accetta e non risponde mai
        silent.Start();
        _inside = true;
        var sync = await SignedInAsync($"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}");
        sync.VpnInsideTimeout = TimeSpan.FromMilliseconds(300);

        var started = System.Diagnostics.Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<VpnListNeedsVpnException>(() => sync.GetVpnDevicesAsync());

        Assert.Equal(VpnListProblem.NoAnswer, ex.Problem);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(30), $"durata {started.Elapsed}");
    }

    [Fact]
    public async Task Il_nome_di_questo_PC_viene_dai_PC_dell_account_senza_l_elenco()
    {
        _inside = false;
        var sync = await SignedInAsync(Closed, vpn: false);
        sync.ProfileVpnAddress = () => "10.66.0.2/32";

        await sync.GetIncomingFilesAsync();

        Assert.Equal("Ufficio", sync.VpnDeviceName);
        Assert.Equal(1, _accountDevices);
        Assert.Equal(0, _overviews);
    }

    [Fact]
    public async Task Il_nome_di_questo_PC_si_riconosce_anche_dagli_indirizzi_delle_schede()
    {
        _inside = false;
        var sync = await SignedInAsync(Closed, vpn: false);
        sync.VpnAddresses = () => ["10.66.0.2"];

        await sync.GetIncomingFilesAsync();

        Assert.Equal("Ufficio", sync.VpnDeviceName);
    }

    [Fact]
    public async Task Amministrazione_chiede_il_codice_all_account_e_apre_l_indirizzo_interno()
    {
        _inside = false; // il codice si chiede dall'indirizzo pubblico, che da fuori risponde
        var sync = await SignedInAsync("http://10.66.0.1:8787");
        var browser = new FakeBrowser();

        var result = await sync.OpenVpnWebAdminAsync(browser);

        Assert.Equal(VpnWebAdminOutcome.Opened, result.Outcome);
        Assert.Equal(1, _links);
        Assert.StartsWith("http://10.66.0.1:8787/vpn/entra?c=", Assert.Single(browser.Urls));
    }

    [Fact]
    public async Task La_cartella_marshmelloVPN_con_la_VPN_spenta_non_cambia_e_dice_perche()
    {
        _inside = true;
        var sync = await SignedInAsync(Closed, vpn: false);
        var access = new FakeAccess();
        access.Doc.Connections.Add(new RdpConnection { Name = "Casa", Host = "10.66.0.5", AutoVpnDevice = "Casa", Group = VpnFolder.FolderName });

        var result = await sync.TryRefreshVpnFolderAsync(access);

        Assert.True(result.Failed);
        Assert.Contains("VPN", result.Failure);
        Assert.Equal("Casa", Assert.Single(access.Doc.Connections).Name);
    }
}

/// <summary>Le parti dell'elenco solo con la VPN che non hanno bisogno del server: indirizzo interno, risposte, pulsante, file.</summary>
public sealed class ElencoSoloConLaVpnSenzaServerTests
{
    // ---------- quale indirizzo interno ----------

    [Theory]
    [InlineData(null, "https://server.example.com:8443", "http://10.66.0.1:8787/")]
    [InlineData("", "https://server.example.com:8443", "http://10.66.0.1:8787/")]
    [InlineData("http://10.66.0.1:9000", "https://server.example.com:8443", "http://10.66.0.1:9000/")]
    [InlineData("non è un indirizzo", "https://server.example.com:8443", "http://10.66.0.1:8787/")]
    [InlineData(null, "http://10.66.0.1:8787", "http://10.66.0.1:8787/")]
    [InlineData(null, "http://10.66.0.7:8080", "http://10.66.0.7:8080/")]
    [InlineData(null, "http://127.0.0.1:5000", "http://127.0.0.1:5000/")]
    [InlineData(null, "http://localhost:5000", "http://localhost:5000/")]
    [InlineData(null, "http://192.0.2.10:8787", "http://10.66.0.1:8787/")]
    [InlineData(null, null, "http://10.66.0.1:8787/")]
    public void Indirizzo_interno_dal_file_di_configurazione_dall_account_o_quello_solito(string? configured, string? account, string expected) =>
        Assert.Equal(expected, VpnInsideServer.Choose(configured, account));

    // ---------- vpnRequired nella risposta ----------

    private sealed class FakeHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    [Theory]
    [InlineData("""{"devices":[{"name":"A","address":"10.66.0.2","connected":true}]}""", false, 1)]
    [InlineData("""{"vpnRequired":false,"devices":[{"name":"A","address":"10.66.0.2","connected":true}]}""", false, 1)]
    [InlineData("""{"vpnRequired":true,"devices":[],"lanEndpoint":"192.0.2.10:51820"}""", true, 0)]
    public async Task La_risposta_dice_se_il_server_vuole_la_VPN(string body, bool vpnRequired, int devices)
    {
        using var client = new VpnDashboardClient("https://server.example.com:8443", new FakeHandler(body));

        var overview = await client.GetOverviewAsync("tok");

        Assert.Equal(vpnRequired, overview.VpnRequired);
        Assert.Equal(devices, overview.Devices.Count);
    }

    [Fact]
    public async Task I_PC_dell_account_si_leggono_da_GET_devices()
    {
        using var client = new VpnDashboardClient("https://server.example.com:8443", new FakeHandler(
            """[{"name":"Ufficio","address":"10.66.0.2/32","publicKey":"x","createdUtc":"2026-12-01T10:00:00+00:00"}]"""));

        var mine = await client.GetAccountDevicesAsync("tok");

        var pc = Assert.Single(mine);
        Assert.Equal("Ufficio", pc.Name);
        Assert.Equal("10.66.0.2", pc.Address);
    }

    // ---------- «Amministrazione» senza VPN ----------

    [Fact]
    public void Amministrazione_spenta_senza_VPN_col_suggerimento()
    {
        Assert.Equal("Si apre solo con la VPN accesa", VpnWebAdmin.VpnOffHint);
        Assert.False(VpnWebAdmin.CanOpen(signedIn: true, vpnUp: false));
        Assert.Equal(VpnWebAdmin.VpnOffHint, VpnWebAdmin.Hint(signedIn: true, vpnUp: false));
        Assert.True(VpnWebAdmin.CanOpen(signedIn: true, vpnUp: true));
        Assert.Equal(VpnWebAdmin.SignedInHint, VpnWebAdmin.Hint(signedIn: true, vpnUp: true));
        Assert.False(VpnWebAdmin.CanOpen(signedIn: false, vpnUp: true));
        Assert.Equal(VpnWebAdmin.SignedOutHint, VpnWebAdmin.Hint(signedIn: false, vpnUp: false));
    }

    // ---------- la VPN di questo PC, dal vivo, e il socket legato ----------

    [Theory]
    [InlineData(new string[0], null)]
    [InlineData(new[] { "192.0.2.33" }, null)]
    [InlineData(new[] { "192.0.2.33", "10.66.0.2" }, "10.66.0.2")]
    [InlineData(new[] { "10.66.1.5", "198.51.100.7" }, null)]
    [InlineData(new[] { "non-un-indirizzo", "10.66.0.254" }, "10.66.0.254")]
    public void L_indirizzo_di_questo_PC_nella_VPN(string[] local, string? expected) =>
        Assert.Equal(expected, VpnInsideServer.LocalVpnAddress(local)?.ToString());

    [Fact]
    public async Task L_indirizzo_interno_si_chiama_senza_proxy_e_dall_indirizzo_della_VPN()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var from = IPAddress.Parse("127.0.0.2"); // al posto di 10.66.0.N, che sul PC delle prove non c'è
        using var handler = VpnInsideServer.CreateHandler(from);
        Assert.False(handler.UseProxy);
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };

        var request = http.GetAsync($"http://127.0.0.1:{port}/v1/vpn/overview");
        using (var accepted = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10)))
            Assert.Equal(from, ((IPEndPoint)accepted.Client.RemoteEndPoint!).Address);

        await Assert.ThrowsAnyAsync<Exception>(() => request); // chiusa senza risposta
    }

    [Fact]
    public async Task Senza_quell_indirizzo_sul_PC_la_connessione_non_parte()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var handler = VpnInsideServer.CreateHandler(IPAddress.Parse("192.0.2.123"));
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };

        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/"));

        Assert.False(listener.Pending());
    }

    [Fact]
    public void Verso_un_indirizzo_della_VPN_ogni_client_lega_il_socket_e_non_usa_il_proxy()
    {
        Assert.Null(VpnInsideServer.HandlerFor("https://server.example.com:8443"));
        Assert.Null(VpnInsideServer.HandlerFor("http://192.0.2.10:8787"));
        using var inside = Assert.IsType<SocketsHttpHandler>(VpnInsideServer.HandlerFor("http://10.66.0.1:8787"));
        Assert.False(inside.UseProxy);
        Assert.NotNull(inside.ConnectCallback);
        // senza una scheda nella VPN non si crea nemmeno il socket
        var ex = Assert.Throws<IOException>(() => VpnInsideServer.BindAddress(() => ["192.0.2.33"]));
        Assert.Contains("VPN", ex.Message);
        Assert.Equal(IPAddress.Parse("10.66.0.9"), VpnInsideServer.BindAddress(() => ["192.0.2.33", "10.66.0.9"]));
    }

    // ---------- urlInterno nel file di configurazione del client ----------

    [Fact]
    public void Il_file_di_configurazione_del_client_porta_l_indirizzo_interno()
    {
        var cfg = ClientConfig.Parse("""{ "server": "https://server.example.com:8443", "urlInterno": "http://10.66.0.1:8787" }""");
        Assert.Equal("http://10.66.0.1:8787/", cfg.InsideUrl);
        Assert.Equal("http://10.66.0.1:8787/", ClientConfig.Parse("""{ "urlInterno": "http://10.66.0.1:8787" }""").InsideUrl);
        Assert.Equal("", ClientConfig.Parse("""{ "server": "https://server.example.com:8443" }""").InsideUrl);
        // uno sbagliato si ignora, il resto del file vale
        var wrong = ClientConfig.Parse("""{ "server": "https://server.example.com:8443", "urlInterno": "ftp://10.66.0.1" }""");
        Assert.Equal("", wrong.InsideUrl);
        Assert.Equal("https://server.example.com:8443/", wrong.ServerUrl);
    }
}
