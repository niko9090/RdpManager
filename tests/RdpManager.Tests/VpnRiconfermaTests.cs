using System.Net;
using System.Text;
using System.Text.Json;
using RdpManager.Core;
using RdpManager.Vpn;

namespace RdpManager.Tests;

/// <summary>
/// La riconferma (rdpm-sync 1.4.0): il PC richiede il suo profilo al server con nome, chiave pubblica e indirizzo, un minuto
/// dopo l'avvio e poi ogni 15. Indirizzo nuovo: indirizzo e nome salvati e tunnel da riaccendere; solo il nome: si salva e
/// basta; niente di nuovo o un errore: non cambia niente.
/// </summary>
public class VpnRiconfermaTests
{
    private static readonly string ServerKey = WireGuardKeys.Generate().PublicKey;
    private static readonly DateTime T0 = new(2026, 12, 14, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>Un profilo completo, come dopo la registrazione, nella cartella delle prove.</summary>
    internal static (string Path, VpnProfile Profile) Registered(string address = "10.66.0.5/32", string name = "PC-AZIENDA")
    {
        var path = Path.Combine(AppPaths.TestRoot!, "riconferma-" + Guid.NewGuid().ToString("N"), "vpn.json");
        var p = new VpnProfile
        {
            Address = address, ServerPublicKey = ServerKey, Endpoint = "server.example.com:51820",
            LanEndpoint = "192.0.2.10:51820", LanEndpointAsked = true, Relay = "wss://server.example.com:8443/v1/vpn/relay",
            PcName = name, Dns = "10.66.0.1", AllowedIPs = "10.66.0.0/24", PersistentKeepalive = 25,
        };
        p.GenerateKeys();
        p.Save(path);
        return (path, p);
    }

    internal static VpnGrant Grant(string address = "10.66.0.5/32", string name = "PC-AZIENDA", string? serverKey = null,
        string endpoint = "server.example.com:51820", string lanEndpoint = "192.0.2.10:51820") =>
        new(name, address, serverKey ?? ServerKey, endpoint, "10.66.0.0/24", "10.66.0.1", 25, lanEndpoint);

    /// <summary>Il server finto: ricorda le richieste e risponde con <see cref="Answer"/> (che può lanciare un errore).</summary>
    private sealed class FakeServer
    {
        public List<(string Name, string Key, string Address)> Requests { get; } = [];
        public List<string?> Servers { get; } = [];          // l'indirizzo del server di ogni richiesta (null = dell'account)
        public Func<VpnGrant> Answer { get; set; } = () => Grant();
        public Action? During { get; set; }

        public async Task<VpnGrant> RequestAsync(string name, string key, string address, string? server, CancellationToken ct)
        {
            Requests.Add((name, key, address));
            Servers.Add(server);
            await Task.Yield();
            During?.Invoke();
            return Answer();
        }
    }

    private sealed class World
    {
        public DateTime Now = T0;
        public bool SignedIn = true;
        public FakeServer Server { get; } = new();
        public List<string> Log { get; } = [];
        public string Path { get; }
        public VpnProfile Before { get; }
        public VpnReconfirm Reconfirm { get; }

        /// <summary>L'indirizzo del server dell'account: di solito quello pubblico.</summary>
        public string? AccountUrl = "https://server.example.com:8443/";

        /// <summary>L'indirizzo pubblico del file di configurazione del client (null = nessun file).</summary>
        public string? SavedPublicUrl;

        /// <summary>Il DNS finto: niente rete vera nelle prove. Un nome che non c'è non si risolve.</summary>
        public Dictionary<string, string> Dns { get; } = new() { ["server.example.com"] = "203.0.113.10" };

        public World(string address = "10.66.0.5/32")
        {
            (Path, Before) = Registered(address);
            Reconfirm = new VpnReconfirm(() => SignedIn, Server.RequestAsync, () => Path, () => Now, Log.Add,
                () => AccountUrl, () => SavedPublicUrl, Resolve);
        }

        private Task<IPAddress[]> Resolve(string host, CancellationToken ct) =>
            Dns.TryGetValue(host, out var ip)
                ? Task.FromResult(new[] { IPAddress.Parse(ip) })
                : Task.FromException<IPAddress[]>(new System.Net.Sockets.SocketException(11001));

        /// <summary>Cambia le reti del profilo salvato.</summary>
        public void SetAllowedIps(string allowedIps)
        {
            var p = VpnProfile.Load(Path);
            p.AllowedIPs = allowedIps;
            p.Save(Path);
        }

        /// <summary>Il prossimo giro all'ora giusta (fa avanzare l'orologio fino a lì).</summary>
        public Task<VpnReconfirmResult> NextAsync()
        {
            if (Now < Reconfirm.NextUtc)
                Now = Reconfirm.NextUtc;
            return Reconfirm.TickAsync();
        }

        public string File() => System.IO.File.ReadAllText(Path);
    }

    [Fact]
    public async Task Tempi_UnMinutoDopoLAvvio_PoiOgniQuindici_EUnMinutoDopoOgniAccensione()
    {
        var w = new World();
        Assert.Equal(TimeSpan.FromMinutes(1), VpnReconfirm.FirstDelay);
        Assert.Equal(TimeSpan.FromMinutes(15), VpnReconfirm.Interval);
        Assert.Equal(T0.AddMinutes(1), w.Reconfirm.NextUtc);

        w.Now = T0.AddSeconds(59);
        await w.Reconfirm.TickAsync();
        Assert.Empty(w.Server.Requests);
        w.Now = T0.AddMinutes(1);
        await w.Reconfirm.TickAsync();
        Assert.Single(w.Server.Requests);

        w.Now = T0.AddMinutes(16).AddSeconds(-1);
        await w.Reconfirm.TickAsync();
        Assert.Single(w.Server.Requests);                // niente prima dei 15 minuti
        w.Now = T0.AddMinutes(16);
        await w.Reconfirm.TickAsync();
        Assert.Equal(2, w.Server.Requests.Count);

        // La VPN si riaccende: la riconferma viene un minuto dopo, non alla fine dei 15.
        w.Now = T0.AddMinutes(20);
        w.Reconfirm.VpnStarted();
        Assert.Equal(T0.AddMinutes(21), w.Reconfirm.NextUtc);
        w.Now = T0.AddMinutes(21).AddSeconds(-1);
        await w.Reconfirm.TickAsync();
        Assert.Equal(2, w.Server.Requests.Count);
        w.Now = T0.AddMinutes(21);
        await w.Reconfirm.TickAsync();
        Assert.Equal(3, w.Server.Requests.Count);
        Assert.Equal(T0.AddMinutes(36), w.Reconfirm.NextUtc);

        // Un'accensione non rimanda una riconferma già prevista prima.
        w.Now = T0.AddMinutes(35).AddSeconds(30);
        w.Reconfirm.VpnStarted();
        Assert.Equal(T0.AddMinutes(36), w.Reconfirm.NextUtc);
    }

    [Fact]
    public async Task Richiesta_NomeChiavePubblicaEIndirizzoSenzaPrefisso()
    {
        var w = new World();
        await w.NextAsync();
        var (name, key, address) = Assert.Single(w.Server.Requests);
        Assert.Equal("PC-AZIENDA", name);
        Assert.Equal(w.Before.PublicKey, key);
        Assert.Equal("10.66.0.5", address);
    }

    [Fact]
    public async Task IndirizzoCambiato_SiSalvanoIndirizzoENome_EIlTunnelVaRiacceso()
    {
        var w = new World();
        w.Server.Answer = () => Grant(address: "10.66.0.9/32", name: "PC-AZIENDA-2", endpoint: "vpn.example.com:51820");

        var r = await w.NextAsync();

        Assert.Equal(VpnReconfirmChange.Address, r.Change);
        Assert.True(r.TunnelChanged);
        Assert.Equal("10.66.0.9", r.PcAddress);
        var saved = VpnProfile.Load(w.Path);
        Assert.Equal("10.66.0.9/32", saved.Address);
        Assert.Equal("10.66.0.9/32", r.Profile!.Address);
        Assert.Equal("PC-AZIENDA-2", saved.PcName);
        Assert.Equal(w.Before.Endpoint, saved.Endpoint);         // solo indirizzo e nome: il resto del profilo resta
        // La chiave resta quella del PC; il collegamento via HTTPS e l'indirizzo del server nella sua rete restano.
        Assert.Equal(w.Before.PrivateKeyProtected, saved.PrivateKeyProtected);
        Assert.Equal(w.Before.ServerPublicKey, saved.ServerPublicKey);
        Assert.Equal(w.Before.Relay, saved.Relay);
        Assert.Equal(w.Before.LanEndpoint, saved.LanEndpoint);
        Assert.True(saved.AutoConnect);
        Assert.Contains(w.Log, l => l.Contains("10.66.0.9") && l.Contains("10.66.0.5"));

        // Il giro dopo il server risponde uguale: niente da fare.
        var again = await w.NextAsync();
        Assert.Equal(VpnReconfirmChange.None, again.Change);
        Assert.Equal("10.66.0.9", w.Server.Requests[^1].Address);
    }

    [Fact]
    public async Task IndirizzoCambiato_RetiDnsEndpointCambiatiAMano_Restano()
    {
        var w = new World();
        var custom = VpnProfile.Load(w.Path);
        custom.AllowedIPs = "10.66.0.0/24, 192.0.2.0/24";  // la LAN di casa aggiunta a mano
        custom.Dns = "";
        custom.Endpoint = "altro.example.com:51999";
        custom.PersistentKeepalive = 0;
        custom.Save(w.Path);
        w.Server.Answer = () => Grant(address: "10.66.0.9/32", lanEndpoint: "192.0.2.20:51820");

        Assert.True((await w.NextAsync()).TunnelChanged);

        var saved = VpnProfile.Load(w.Path);
        Assert.Equal("10.66.0.9/32", saved.Address);
        Assert.Equal("10.66.0.0/24, 192.0.2.0/24", saved.AllowedIPs);
        Assert.Equal("", saved.Dns);
        Assert.Equal("altro.example.com:51999", saved.Endpoint);
        Assert.Equal(0, saved.PersistentKeepalive);
        Assert.Equal(w.Before.LanEndpoint, saved.LanEndpoint); // l'indirizzo LAN del server lo segue la sincronizzazione
    }

    [Fact]
    public async Task SoloIlNomeCambiato_SiSalvaSenzaRiaccendere()
    {
        var w = new World();
        w.Server.Answer = () => Grant(name: "PC-AZIENDA-2");

        var r = await w.NextAsync();

        Assert.Equal(VpnReconfirmChange.Name, r.Change);
        Assert.False(r.TunnelChanged);
        var saved = VpnProfile.Load(w.Path);
        Assert.Equal("PC-AZIENDA-2", saved.PcName);
        Assert.Equal(w.Before.Address, saved.Address);
        Assert.Equal(w.Before.Endpoint, saved.Endpoint);
        Assert.Equal(w.Before.PrivateKeyProtected, saved.PrivateKeyProtected);
        Assert.Contains(w.Log, l => l.Contains("PC-AZIENDA-2"));

        await w.NextAsync();
        Assert.Equal("PC-AZIENDA-2", w.Server.Requests[^1].Name); // la volta dopo si manda il nome nuovo
    }

    [Fact]
    public async Task SoloIlNome_UnEndpointSceltoAManoResta()
    {
        var w = new World();
        var custom = VpnProfile.Load(w.Path);
        custom.Endpoint = "altro.example.com:51999";
        custom.Save(w.Path);
        w.Server.Answer = () => Grant(name: "PC-AZIENDA-2");

        Assert.Equal(VpnReconfirmChange.Name, (await w.NextAsync()).Change);
        Assert.Equal("altro.example.com:51999", VpnProfile.Load(w.Path).Endpoint);
    }

    [Fact]
    public async Task NienteCambiato_NonSiFaNiente()
    {
        var w = new World();
        var before = w.File();
        var written = File.GetLastWriteTimeUtc(w.Path);

        var r = await w.NextAsync();

        Assert.Equal(VpnReconfirmChange.None, r.Change);
        Assert.Null(r.Profile);
        Assert.Single(w.Server.Requests);
        Assert.Equal(before, w.File());
        Assert.Equal(written, File.GetLastWriteTimeUtc(w.Path));
        Assert.Empty(w.Log);
    }

    public static TheoryData<int> Errori => new() { 0, 1, 2, 3, 4, 5 };

    private static Exception Errore(int which) => which switch
    {
        0 => new SyncServerException(HttpStatusCode.Conflict, "key_in_use", "Questa chiave pubblica è già registrata."),
        1 => new SyncServerException(HttpStatusCode.Conflict, "too_many_devices", "Hai già 10 PC in marshmelloVPN: togline uno."),
        2 => new SyncServerException(HttpStatusCode.Conflict, "network_full", "La rete marshmelloVPN è piena."),
        3 => new SyncServerException(HttpStatusCode.ServiceUnavailable, "vpn_unavailable", "Il server WireGuard non risponde: riprova fra poco."),
        4 => new SyncUnreachableException("Il server di sincronizzazione non è raggiungibile."),
        _ => new SyncUnreachableException("Il server di sincronizzazione è spento o si sta riavviando (errore 502).", serverDown: true),
    };

    [Theory]
    [MemberData(nameof(Errori))]
    public async Task Errore409_503_ReteGiu_NonCambiaNiente_ELaRigaNonSiRipete(int which)
    {
        var w = new World();
        var before = w.File();
        w.Server.Answer = () => throw Errore(which);

        for (var i = 0; i < 4; i++)
        {
            var r = await w.NextAsync();
            Assert.Equal(VpnReconfirmChange.None, r.Change);
        }

        Assert.Equal(4, w.Server.Requests.Count);        // si riprova a ogni giro
        Assert.Equal(before, w.File());
        var line = Assert.Single(w.Log);                 // una riga sola, non una per giro
        Assert.StartsWith("VPN: riconferma", line);
        Assert.Contains(Errore(which).Message, line);
        Assert.Equal(T0.AddMinutes(1 + 4 * 15), w.Reconfirm.NextUtc);
    }

    [Fact]
    public async Task Errori_UnaRigaPerOgniErroreDiverso_EDopoUnGiroBuonoDiNuovo()
    {
        var w = new World();
        var next = Errore(0);
        w.Server.Answer = () => throw next;
        await w.NextAsync();
        await w.NextAsync();
        next = Errore(3);
        await w.NextAsync();
        await w.NextAsync();
        Assert.Equal(2, w.Log.Count);

        w.Server.Answer = () => Grant();
        await w.NextAsync();
        Assert.Equal(2, w.Log.Count);                    // giro buono senza cambi: nessuna riga

        w.Server.Answer = () => throw next;
        await w.NextAsync();
        Assert.Equal(3, w.Log.Count);                    // lo stesso errore dopo un giro buono è una cosa nuova
    }

    [Fact]
    public async Task SenzaAccount_NonSiRiconferma()
    {
        var w = new World { SignedIn = false };
        var r = await w.NextAsync();
        Assert.Equal(VpnReconfirmChange.None, r.Change);
        Assert.Empty(w.Server.Requests);
        Assert.Equal(T0.AddMinutes(16), w.Reconfirm.NextUtc);

        w.SignedIn = true;                               // accesso fatto: al giro dopo sì
        await w.NextAsync();
        Assert.Single(w.Server.Requests);
    }

    [Fact]
    public async Task ProfiloIncompleto_NonSiRiconferma()
    {
        var w = new World();
        var p = VpnProfile.Load(w.Path);
        p.ServerPublicKey = "";
        p.Save(w.Path);
        Assert.Equal(VpnReconfirmChange.None, (await w.NextAsync()).Change);
        Assert.Empty(w.Server.Requests);
    }

    [Fact]
    public async Task ServerConUnAltraChiave_IlProfiloDiUnAltroServerNonSiTocca()
    {
        var w = new World();
        var before = w.File();
        w.Server.Answer = () => Grant(address: "10.66.0.9/32", serverKey: WireGuardKeys.Generate().PublicKey);

        Assert.Equal(VpnReconfirmChange.None, (await w.NextAsync()).Change);
        Assert.Equal(VpnReconfirmChange.None, (await w.NextAsync()).Change);

        Assert.Equal(before, w.File());
        Assert.Single(w.Log);
    }

    [Fact]
    public async Task ChiaveCambiataDuranteLaRichiesta_LaRispostaNonSiApplica()
    {
        var w = new World();
        w.Server.Answer = () => Grant(address: "10.66.0.9/32");
        w.Server.During = () =>
        {
            var p = VpnProfile.Load(w.Path);              // «Crea chiavi» nel pannello mentre la richiesta è in viaggio
            p.GenerateKeys();
            p.Save(w.Path);
        };

        Assert.Equal(VpnReconfirmChange.None, (await w.NextAsync()).Change);
        Assert.Equal("10.66.0.5/32", VpnProfile.Load(w.Path).Address);
    }

    // ── Windows, VPN integrata ────────────────────────────────────────────────────────────────

    private sealed class RecordingTunnel(TunnelState state) : IWireGuardTunnel
    {
        public List<string> Calls { get; } = [];
        public TunnelState Stato { get; private set; } = state;

        public void Accendi(WireGuardConfig config)
        {
            Calls.Add("accendi " + config.Address);
            Stato = TunnelState.Acceso;
        }

        public void Spegni()
        {
            Calls.Add("spegni");
            Stato = TunnelState.Spento;
        }
    }

    [Theory]
    [InlineData(TunnelState.Acceso)]
    [InlineData(TunnelState.InAvvio)]
    public async Task Windows_IndirizzoCambiato_IlTunnelAccesoSiRiaccendeColProfiloNuovo(TunnelState state)
    {
        var w = new World();
        w.Server.Answer = () => Grant(address: "10.66.0.9/32");
        var tunnel = new RecordingTunnel(state);

        var line = VpnReconfirmTunnel.Apply(await w.NextAsync(), tunnel);

        Assert.Equal(["spegni", "accendi 10.66.0.9/32"], tunnel.Calls);
        Assert.Contains("10.66.0.9", line);
    }

    [Fact]
    public async Task Windows_IndirizzoCambiato_TunnelSpento_RestaSpento()
    {
        var w = new World();
        w.Server.Answer = () => Grant(address: "10.66.0.9/32");
        var tunnel = new RecordingTunnel(TunnelState.Spento);

        Assert.Equal("", VpnReconfirmTunnel.Apply(await w.NextAsync(), tunnel));
        Assert.Empty(tunnel.Calls);                      // il profilo nuovo vale dalla prossima accensione
        Assert.Equal("10.66.0.9/32", VpnProfile.Load(w.Path).Address);
    }

    [Fact]
    public async Task Windows_SoloIlNomeONienteDiNuovo_IlTunnelNonSiTocca()
    {
        var w = new World();
        var tunnel = new RecordingTunnel(TunnelState.Acceso);
        Assert.Equal("", VpnReconfirmTunnel.Apply(await w.NextAsync(), tunnel));
        w.Server.Answer = () => Grant(name: "PC-AZIENDA-2");
        Assert.Equal("", VpnReconfirmTunnel.Apply(await w.NextAsync(), tunnel));
        Assert.Empty(tunnel.Calls);
    }

    // B: la richiesta deve arrivare al server anche quando il tunnel non porta niente (PC tolto, indirizzo cambiato).

    [Fact]
    public async Task AccountSullIndirizzoPubblico_LaRichiestaVaLi()
    {
        var w = new World();
        await w.NextAsync();
        Assert.Equal([null], w.Server.Servers);
        Assert.Empty(w.Log);
    }

    [Fact]
    public async Task AccountSullIndirizzoInterno_SiUsaQuelloPubblicoDelFileDiConfigurazione()
    {
        var w = new World { AccountUrl = "http://10.66.0.1:8787", SavedPublicUrl = "https://sync.example.com:8443" };
        w.Dns["sync.example.com"] = "203.0.113.20";

        await w.NextAsync();

        Assert.Equal(["https://sync.example.com:8443/"], w.Server.Servers);
    }

    [Fact]
    public async Task AccountSullIndirizzoInterno_SenzaFile_SiUsaQuelloDelCollegamentoViaHttps()
    {
        var w = new World { AccountUrl = "http://10.66.0.1:8787" };
        await w.NextAsync();
        Assert.Equal(["https://server.example.com:8443/"], w.Server.Servers); // dalla chiave Relay del profilo
    }

    [Fact]
    public async Task AccountSullIndirizzoInterno_SenzaRelay_SiUsaIlNomeDellEndpointSullaPorta8443()
    {
        var w = new World { AccountUrl = "http://10.66.0.1:8787" };
        var p = VpnProfile.Load(w.Path);
        p.Relay = "";
        p.Endpoint = "vpn.example.com:51820";
        p.Save(w.Path);
        w.Dns["vpn.example.com"] = "203.0.113.30";

        await w.NextAsync();

        Assert.Equal(["https://vpn.example.com:8443/"], w.Server.Servers);
    }

    [Fact]
    public async Task UnNomeCheStaNellaVpn_SiSalta_ESiPassaAlProssimo()
    {
        var w = new World { AccountUrl = "https://intranet.example.com:8443", SavedPublicUrl = "https://interno.example.com" };
        w.Dns["intranet.example.com"] = "10.66.0.1";
        w.Dns["interno.example.com"] = "10.66.0.1";

        await w.NextAsync();

        Assert.Equal(["https://server.example.com:8443/"], w.Server.Servers);
    }

    [Fact]
    public async Task AccountSullIndirizzoInterno_NessunIndirizzoPubblico_SiSaltaIlGiro_ConUnaRigaSola()
    {
        var w = new World { AccountUrl = "http://10.66.0.1:8787" };
        var p = VpnProfile.Load(w.Path);
        p.Relay = "";
        p.Endpoint = "10.66.0.1:51820";
        p.Save(w.Path);
        var before = w.File();

        Assert.Equal(VpnReconfirmChange.None, (await w.NextAsync()).Change);
        Assert.Equal(VpnReconfirmChange.None, (await w.NextAsync()).Change);

        Assert.Empty(w.Server.Requests);
        Assert.Contains("passa dalla VPN", Assert.Single(w.Log));
        Assert.Equal(before, w.File());
        Assert.Equal(T0.AddMinutes(31), w.Reconfirm.NextUtc); // e il giro dopo, come sempre
    }

    [Theory]
    [InlineData("0.0.0.0/0")]
    [InlineData("0.0.0.0/1, 128.0.0.0/1")]
    [InlineData("10.66.0.0/24, 0.0.0.0/0")]
    public async Task TuttoIlTrafficoDallaVpn_SiMandaAllIndirizzoDellAccount(string allowedIps)
    {
        // Nessun indirizzo resta fuori dal tunnel: si manda come tutto il resto, così a VPN spenta arriva (rischio scritto).
        var w = new World();
        w.SetAllowedIps(allowedIps);

        await w.NextAsync();

        Assert.Equal([null], w.Server.Servers);
        Assert.Empty(w.Log);
    }

    [Fact]
    public async Task UnNomeDellAccountCheNonSiRisolve_SiUsaQuello()
    {
        var w = new World { AccountUrl = "https://sconosciuto.example.com:8443" };
        await w.NextAsync();
        Assert.Equal([null], w.Server.Servers); // non si può dire che passi dalla VPN: se non risponde, si riprova
    }

    // A: la riconferma non dipende dal tunnel. Il giro di Windows la fa per prima e con un blocco di errori suo.

    [Fact]
    public async Task Windows_RicollegamentoCheFallisceAOgniGiro_LaRiconfermaParteLoStesso()
    {
        var w = new World();
        var reconnects = 0;
        var log = new List<string>();

        for (var seconds = 0; seconds <= 17 * 60; seconds += 60) // il timer della finestra, per 17 minuti
        {
            w.Now = T0.AddSeconds(seconds);
            await VpnWatchRound.RunAsync(async () => await w.Reconfirm.TickAsync(),
                () =>
                {
                    reconnects++;
                    throw new System.ComponentModel.Win32Exception(1060, "Il servizio specificato non esiste.");
                },
                log.Add);
        }

        Assert.Equal(18, reconnects);
        Assert.Equal(2, w.Server.Requests.Count);        // a 1 minuto e a 16
        Assert.Equal(T0.AddMinutes(31), w.Reconfirm.NextUtc);
        Assert.Equal(18, log.Count(l => l.StartsWith("Controllo periodico della VPN non riuscito", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Windows_UnErroreDellaRiconferma_NonFermaIlRicollegamento()
    {
        var reconnects = 0;
        var log = new List<string>();

        await VpnWatchRound.RunAsync(() => throw new IOException("disco pieno"), () =>
        {
            reconnects++;
            return Task.CompletedTask;
        }, log.Add);

        Assert.Equal(1, reconnects);
        Assert.Contains("disco pieno", Assert.Single(log));
    }
}

/// <summary>
/// La riconferma passa da <see cref="SyncService.RequestVpnAsync(string, string, string?, CancellationToken)"/>: il campo
/// <c>address</c> va nel corpo solo se c'è, e un 401 vuol dire un nuovo accesso e un solo nuovo tentativo.
/// </summary>
public sealed class VpnRiconfermaServerTests : IDisposable
{
    private const string Password = "frase segreta lunga";

    private readonly System.Net.HttpListener _listener;
    private readonly string _url;
    private readonly string _dir = Path.Combine(AppPaths.TestRoot!, "riconferma-server-" + Guid.NewGuid().ToString("N"));

    private int _logins;
    private readonly List<(string Token, string Body)> _posts = [];
    private readonly Queue<int> _statuses = new();

    public VpnRiconfermaServerTests()
    {
        Directory.CreateDirectory(_dir);
        (_listener, _url) = Start();
        _ = Task.Run(LoopAsync);
    }

    private static (System.Net.HttpListener, string) Start()
    {
        for (var attempt = 0; ; attempt++)
        {
            var probe = System.Net.Sockets.TcpListener.Create(0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var url = $"http://127.0.0.1:{port}/";
            var listener = new System.Net.HttpListener();
            listener.Prefixes.Add(url);
            try
            {
                listener.Start();
                return (listener, url);
            }
            catch (System.Net.HttpListenerException) when (attempt < 5)
            {
            }
        }
    }

    private async Task LoopAsync()
    {
        while (_listener.IsListening)
        {
            System.Net.HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch (Exception ex) when (ex is System.Net.HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            var path = ctx.Request.Url!.AbsolutePath;
            int status;
            string json;
            lock (_posts)
            {
                if (path == "/v1/login")
                {
                    _logins++;
                    status = 200;
                    json = JsonSerializer.Serialize(new { token = "token-" + _logins });
                }
                else if (path == "/v1/vpn/devices" && ctx.Request.HttpMethod == "POST")
                {
                    _posts.Add(((ctx.Request.Headers["Authorization"] ?? "").Replace("Bearer ", ""), body));
                    status = _statuses.Count > 0 ? _statuses.Dequeue() : 200;
                    json = status == 401
                        ? JsonSerializer.Serialize(new { error = "unauthorized", message = "Accesso scaduto." })
                        : JsonSerializer.Serialize(new
                        {
                            name = "PC-AZIENDA", address = "10.66.0.5/32", serverPublicKey = Key, endpoint = "server.example.com:51820",
                            allowedIPs = "10.66.0.0/24", dns = "10.66.0.1", persistentKeepalive = 25,
                        });
                }
                else
                {
                    status = 404;
                    json = "{\"error\":\"not_found\",\"message\":\"\"}";
                }
            }
            var bytes = Encoding.UTF8.GetBytes(json);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }
    }

    private static readonly string Key = WireGuardKeys.Generate().PublicKey;

    private async Task<SyncService> SignedInAsync()
    {
        var sync = new SyncService(Path.Combine(_dir, "sync.json"), 1000);
        await sync.SignInAsync(_url, "Utente", Password);
        return sync;
    }

    private static JsonElement Json(string body) => JsonDocument.Parse(body).RootElement;

    [Fact]
    public async Task IlCorpo_HaLIndirizzoSoloNellaRiconferma()
    {
        using var http = new SyncHttp(_url);
        await http.RequestVpnDeviceAsync("t", "PC-AZIENDA", Key);
        await http.RequestVpnDeviceAsync("t", "PC-AZIENDA", Key, "10.66.0.5");

        Assert.False(Json(_posts[0].Body).TryGetProperty("address", out _)); // chi chiamava prima manda quello di prima
        Assert.Equal("PC-AZIENDA", Json(_posts[0].Body).GetProperty("name").GetString());
        Assert.Equal("10.66.0.5", Json(_posts[1].Body).GetProperty("address").GetString());
        Assert.Equal(Key, Json(_posts[1].Body).GetProperty("publicKey").GetString());
    }

    [Fact]
    public async Task Con401_NuovoAccesso_EUnSoloNuovoTentativo()
    {
        using var sync = await SignedInAsync();
        Assert.Equal(1, _logins);
        _statuses.Enqueue(401);

        var grant = await sync.RequestVpnAsync("PC-AZIENDA", Key, "10.66.0.5");

        Assert.Equal("10.66.0.5/32", grant.Address);
        Assert.Equal(2, _logins);                        // un nuovo accesso
        Assert.Equal(2, _posts.Count);                   // e un solo nuovo tentativo, col token nuovo
        Assert.Equal(["token-1", "token-2"], _posts.Select(p => p.Token));
        Assert.All(_posts, p => Assert.Equal("10.66.0.5", Json(p.Body).GetProperty("address").GetString()));
    }

    [Fact]
    public async Task UnAltroIndirizzo_RichiestaENuovoAccessoVannoLi_EQuelloDellAccountResta()
    {
        using var sync = await SignedInAsync();
        sync.State.ServerUrl = "http://127.0.0.1:9/";    // l'indirizzo interno, dentro il tunnel morto: non si deve usare
        _statuses.Enqueue(401);

        var grant = await sync.RequestVpnAsync("PC-AZIENDA", Key, "10.66.0.5", _url);

        Assert.Equal("10.66.0.5/32", grant.Address);
        Assert.Equal(["token-1", "token-2"], _posts.Select(p => p.Token)); // il token dell'account vale anche lì
        Assert.Equal(2, _logins);                        // e dopo il 401 il nuovo accesso si fa lì
        Assert.Equal("http://127.0.0.1:9/", sync.State.ServerUrl);
    }

    [Fact]
    public async Task Con401AncheDopoIlNuovoAccesso_NonSiRiprovaAncora_ENonCambiaNiente()
    {
        using var sync = await SignedInAsync();
        var (path, before) = VpnRiconfermaTests.Registered();
        var file = File.ReadAllText(path);
        _statuses.Enqueue(401);
        _statuses.Enqueue(401);
        var log = new List<string>();
        var now = DateTime.UtcNow;
        var reconfirm = new VpnReconfirm(() => sync.SignedIn, (n, k, a, s, ct) => sync.RequestVpnAsync(n, k, a, s, ct), () => path,
            () => now, log.Add);
        now += VpnReconfirm.FirstDelay;

        var r = await reconfirm.TickAsync();

        Assert.Equal(VpnReconfirmChange.None, r.Change);
        Assert.Equal(2, _posts.Count);                   // il primo e un solo nuovo tentativo
        Assert.Equal(2, _logins);
        Assert.Equal(file, File.ReadAllText(path));
        Assert.Contains("unauthorized", Assert.Single(log));
        Assert.Equal(before.PublicKey, Json(_posts[0].Body).GetProperty("publicKey").GetString());
    }

    public void Dispose()
    {
        _listener.Stop();
        _listener.Close();
        try { Directory.Delete(_dir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
