using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using RdpManager.Core;
using RdpManager.Platform.Linux;

namespace RdpManager.Linux.Tests;

/// <summary>
/// Un server HTTP minimo su 127.0.0.1 per le prove di DNS-over-HTTPS: per ogni percorso uno stato, un eventuale
/// reindirizzamento e un testo.
/// </summary>
internal sealed class MiniDohServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Func<string, (int Status, string? Location, string Body)> _answer;

    public MiniDohServer(Func<string, (int Status, string? Location, string Body)> answer)
    {
        _answer = answer;
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = LoopAsync();
    }

    public int Port { get; }

    private async Task LoopAsync()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync();
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                return;
            }
            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var head = new StringBuilder();
                var buffer = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(buffer) == 1)
                    head.Append((char)buffer[0]);
                var path = head.ToString().Split(' ')[1].Split('?')[0];
                var (status, location, body) = _answer(path);
                var bytes = Encoding.UTF8.GetBytes(body);
                var response = $"HTTP/1.1 {status} Risposta\r\nContent-Type: application/dns-json\r\nContent-Length: {bytes.Length}\r\n"
                               + (location is null ? "" : $"Location: {location}\r\n") + "Connection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
                await stream.WriteAsync(bytes);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                // il client ha chiuso prima (risposta troppo grande): va bene
            }
        }
    }

    public void Dispose() => _listener.Stop();
}

/// <summary>Le richieste per 1.1.1.1 e 8.8.8.8 vanno al server locale: il resto del gestore è quello vero.</summary>
internal sealed class ToLocalHandler(int port, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.RequestUri = new UriBuilder(request.RequestUri!) { Scheme = Uri.UriSchemeHttp, Host = "127.0.0.1", Port = port }.Uri;
        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>Le aggiunte della revisione alla regola del nome del server (uguali a Windows e Android).</summary>
public class IndirizzoServerRevisioneTests
{
    private const string Name = "vpn.example.org";

    private static string SavedFile() => Path.Combine(AppPaths.TestRoot!, "indirizzi", Guid.NewGuid().ToString("N"), "indirizzi-server.txt");

    private static string Json(string ip) =>
        "{\"Status\":0,\"Answer\":[{\"name\":\"vpn.example.org\",\"type\":1,\"TTL\":300,\"data\":\"" + ip + "\"}]}";

    private static Task<IPAddress[]> NoNetwork(string host, CancellationToken ct) => throw new SocketException((int)SocketError.HostNotFound);

    private static Task<string> NoDoh(Uri query, CancellationToken ct) => throw new HttpRequestException("bloccato dal firewall");

    private static Func<string, CancellationToken, Task<IPAddress[]>> Network(string ip) =>
        (_, _) => Task.FromResult(new[] { IPAddress.Parse(ip) });

    // 1. Indirizzi accettabili ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("0.0.0.0", false, false)]
    [InlineData("0.255.255.255", false, false)]
    [InlineData("1.0.0.0", true, true)]
    [InlineData("9.255.255.255", true, true)]
    [InlineData("10.0.0.0", true, false)]
    [InlineData("10.255.255.255", true, false)]
    [InlineData("11.0.0.0", true, true)]
    [InlineData("100.63.255.255", true, true)]
    [InlineData("100.64.0.0", true, false)]
    [InlineData("100.127.255.255", true, false)]
    [InlineData("100.128.0.0", true, true)]
    [InlineData("126.255.255.255", true, true)]
    [InlineData("127.0.0.0", false, false)]
    [InlineData("127.0.0.1", false, false)]
    [InlineData("127.255.255.255", false, false)]
    [InlineData("128.0.0.0", true, true)]
    [InlineData("169.253.255.255", true, true)]
    [InlineData("169.254.0.0", true, false)]
    [InlineData("169.254.255.255", true, false)]
    [InlineData("169.255.0.0", true, true)]
    [InlineData("172.15.255.255", true, true)]
    [InlineData("172.16.0.0", true, false)]
    [InlineData("172.31.255.255", true, false)]
    [InlineData("172.32.0.0", true, true)]
    [InlineData("192.167.255.255", true, true)]
    [InlineData("192.168.0.0", true, false)]
    [InlineData("192.168.255.255", true, false)]
    [InlineData("192.169.0.0", true, true)]
    [InlineData("203.0.113.7", true, true)]
    [InlineData("223.255.255.255", true, true)]
    [InlineData("224.0.0.0", false, false)]
    [InlineData("239.255.255.255", false, false)]
    [InlineData("240.0.0.0", false, false)]
    [InlineData("255.255.255.255", false, false)]
    [InlineData("2001:db8::7", false, false)]
    public void IndirizziAccettabili_ConIBordiDegliIntervalli(string ip, bool usable, bool isPublic)
    {
        Assert.Equal(usable, VpnEndpointResolver.IsUsable(IPAddress.Parse(ip)));
        Assert.Equal(isPublic, VpnEndpointResolver.IsPublic(IPAddress.Parse(ip)));
        // DNS-over-HTTPS: solo i pubblici
        Assert.Equal(isPublic ? IPAddress.Parse(ip) : null, VpnEndpointResolver.FirstARecord(Json(ip)));
    }

    [Theory]
    [InlineData("192.168.50.10")]  // DNS interno
    [InlineData("10.20.30.40")]    // portale di un albergo
    [InlineData("172.16.0.1")]
    [InlineData("100.64.1.1")]
    public async Task UnPrivatoDalDnsDelSistema_SiUsaUnaVolta_MaNonSiSalvaENonSostituisceQuelloBuono(string ip)
    {
        var file = SavedFile();
        var good = new VpnEndpointResolver(file, Network("203.0.113.7"), NoDoh);
        good.Confirm(Name, IPAddress.Parse("203.0.113.7"));

        var hotel = new VpnEndpointResolver(file, Network(ip), NoDoh);
        var found = await hotel.ResolveAsync(Name);
        Assert.Equal(IPAddress.Parse(ip), found!.Address);  // per questa volta sì
        Assert.Equal(VpnAddressSource.Network, found.Source);
        hotel.Confirm(Name, IPAddress.Parse(ip));            // anche se il tunnel risponde
        Assert.Equal(["vpn.example.org 203.0.113.7"], File.ReadAllLines(file));
        Assert.Equal(IPAddress.Parse("203.0.113.7"), new VpnEndpointResolver(file, NoNetwork, NoDoh).Saved(Name));
    }

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("192.168.77.5")]
    [InlineData("127.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    public async Task UnIpSalvatoCheNonEPubblico_NonSiUsa(string ip)
    {
        var file = SavedFile();
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "vpn.example.org " + ip + "\naltro.example.org 203.0.113.40\n"); // cambiato a mano
        var resolver = new VpnEndpointResolver(file, NoNetwork, NoDoh);
        Assert.Null(resolver.Saved(Name));
        Assert.Null(await resolver.ResolveAsync(Name));
        Assert.Equal(IPAddress.Parse("203.0.113.40"), resolver.Saved("altro.example.org"));
    }

    // 2. 0.0.0.0 e 127.x valgono come «non risolto», anche per il relay ---------------------------------------------------

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("127.0.0.1")]
    [InlineData("127.1.2.3")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    public async Task UnDnsCheBlocca_ValeComeNonRisolto_SiPassaADoH(string blocked)
    {
        var resolver = new VpnEndpointResolver(SavedFile(), Network(blocked), (_, _) => Task.FromResult(Json("203.0.113.8")));
        var found = await resolver.ResolveAsync(Name);
        Assert.Equal(IPAddress.Parse("203.0.113.8"), found!.Address);
        Assert.Equal(VpnAddressSource.DnsOverHttps, found.Source);
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("127.0.0.1")]
    public async Task Relay_ConUnDnsCheBlocca_IlPonteNonVaMaiA0000(string blocked)
    {
        var resolver = new FakeEndpointResolver();
        var w = new FakeLinuxVpnWorld(resolver: resolver) { Route = new VpnRelayRoute(IPAddress.Parse(blocked)) };
        var cfg = FakeLinuxVpnWorld.Profile(alwaysHttps: true).ToConfig();

        // DNS-over-HTTPS (o IP salvato) risponde: il ponte va lì.
        resolver.Answer = (h, _) => FakeEndpointResolver.From(h, "203.0.113.8", VpnAddressSource.DnsOverHttps);
        Assert.True((await w.Vpn.ConnectAsync(cfg)).Success);
        Assert.Equal(IPAddress.Parse("203.0.113.8"), Assert.Single(w.Bridges).ServerIp);

        // Niente da nessuna parte: nessun ponte, mai verso l'indirizzo del DNS che blocca.
        resolver.Answer = (_, _) => null;
        var r = await w.Vpn.SwitchAsync(cfg, LinuxVpnPath.Relay);
        Assert.True(r.NameUnresolved);
        Assert.Single(w.Bridges);
        Assert.DoesNotContain(w.Bridges, b => b.ServerIp is { } ip && !VpnEndpointResolver.IsUsable(ip));
    }

    [Fact]
    public async Task Relay_UnProxyLocaleVero_VaBene()
    {
        var resolver = new FakeEndpointResolver { Answer = (_, _) => null };
        var w = new FakeLinuxVpnWorld(resolver: resolver)
        {
            Route = new VpnRelayRoute(null, new Uri("http://127.0.0.1:3128"), IPAddress.Loopback),
        };
        Assert.True((await w.Vpn.ConnectAsync(FakeLinuxVpnWorld.Profile(alwaysHttps: true).ToConfig())).Success);
        Assert.Null(Assert.Single(w.Bridges).ServerIp); // il ponte va al proxy, che risolve lui il nome
    }

    [Fact]
    public async Task Relay_ConUnIndirizzoFissoCheNonPortaANiente_NienteParte()
    {
        var w = new FakeLinuxVpnWorld(resolver: new FakeEndpointResolver()) { Route = new VpnRelayRoute(IPAddress.Any) };
        var cfg = FakeLinuxVpnWorld.Profile().ToConfig() with { Relay = "wss://0.0.0.0:8443/v1/vpn/relay" };
        Assert.True((await w.Vpn.ConnectAsync(cfg)).Success); // in UDP
        var r = await w.Vpn.SwitchAsync(cfg, LinuxVpnPath.Relay);
        Assert.True(r.RelayUnusable);
        Assert.Empty(w.Bridges);
    }

    // 3. Nessuna eccezione fa saltare un gradino ---------------------------------------------------------------------------

    [Theory]
    [InlineData("{\"Status\":1.5,\"Answer\":[{\"type\":1,\"data\":\"203.0.113.8\"}]}")]
    [InlineData("{\"Status\":1e20,\"Answer\":[{\"type\":1,\"data\":\"203.0.113.8\"}]}")]
    [InlineData("{\"Status\":\"0\",\"Answer\":[{\"type\":1,\"data\":\"203.0.113.8\"}]}")]
    [InlineData("{\"Status\":-1e400,\"Answer\":[{\"type\":1,\"data\":\"203.0.113.8\"}]}")]
    [InlineData("{\"Status\":0,\"Answer\":[{\"type\":1.5,\"data\":\"203.0.113.8\"}]}")]
    [InlineData("{\"Status\":0,\"Answer\":[{\"type\":1e20,\"data\":\"203.0.113.8\"}]}")]
    [InlineData("{\"Status\":0,\"Answer\":[{\"type\":\"1\",\"data\":\"203.0.113.8\"}]}")]
    [InlineData("{\"Status\":0,\"Answer\":[{\"type\":1,\"data\":203}]}")]
    [InlineData("{\"Status\":0,\"Answer\":[{\"type\":1,\"data\":\"203.0.113\"}]}")]      // sarebbe 203.0.0.113
    [InlineData("{\"Status\":0,\"Answer\":[{\"type\":1,\"data\":\"0313.0.113.8\"}]}")]   // ottale
    [InlineData("{\"Status\":0,\"Answer\":[{\"type\":1,\"data\":\"0xCB.0.113.8\"}]}")]   // esadecimale
    [InlineData("{\"Status\":0,\"Answer\":[{\"type\":1,\"data\":\" 203.0.113.8\"}]}")]
    [InlineData("{\"Status\":0,\"Answer\":[{\"type\":1,\"data\":\"3405803784\"}]}")]     // un numero solo
    [InlineData("{\"Status\":0,\"Answer\":{\"type\":1,\"data\":\"203.0.113.8\"}}")]
    [InlineData("{\"Status\":0,\"Answer\":[1,2,3]}")]
    [InlineData("[{\"Status\":0}]")]
    [InlineData("{\"Status\":0,\"Answer\":[{\"type\":1,\"data\":\"203.0.113.8\"}]")]
    [InlineData("non è json")]
    [InlineData("")]
    public void RisposteStrane_NessunaEccezione(string json) => Assert.Null(VpnEndpointResolver.FirstARecord(json));

    [Fact]
    public void RispostaAnnidataTroppo_NessunaEccezione()
        => Assert.Null(VpnEndpointResolver.FirstARecord(new string('[', 5000) + new string(']', 5000)));

    public static TheoryData<int> Errors => new() { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 };

    private static Exception Error(int which) => which switch
    {
        0 => new SocketException((int)SocketError.TryAgain),
        1 => new ArgumentException("nome non valido"),
        2 => new ArgumentOutOfRangeException("hostName", "nome troppo lungo"),
        3 => new FormatException("numero strano"),
        4 => new UriFormatException("indirizzo troppo lungo"),
        5 => new IOException("rete giù"),
        6 => new InvalidOperationException("stato strano"),
        7 => new NotSupportedException("non supportato"),
        8 => new TimeoutException("tempo scaduto"),
        _ => new System.Text.Json.JsonException("JSON rotto"),
    };

    [Theory]
    [MemberData(nameof(Errors))]
    public async Task UnErroreQualsiasi_DellaReteODelDoH_PortaAllIpSalvato(int which)
    {
        var file = SavedFile();
        new VpnEndpointResolver(file).Confirm(Name, IPAddress.Parse("203.0.113.11"));
        var resolver = new VpnEndpointResolver(file, (_, _) => throw Error(which), (_, _) => throw Error(which));
        var found = await resolver.ResolveAsync(Name);
        Assert.Equal(VpnAddressSource.Saved, found!.Source);

        // anche se l'errore arriva dopo, dentro il task
        resolver = new VpnEndpointResolver(file, (_, _) => Task.FromException<IPAddress[]>(Error(which)),
            (_, _) => Task.FromException<string>(Error(which)));
        Assert.Equal(VpnAddressSource.Saved, (await resolver.ResolveAsync(Name))!.Source);
    }

    [Theory]
    [InlineData(253, true)]
    [InlineData(254, false)]
    [InlineData(300, false)]
    [InlineData(100_000, false)]
    public async Task UnNomeLunghissimo_VaDirettoAlGradinoDellIpSalvato_ENonRovinaIlFile(int length, bool asksOutside)
    {
        var name = new string('a', length - ".example.org".Length) + ".example.org";
        var file = SavedFile();
        new VpnEndpointResolver(file).Confirm(Name, IPAddress.Parse("203.0.113.12"));
        var asked = 0;
        var resolver = new VpnEndpointResolver(file,
            (_, _) => { Interlocked.Increment(ref asked); return Task.FromException<IPAddress[]>(new ArgumentOutOfRangeException("hostName")); },
            (_, _) => { Interlocked.Increment(ref asked); return Task.FromException<string>(new UriFormatException("troppo lungo")); });

        Assert.Null(await resolver.ResolveAsync(name));       // nessuna eccezione, e per un nome così non c'è un IP salvato
        resolver.Confirm(name, IPAddress.Parse("203.0.113.12"));
        var found = await resolver.ResolveAsync(name);
        Assert.Equal(asksOutside, asked > 0);
        if (asksOutside)
            Assert.Equal(VpnAddressSource.Saved, found!.Source);  // 253 caratteri: si salva e si ritrova
        else
            Assert.Null(found);                                  // più lunghi: non si salvano, il file resta com'era
        Assert.Equal(IPAddress.Parse("203.0.113.12"), resolver.Saved(Name));
        Assert.True(new FileInfo(file).Length < 1024);
    }

    [Theory]
    [InlineData("vpn..example.org")]
    [InlineData("-vpn.example.org")]
    [InlineData("vpn_x.example.org")]
    [InlineData("vpn.exämple.org")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.example.org")] // etichetta di 64 caratteri
    [InlineData("vpn.example.org/../x")]
    public async Task UnNomeNonValido_PassaAllIpSalvato_ColClientVero(string name)
    {
        var file = SavedFile();
        new VpnEndpointResolver(file).Confirm(name, IPAddress.Parse("203.0.113.13"));
        // il DNS del sistema rifiuta il nome; DNS-over-HTTPS col client vero, che riceve un errore
        using var server = new MiniDohServer(_ => (500, null, ""));
        using var client = VpnEndpointResolver.CreateDohClient(new ToLocalHandler(server.Port, new SocketsHttpHandler { UseProxy = false }));
        var resolver = new VpnEndpointResolver(file, (_, _) => throw new ArgumentException("nome non valido"),
            (q, ct) => VpnEndpointResolver.FetchAsync(client, q, ct));
        var found = await resolver.ResolveAsync(name);
        Assert.Equal(IPAddress.Parse("203.0.113.13"), found!.Address);
        Assert.Equal(VpnAddressSource.Saved, found.Source);
    }

    [Fact]
    public async Task UnNomeConSpaziOCaratteriDiControllo_NessunaEccezione_ENonSiScrive()
    {
        var file = SavedFile();
        var resolver = new VpnEndpointResolver(file, NoNetwork, NoDoh);
        resolver.Confirm(Name, IPAddress.Parse("203.0.113.12"));
        foreach (var name in new[] { "vpn example.org", "vpn\u0000.example.org", "vpn.example.org\naltro.example.org 203.0.113.66", "\u0001" })
        {
            Assert.Null(await resolver.ResolveAsync(name));
            resolver.Confirm(name, IPAddress.Parse("203.0.113.66"));
        }
        Assert.Equal(["vpn.example.org 203.0.113.12"], File.ReadAllLines(file));
    }

    public static TheoryData<byte[]> RuinedFiles => new()
    {
        Encoding.UTF8.GetBytes("vpn.example.org\n"),
        Encoding.UTF8.GetBytes("vpn.example.org 203.0.113\n"),
        Encoding.UTF8.GetBytes("vpn.example.org 0313.0.113.7\n"),
        Encoding.UTF8.GetBytes("vpn.example.org 203.0.113.7 in più\n"),
        Encoding.UTF8.GetBytes("{\"vpn.example.org\":\"203.0.113.7\"}"),
        new byte[] { 0xFF, 0xFE, 0x00, 0x00, 0xC3, 0x28, 0x0A, 0x00 },
        Encoding.UTF8.GetBytes(new string('x', VpnEndpointResolver.MaxSavedFileBytes) + "\nvpn.example.org 203.0.113.7\n"),
        Array.Empty<byte>(),
    };

    [Theory]
    [MemberData(nameof(RuinedFiles))]
    public async Task UnFileSalvatoRovinato_ValeComeVuoto_EPoiSiRiscrive(byte[] content)
    {
        var file = SavedFile();
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, content);
        var resolver = new VpnEndpointResolver(file, NoNetwork, NoDoh);
        Assert.Null(resolver.Saved(Name));
        Assert.Null(await resolver.ResolveAsync(Name));

        resolver.Confirm(Name, IPAddress.Parse("203.0.113.14"));
        Assert.Equal(IPAddress.Parse("203.0.113.14"), new VpnEndpointResolver(file, NoNetwork, NoDoh).Saved(Name));
    }

    [Fact]
    public async Task LeggereESalvare_NonLancianoMai()
    {
        // Il file è in realtà una cartella; un percorso impossibile; argomenti vuoti.
        var folder = Path.Combine(AppPaths.TestRoot!, "indirizzi", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(folder, "indirizzi-server.txt"));
        foreach (var path in new[] { Path.Combine(folder, "indirizzi-server.txt"), Path.Combine(folder, "a\0b", "x.txt"), Path.Combine(folder, new string('z', 5000)) })
        {
            var resolver = new VpnEndpointResolver(path, NoNetwork, NoDoh);
            Assert.Null(resolver.Saved(Name));
            resolver.Confirm(Name, IPAddress.Parse("203.0.113.15"));
            Assert.Null(await resolver.ResolveAsync(Name));
        }
        var ok = new VpnEndpointResolver(SavedFile(), NoNetwork, NoDoh);
        ok.Confirm("", IPAddress.Parse("203.0.113.15"));
        ok.Confirm(Name, null!);
        ok.Confirm("203.0.113.16", IPAddress.Parse("203.0.113.15")); // un IP non è un nome da salvare
        Assert.Null(ok.Saved(""));
        Assert.Null(await ok.ResolveAsync(""));
        Assert.Empty(Directory.GetFiles(folder, "*.tmp", SearchOption.AllDirectories));
    }

    // 4. Risposta di DNS-over-HTTPS: al massimo 64 KB, nessun reindirizzamento --------------------------------------------

    [Fact]
    public void ClientDoH_64KbENessunReindirizzamento()
    {
        using var handler = VpnEndpointResolver.CreateDohHandler();
        Assert.False(handler.AllowAutoRedirect);
        using var client = VpnEndpointResolver.CreateDohClient(new SocketsHttpHandler());
        Assert.Equal(64 * 1024, client.MaxResponseContentBufferSize);
        Assert.Equal(64 * 1024, VpnEndpointResolver.MaxResponseBytes);
    }

    private static async Task<VpnResolvedAddress?> AskLocal(MiniDohServer server, SocketsHttpHandler inner)
    {
        inner.UseProxy = false;
        using var client = VpnEndpointResolver.CreateDohClient(new ToLocalHandler(server.Port, inner));
        var resolver = new VpnEndpointResolver(SavedFile(), NoNetwork, (q, ct) => VpnEndpointResolver.FetchAsync(client, q, ct));
        return await resolver.ResolveAsync(Name);
    }

    [Fact]
    public async Task DoH_UnReindirizzamentoNonSiSegue()
    {
        using var server = new MiniDohServer(path => path == "/altro"
            ? (200, null, Json("203.0.113.20"))
            : (302, "/altro", ""));
        Assert.Null(await AskLocal(server, VpnEndpointResolver.CreateDohHandler()));
        // la prova vede la differenza: un gestore che segue i reindirizzamenti avrebbe preso l'indirizzo
        Assert.Equal(IPAddress.Parse("203.0.113.20"), (await AskLocal(server, new SocketsHttpHandler { AllowAutoRedirect = true }))!.Address);
    }

    [Fact]
    public async Task DoH_UnaRispostaOltre64KbNonSiLegge()
    {
        static string Padded(int size)
        {
            var start = "{\"Status\":0,\"Pad\":\"";
            var end = "\",\"Answer\":[{\"name\":\"vpn.example.org\",\"type\":1,\"data\":\"203.0.113.21\"}]}";
            return start + new string('x', size - start.Length - end.Length) + end;
        }
        using (var big = new MiniDohServer(_ => (200, null, Padded(100 * 1024))))
            Assert.Null(await AskLocal(big, VpnEndpointResolver.CreateDohHandler()));
        using (var fits = new MiniDohServer(_ => (200, null, Padded(60 * 1024))))
            Assert.Equal(IPAddress.Parse("203.0.113.21"), (await AskLocal(fits, VpnEndpointResolver.CreateDohHandler()))!.Address);
    }

    // 5. Salvataggio atomico ------------------------------------------------------------------------------------------------

    [Fact]
    public void Salvataggio_FileGiusto_NessunTemporaneo_SoloDelProprietario()
    {
        var file = SavedFile();
        var resolver = new VpnEndpointResolver(file, NoNetwork, NoDoh);
        resolver.Confirm(Name, IPAddress.Parse("203.0.113.7"));
        resolver.Confirm("altro.example.org", IPAddress.Parse("198.51.100.20"));
        Assert.Equal(["altro.example.org 198.51.100.20", "vpn.example.org 203.0.113.7"], File.ReadAllLines(file));
        Assert.Equal([file], Directory.GetFiles(Path.GetDirectoryName(file)!));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
    }

    [Fact]
    public void Salvataggio_CheNonRiesce_NonLasciaTemporanei()
    {
        var file = SavedFile();
        Directory.CreateDirectory(file); // al posto del file c'è una cartella: la rinomina non riesce
        new VpnEndpointResolver(file, NoNetwork, NoDoh).Confirm(Name, IPAddress.Parse("203.0.113.7"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp"));
    }

    [Fact]
    public async Task Salvataggio_DaTanteParti_IlFileRestaIntero()
    {
        var file = SavedFile();
        await Parallel.ForEachAsync(Enumerable.Range(0, 40), async (i, _) =>
        {
            await Task.Yield();
            new VpnEndpointResolver(file, NoNetwork, NoDoh).Confirm($"pc{i % 8}.example.org", IPAddress.Parse($"203.0.113.{100 + i}"));
        });
        var lines = File.ReadAllLines(file);
        Assert.Equal(8, lines.Length);
        Assert.All(lines, l => Assert.Matches(@"^pc\d\.example\.org 203\.0\.113\.\d+$", l));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp"));
    }

    // 6. Attesa: al massimo circa 7 s per tutta la ricerca, nomi insieme, arresto che risponde -----------------------------

    [Fact]
    public void TempiMassimi()
    {
        Assert.Equal(TimeSpan.FromSeconds(3), VpnEndpointResolver.NetworkTimeout);
        Assert.Equal(TimeSpan.FromSeconds(3), VpnEndpointResolver.DohTimeout);
        Assert.Equal(TimeSpan.FromSeconds(7), VpnEndpointResolver.LookupBudget);
        Assert.Equal(TimeSpan.FromSeconds(7), LinuxWireGuard.LookupBudget);
    }

    private static readonly Func<string, bool, CancellationToken, Task<VpnResolvedAddress?>> Never =
        (_, _, _) => new TaskCompletionSource<VpnResolvedAddress?>().Task; // non finisce mai e non ascolta il token

    [Fact]
    public async Task UdpERelaySenzaRisposta_InTuttoUnSoloTempoMassimo()
    {
        var resolver = new FakeEndpointResolver { AnswerAsync = Never };
        var w = new FakeLinuxVpnWorld(resolver: resolver, lookupBudget: TimeSpan.FromSeconds(1)) { Route = VpnRelayRoute.Unknown };
        var cfg = FakeLinuxVpnWorld.Profile().ToConfig() with { Relay = "wss://sync.example.com:8443/v1/vpn/relay" };

        var watch = Stopwatch.StartNew();
        var r = await w.Vpn.ConnectAsync(cfg);                      // UDP, poi il relay col suo nome
        Assert.True(r.NameUnresolved);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1.8), watch.Elapsed.ToString()); // uno dopo l'altro sarebbero 2 s
        Assert.Contains((Name, true), resolver.Asked);
        Assert.Contains(("sync.example.com", false), resolver.Asked);
        Assert.Empty(w.Bridges);
    }

    [Fact]
    public async Task INomiDelGiroSiCercanoInsieme()
    {
        // Ognuno risponde solo quando è partito anche l'altro: uno dopo l'altro non finirebbero (e scadrebbe il tempo).
        var udpStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var relayStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new FakeEndpointResolver
        {
            AnswerAsync = async (host, _, _) =>
            {
                if (host == Name)
                {
                    udpStarted.TrySetResult();
                    await relayStarted.Task;
                    return null;                                     // il DNS filtra il nome del tunnel
                }
                relayStarted.TrySetResult();
                await udpStarted.Task;
                return FakeEndpointResolver.From(host, "203.0.113.30", VpnAddressSource.DnsOverHttps);
            },
        };
        var w = new FakeLinuxVpnWorld(resolver: resolver, lookupBudget: TimeSpan.FromSeconds(5)) { Route = VpnRelayRoute.Unknown };
        var cfg = FakeLinuxVpnWorld.Profile().ToConfig() with { Relay = "wss://sync.example.com:8443/v1/vpn/relay" };

        var watch = Stopwatch.StartNew();
        var r = await w.Vpn.ConnectAsync(cfg);
        Assert.True(r.Success, r.Message);
        Assert.Contains("via HTTPS", r.Message);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), watch.Elapsed.ToString());
        Assert.Equal(IPAddress.Parse("203.0.113.30"), Assert.Single(w.Bridges).ServerIp);
    }

    [Fact]
    public async Task UnControlloDelSupervisore_NonAspettaPiuDelTempoMassimo()
    {
        var resolver = new FakeEndpointResolver();
        var w = new FakeLinuxVpnWorld(resolver: resolver, lookupBudget: TimeSpan.FromSeconds(1))
        {
            Works = _ => false, Route = VpnRelayRoute.Unknown,
        };
        var auto = w.Auto(FakeLinuxVpnWorld.Profile());
        await auto.TickAsync();                                     // acceso in UDP
        resolver.AnswerAsync = Never;                               // poi il DNS non risponde più

        var longest = TimeSpan.Zero;
        while (w.Now <= FakeLinuxVpnWorld.Start.AddSeconds(120))
        {
            w.Now += auto.NextCheck;
            var watch = Stopwatch.StartNew();
            await auto.TickAsync();
            longest = watch.Elapsed > longest ? watch.Elapsed : longest;
        }
        Assert.True(longest < TimeSpan.FromSeconds(1.8), longest.ToString()); // UDP e relay nello stesso controllo: 1 s in tutto
        Assert.Contains(w.Log, l => l.Contains("non trovo l'indirizzo del server"));
        Assert.Empty(w.Bridges);
        Assert.Equal(["203.0.113.7:51820"], w.Endpoints);
    }

    [Fact]
    public async Task LArrestoDelProgramma_NonAspettaLaRicerca()
    {
        var resolver = new FakeEndpointResolver { AnswerAsync = Never };
        var w = new FakeLinuxVpnWorld(resolver: resolver);         // tempo massimo vero: 7 s
        using var shutdown = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => w.Vpn.ConnectAsync(FakeLinuxVpnWorld.Profile().ToConfig(), shutdown.Token));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());

        // e il supervisore lo stesso
        using var shutdown2 = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        watch.Restart();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => w.Auto(FakeLinuxVpnWorld.Profile()).TickAsync(shutdown2.Token));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
    }

    [Fact]
    public async Task IlRisolutoreVero_SiFermaSubitoAllArresto()
    {
        var resolver = new VpnEndpointResolver(SavedFile(),
            (_, _) => new TaskCompletionSource<IPAddress[]>().Task, (_, _) => new TaskCompletionSource<string>().Task);
        using var shutdown = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolver.ResolveAsync(Name, true, shutdown.Token));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
    }
}
