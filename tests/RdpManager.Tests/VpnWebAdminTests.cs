using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using RdpManager.Core;

namespace RdpManager.Tests;

/// <summary>
/// «Amministrazione» nella Plancia (Windows e Linux): l'app chiede al server un codice monouso (POST /v1/web/link) e apre
/// nel browser la plancia web con l'accesso già fatto. Contro il server vero (rdpm-sync 1.5.0) in memoria; il browser è finto.
/// </summary>
public sealed class VpnWebAdminTests : IAsyncLifetime
{
    private const int Iterations = 1000;
    private const string AdminKey = "chiave-amministrazione-di-prova";
    private const string Password = "frase segreta lunga";

    private sealed class FakeBrowser(bool opens = true) : IUrlOpener
    {
        public List<string> Urls { get; } = [];

        public bool OpenUrl(string url)
        {
            Urls.Add(url);
            return opens;
        }
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rdpm-webadmin-" + Guid.NewGuid().ToString("N"));
    private WebApplication _app = null!;
    private string _url = "";
    private readonly List<SyncService> _services = [];
    private int _logins;
    private int _links;

    /// <summary>Se non è null, risponde lui a POST /v1/web/link al posto del server (server vecchio, guasto, rete giù).</summary>
    private Func<HttpContext, Task>? _linkOverride;

    /// <summary>Il valore di X-Device-Name dell'ultima richiesta del collegamento.</summary>
    private string? _deviceHeader;

    public Task InitializeAsync()
    {
        var options = new RdpmSync.SyncOptions
        {
            DatabasePath = Path.Combine(_dir, "db.sqlite"),
            AdminKey = AdminKey,
            ServerHashIterations = 1000,
            WebKdfIterations = 1000,
            // Dalla 1.6.0 la plancia web si apre solo dalla VPN: qui l'app e il browser sono su un PC con la VPN accesa.
            ConnectionAddress = _ => IPAddress.Parse("10.66.0.20"),
        };
        _app = RdpmSync.SyncApp.Build(options, null, "http://127.0.0.1:0");
        _app.Use(async (HttpContext ctx, RequestDelegate next) =>
        {
            if (ctx.Request.Path.Equals("/v1/login", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref _logins);
            if (ctx.Request.Path.Equals("/v1/web/link", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _links);
                _deviceHeader = ctx.Request.Headers["X-Device-Name"].ToString();
                if (_linkOverride is { } fake)
                {
                    await fake(ctx);
                    return;
                }
            }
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
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private SyncService NewService()
    {
        // una scheda nella VPN, come col tunnel su: «Amministrazione» la controlla dal vivo prima di aprire
        var s = new SyncService(Path.Combine(_dir, "pc-" + Guid.NewGuid().ToString("N"), "sync.json"), Iterations)
        {
            LocalAddresses = () => ["10.66.0.7"],
        };
        _services.Add(s);
        return s;
    }

    private async Task<SyncService> SignedInAsync()
    {
        using (var http = new HttpClient { BaseAddress = new Uri(_url) })
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/v1/admin/accounts")
            {
                Content = JsonContent.Create(new { username = "mario", password = SyncCrypto.Derive("mario", Password, Iterations).AuthSecret }),
            };
            req.Headers.Add("X-Admin-Key", AdminKey);
            (await http.SendAsync(req)).EnsureSuccessStatusCode();
        }
        var s = NewService();
        await s.SignInAsync(_url, "mario", Password);
        return s;
    }

    /// <summary>L'indirizzo del server come lo scrive l'account, senza la barra finale.</summary>
    private string Server => SyncHttp.NormalizeUrl(_url).TrimEnd('/');

    [Fact]
    public async Task Senza_scheda_nella_VPN_non_chiede_il_codice_e_non_apre_niente()
    {
        var sync = await SignedInAsync();
        sync.LocalAddresses = () => ["192.0.2.33"];
        var browser = new FakeBrowser();

        var result = await sync.OpenVpnWebAdminAsync(browser);

        Assert.Equal(VpnWebAdminOutcome.Failed, result.Outcome);
        Assert.Equal("La plancia web si apre solo con la VPN accesa.", result.Message);
        Assert.Equal(0, _links);
        Assert.Empty(browser.Urls);
    }

    [Fact]
    public async Task L_indirizzo_e_quello_dell_account_piu_il_percorso_e_apre_la_plancia_con_l_accesso_fatto()
    {
        var sync = await SignedInAsync();
        var browser = new FakeBrowser();

        var result = await sync.OpenVpnWebAdminAsync(browser);

        Assert.Equal(VpnWebAdminOutcome.Opened, result.Outcome);
        Assert.False(result.IsError);
        Assert.Equal(VpnWebAdmin.OpenedMessage, result.Message);
        var url = Assert.Single(browser.Urls);
        Assert.StartsWith(Server + "/vpn/entra?c=", url);
        Assert.False(string.IsNullOrWhiteSpace(_deviceHeader)); // il nome del PC, per il registro del server

        // Il browser che apre l'indirizzo entra nella plancia web: il server dà il cookie della sessione.
        using var browserHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        var page = await browserHttp.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.StartsWith("rdpm_web=", page.Headers.GetValues("Set-Cookie").Single());
    }

    [Theory]
    [InlineData(404)]
    [InlineData(405)]
    public async Task Con_un_server_piu_vecchio_della_1_5_apre_la_pagina_di_accesso_e_lo_dice(int status)
    {
        var sync = await SignedInAsync();
        _linkOverride = ctx => { ctx.Response.StatusCode = status; return Task.CompletedTask; };
        var browser = new FakeBrowser();

        var result = await sync.OpenVpnWebAdminAsync(browser);

        Assert.Equal(VpnWebAdminOutcome.OldServer, result.Outcome);
        Assert.False(result.IsError);
        Assert.Equal("Il server è vecchio: accedi con utente e password", result.Message);
        Assert.Equal([Server + "/vpn"], browser.Urls);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    [InlineData(0)] // connessione chiusa senza risposta: come la rete giù
    public async Task Con_la_rete_giu_o_un_errore_del_server_niente_browser_e_un_messaggio(int status)
    {
        var sync = await SignedInAsync();
        _linkOverride = ctx =>
        {
            if (status == 0)
                ctx.Abort();
            else
                ctx.Response.StatusCode = status;
            return Task.CompletedTask;
        };
        var browser = new FakeBrowser();

        var result = await sync.OpenVpnWebAdminAsync(browser);

        Assert.Equal(VpnWebAdminOutcome.Failed, result.Outcome);
        Assert.True(result.IsError);
        Assert.Equal("Non riesco a raggiungere il server: riprova fra poco", result.Message);
        Assert.Empty(browser.Urls);
    }

    [Fact]
    public async Task Con_il_server_spento_niente_browser_e_un_messaggio()
    {
        var sync = await SignedInAsync();
        await _app.StopAsync();
        var browser = new FakeBrowser();

        var result = await sync.OpenVpnWebAdminAsync(browser);

        Assert.Equal(VpnWebAdminOutcome.Failed, result.Outcome);
        Assert.Equal(VpnWebAdmin.UnreachableMessage, result.Message);
        Assert.Empty(browser.Urls);
    }

    [Fact]
    public async Task Senza_account_niente_rete_e_niente_browser()
    {
        var sync = NewService();
        var browser = new FakeBrowser();

        var result = await sync.OpenVpnWebAdminAsync(browser);

        Assert.Equal(VpnWebAdminOutcome.Failed, result.Outcome);
        Assert.Equal("Accedi all'account per aprire l'amministrazione", result.Message);
        Assert.Empty(browser.Urls);
        Assert.Equal(0, Volatile.Read(ref _links));
    }

    [Fact]
    public async Task Con_il_token_scaduto_rifa_l_accesso_una_volta_e_apre()
    {
        var sync = await SignedInAsync();
        var cs = new SqliteConnectionStringBuilder { DataSource = Path.Combine(_dir, "db.sqlite"), Pooling = false }.ToString();
        using (var c = new SqliteConnection(cs))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE tokens SET revoked = 1";
            Assert.True(cmd.ExecuteNonQuery() > 0);
        }
        var loginsBefore = Volatile.Read(ref _logins);
        var browser = new FakeBrowser();

        var result = await sync.OpenVpnWebAdminAsync(browser);

        Assert.Equal(VpnWebAdminOutcome.Opened, result.Outcome);
        Assert.Single(browser.Urls);
        Assert.Equal(loginsBefore + 1, Volatile.Read(ref _logins));
        Assert.Equal(2, Volatile.Read(ref _links)); // il primo con il token revocato (401), il secondo dopo l'accesso
    }

    [Fact]
    public async Task Se_il_browser_non_si_apre_lo_dice()
    {
        var sync = await SignedInAsync();

        var result = await sync.OpenVpnWebAdminAsync(new FakeBrowser(opens: false));

        Assert.Equal(VpnWebAdminOutcome.Failed, result.Outcome);
        Assert.Equal(VpnWebAdmin.NoBrowserMessage, result.Message);
    }

    [Fact]
    public async Task Il_codice_non_va_mai_nel_registro()
    {
        var sync = await SignedInAsync();
        var log = new List<string>();
        sync.WebAdminLog = log.Add;
        var browser = new FakeBrowser();
        var broken = new FakeBrowser(opens: false);

        await sync.OpenVpnWebAdminAsync(browser);
        await sync.OpenVpnWebAdminAsync(broken);
        var codes = browser.Urls.Concat(broken.Urls).Select(u => u[(u.IndexOf("?c=", StringComparison.Ordinal) + 3)..]).ToList();
        _linkOverride = ctx => { ctx.Response.StatusCode = 404; return Task.CompletedTask; };
        await sync.OpenVpnWebAdminAsync(browser);
        _linkOverride = ctx => { ctx.Response.StatusCode = 500; return Task.CompletedTask; };
        await sync.OpenVpnWebAdminAsync(browser);

        Assert.Equal(4, log.Count); // una riga per volta
        Assert.Contains(log, l => l.Contains("plancia web aperta nel browser"));
        Assert.Equal(2, codes.Count);
        Assert.All(codes, c => Assert.Equal(43, c.Length));
        foreach (var code in codes)
            Assert.DoesNotContain(log, l => l.Contains(code));
        Assert.DoesNotContain(log, l => l.Contains("?c=") || l.Contains("/vpn/entra"));
    }

    [Theory]
    [InlineData("vpn/entra?c=abc")]          // senza la barra iniziale
    [InlineData("@altro.example.com/vpn")]   // diventerebbe un altro host
    [InlineData("")]
    public async Task Un_percorso_strano_dal_server_non_apre_niente(string path)
    {
        var sync = await SignedInAsync();
        _linkOverride = async ctx => await ctx.Response.WriteAsJsonAsync(new { path, expiresInSeconds = 60 });
        var browser = new FakeBrowser();

        var result = await sync.OpenVpnWebAdminAsync(browser);

        Assert.Equal(VpnWebAdminOutcome.Failed, result.Outcome);
        Assert.Empty(browser.Urls);
    }

    [Fact]
    public void L_indirizzo_della_pagina_e_quello_del_server_piu_il_percorso()
    {
        Assert.Equal("https://server.example.com:8443/vpn/entra?c=x",
            VpnWebAdmin.PageUrl("https://server.example.com:8443/", "/vpn/entra?c=x"));
        Assert.Equal("https://server.example.com:8443/vpn", VpnWebAdmin.PageUrl("server.example.com:8443", "/vpn"));
        Assert.Equal("http://10.66.0.1:8787/vpn", VpnWebAdmin.PageUrl("http://10.66.0.1:8787/v1", "/vpn"));
    }

    [Fact]
    public void Il_suggerimento_del_pulsante_dipende_dall_account()
    {
        Assert.Equal("Accedi all'account per aprire l'amministrazione", VpnWebAdmin.Hint(signedIn: false));
        Assert.NotEqual(VpnWebAdmin.Hint(signedIn: false), VpnWebAdmin.Hint(signedIn: true));
        Assert.Equal("Amministrazione", VpnWebAdmin.ButtonText);
    }
}
