using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RdpmSync;

namespace RdpmSync.Tests;

/// <summary>WireGuard finto per il relay: un socket UDP su 127.0.0.1 che riceve i pacchetti inoltrati e può rispondere.</summary>
internal sealed class UdpWireGuard : IDisposable
{
    public UdpWireGuard(int port = 0) => Udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));

    public UdpClient Udp { get; }
    public int Port => ((IPEndPoint)Udp.Client.LocalEndPoint!).Port;

    public async Task<UdpReceiveResult> ReceiveAsync(int ms = 5000)
    {
        using var cts = new CancellationTokenSource(ms);
        return await Udp.ReceiveAsync(cts.Token);
    }

    /// <summary>Vero se in <paramref name="ms"/> millisecondi non arriva nessun datagramma.</summary>
    public async Task<bool> NothingArrivesAsync(int ms = 500)
    {
        try
        {
            await ReceiveAsync(ms);
            return false;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
    }

    public Task SendAsync(byte[] data, IPEndPoint to) => Udp.SendAsync(data, to).AsTask();

    public void Dispose() => Udp.Dispose();
}

public class VpnRelayTests
{
    private const string ServerKey = "c2VydmVyLXB1YmxpYy1rZXktMzItYnl0ZXMtLi4uLi4=";

    private static TestServer Server(UdpWireGuard wg, Action<SyncOptions>? configure = null) =>
        new(o =>
        {
            o.VpnServerPublicKey = ServerKey;
            o.VpnEndpoint = "vpn.example.com:51820";
            o.VpnRelayTarget = $"127.0.0.1:{wg.Port}";
            configure?.Invoke(o);
        }, wireGuard: new FakeWireGuard());

    private static Uri RelayUri(TestServer s) => new UriBuilder(s.Http.BaseAddress!) { Scheme = "ws", Path = VpnRelay.Path }.Uri;

    private static CancellationToken Timeout(int seconds = 5) => new CancellationTokenSource(TimeSpan.FromSeconds(seconds)).Token;

    private static async Task<ClientWebSocket> ConnectAsync(TestServer s, string? forwardedFor = null)
    {
        var ws = new ClientWebSocket();
        ws.Options.AddSubProtocol(VpnRelay.SubProtocol);
        ws.Options.KeepAliveInterval = TimeSpan.Zero;
        if (forwardedFor is not null)
            ws.Options.SetRequestHeader("X-Forwarded-For", forwardedFor);
        try
        {
            await ws.ConnectAsync(RelayUri(s), Timeout(10));
        }
        catch
        {
            ws.Dispose();
            throw;
        }
        return ws;
    }

    /// <summary>Stato HTTP con cui il server rifiuta l'apertura del WebSocket, come lo vede un client; null se accetta.</summary>
    private static async Task<int?> RefusalAsync(TestServer s, string? protocol = VpnRelay.SubProtocol, string? forwardedFor = null)
    {
        using var ws = new ClientWebSocket();
        ws.Options.CollectHttpResponseDetails = true;
        if (protocol is not null)
            ws.Options.AddSubProtocol(protocol);
        if (forwardedFor is not null)
            ws.Options.SetRequestHeader("X-Forwarded-For", forwardedFor);
        try
        {
            await ws.ConnectAsync(RelayUri(s), Timeout(10));
            return null;
        }
        catch (WebSocketException)
        {
            return (int)ws.HttpStatusCode;
        }
    }

    /// <summary>Richiesta di upgrade WebSocket fatta con HttpClient, per leggere il corpo JSON della risposta di rifiuto.</summary>
    private static Task<HttpResponseMessage> UpgradeRequestAsync(TestServer s, string? protocol = VpnRelay.SubProtocol, string? forwardedFor = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, VpnRelay.Path);
        req.Headers.Connection.Add("Upgrade");
        req.Headers.Upgrade.Add(new ProductHeaderValue("websocket"));
        req.Headers.TryAddWithoutValidation("Sec-WebSocket-Version", "13");
        req.Headers.TryAddWithoutValidation("Sec-WebSocket-Key", Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)));
        if (protocol is not null)
            req.Headers.TryAddWithoutValidation("Sec-WebSocket-Protocol", protocol);
        if (forwardedFor is not null)
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        return s.Http.SendAsync(req);
    }

    private static async Task<string?> ErrorCode(HttpResponseMessage r) =>
        (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();

    private static Task SendAsync(ClientWebSocket ws, byte[] data, WebSocketMessageType type = WebSocketMessageType.Binary) =>
        ws.SendAsync(data, type, true, Timeout());

    /// <summary>Un messaggio intero (anche se arriva in più pezzi), oppure la chiusura con il suo codice.</summary>
    private static async Task<(WebSocketMessageType Type, byte[] Data, WebSocketCloseStatus? Close)> ReceiveAsync(ClientWebSocket ws, int seconds = 5)
    {
        var ct = Timeout(seconds);
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await ws.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close)
                return (r.MessageType, [], r.CloseStatus);
            ms.Write(buffer, 0, r.Count);
            if (r.EndOfMessage)
                return (r.MessageType, ms.ToArray(), null);
        }
    }

    private static byte[] Bytes(string s) => Encoding.UTF8.GetBytes(s);

    private static async Task<bool> EventuallyAsync(Func<bool> condition, int seconds = 5)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (condition())
                return true;
            await Task.Delay(50);
        }
        return condition();
    }

    [Fact]
    public async Task Health_dice_che_il_server_ha_il_relay()
    {
        using var wg = new UdpWireGuard();
        await using var s = Server(wg);
        var j = await s.Http.GetFromJsonAsync<JsonElement>("/health");
        Assert.True(j.GetProperty("relay").GetBoolean());
        Assert.Equal("ok", j.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Inoltra_i_pacchetti_nei_due_sensi_e_conferma_il_sottoprotocollo()
    {
        using var wg = new UdpWireGuard();
        await using var s = Server(wg);
        using var ws = await ConnectAsync(s);
        Assert.Equal(VpnRelay.SubProtocol, ws.SubProtocol);

        // Dal client a WireGuard: un messaggio = un datagramma, uguale byte per byte.
        var handshake = RandomNumberGenerator.GetBytes(148);
        await SendAsync(ws, handshake);
        var got = await wg.ReceiveAsync();
        Assert.Equal(handshake, got.Buffer);
        Assert.Equal(IPAddress.Loopback, got.RemoteEndPoint.Address); // WireGuard vede il PC come 127.0.0.1:<porta>

        // Da WireGuard al client: ogni datagramma diventa un messaggio binario.
        var reply = RandomNumberGenerator.GetBytes(92);
        await wg.SendAsync(reply, got.RemoteEndPoint);
        var m = await ReceiveAsync(ws);
        Assert.Equal(WebSocketMessageType.Binary, m.Type);
        Assert.Equal(reply, m.Data);

        // Un datagramma che WireGuard manda da solo (keepalive) arriva lo stesso.
        var keepalive = RandomNumberGenerator.GetBytes(32);
        await wg.SendAsync(keepalive, got.RemoteEndPoint);
        Assert.Equal(keepalive, (await ReceiveAsync(ws)).Data);

        // 2048 byte è il massimo e passa intero; un messaggio vuoto non diventa un datagramma.
        await SendAsync(ws, []);
        var max = RandomNumberGenerator.GetBytes(VpnRelay.MaxMessageBytes);
        await SendAsync(ws, max);
        var big = await wg.ReceiveAsync();
        Assert.Equal(max, big.Buffer);
        Assert.Equal(got.RemoteEndPoint, big.RemoteEndPoint); // stessa connessione = stesso socket UDP

        // Il client chiude: il server conferma la chiusura.
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Timeout());
        Assert.Equal(WebSocketState.Closed, ws.State);
    }

    [Fact]
    public async Task Un_messaggio_in_piu_pezzi_diventa_un_solo_datagramma()
    {
        using var wg = new UdpWireGuard();
        await using var s = Server(wg);
        using var ws = await ConnectAsync(s);
        var data = RandomNumberGenerator.GetBytes(2000);
        await ws.SendAsync(data.AsMemory(0, 700), WebSocketMessageType.Binary, false, Timeout());
        await ws.SendAsync(data.AsMemory(700), WebSocketMessageType.Binary, true, Timeout());
        Assert.Equal(data, (await wg.ReceiveAsync()).Buffer);
        Assert.True(await wg.NothingArrivesAsync(200));
    }

    [Fact]
    public async Task Il_limite_del_corpo_delle_richieste_non_vale_per_il_relay()
    {
        using var wg = new UdpWireGuard();
        // Limite di Kestrel per il corpo delle richieste: 16 KiB in base64 più 16 KiB, circa 38 KB. Il tunnel ne fa passare
        // molti di più.
        await using var s = Server(wg, o => o.MaxDocumentBytes = 16 * 1024);
        using var ws = await ConnectAsync(s);
        for (int i = 0; i < 40; i++)
        {
            var packet = RandomNumberGenerator.GetBytes(2000);
            await SendAsync(ws, packet);
            Assert.Equal(packet, (await wg.ReceiveAsync()).Buffer);
        }
        Assert.Equal(WebSocketState.Open, ws.State);
    }

    [Fact]
    public async Task Se_WireGuard_non_e_in_ascolto_i_pacchetti_si_perdono_ma_il_collegamento_resta()
    {
        int port;
        using (var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        await using var s = new TestServer(o =>
        {
            o.VpnServerPublicKey = ServerKey;
            o.VpnRelayTarget = $"127.0.0.1:{port}";
        }, wireGuard: new FakeWireGuard());
        using var ws = await ConnectAsync(s);

        // Nessuno sulla porta (WireGuard si sta riavviando): arrivano errori ICMP, i pacchetti si perdono.
        for (int i = 0; i < 3; i++)
        {
            await SendAsync(ws, Bytes("perso"));
            await Task.Delay(100);
        }
        Assert.Equal(WebSocketState.Open, ws.State);

        // WireGuard torna: i pacchetti passano di nuovo, nei due sensi.
        using var wg = new UdpWireGuard(port);
        await SendAsync(ws, Bytes("arriva"));
        var d = await wg.ReceiveAsync();
        Assert.Equal("arriva", Encoding.UTF8.GetString(d.Buffer));
        await wg.SendAsync(Bytes("risposta"), d.RemoteEndPoint);
        Assert.Equal("risposta", Encoding.UTF8.GetString((await ReceiveAsync(ws)).Data));
    }

    [Fact]
    public async Task Ogni_connessione_ha_il_suo_socket_e_le_risposte_tornano_a_chi_le_aspetta()
    {
        using var wg = new UdpWireGuard();
        await using var s = Server(wg);
        var clients = new List<ClientWebSocket>();
        try
        {
            for (int i = 0; i < 3; i++)
                clients.Add(await ConnectAsync(s));
            await Task.WhenAll(clients.Select((c, i) => SendAsync(c, Bytes($"pc-{i}"))));

            var from = new Dictionary<string, IPEndPoint>();
            for (int i = 0; i < 3; i++)
            {
                var d = await wg.ReceiveAsync();
                from[Encoding.UTF8.GetString(d.Buffer)] = d.RemoteEndPoint;
            }
            Assert.Equal(3, from.Values.Select(e => e.Port).Distinct().Count());

            foreach (var (text, endpoint) in from)
                await wg.SendAsync(Bytes("risposta-" + text), endpoint);
            for (int i = 0; i < 3; i++)
                Assert.Equal($"risposta-pc-{i}", Encoding.UTF8.GetString((await ReceiveAsync(clients[i])).Data));
        }
        finally
        {
            clients.ForEach(c => c.Dispose());
        }
    }

    [Fact]
    public async Task Una_richiesta_che_non_e_websocket_riceve_400_websocket_required()
    {
        using var wg = new UdpWireGuard();
        await using var s = Server(wg);
        var r = await s.Http.GetAsync(VpnRelay.Path);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("websocket_required", await ErrorCode(r));
    }

    [Fact]
    public async Task Senza_il_sottoprotocollo_riceve_400_relay_protocol()
    {
        using var wg = new UdpWireGuard();
        await using var s = Server(wg);

        var none = await UpgradeRequestAsync(s, protocol: null);
        Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
        Assert.Equal("relay_protocol", await ErrorCode(none));

        var other = await UpgradeRequestAsync(s, protocol: "marshmellovpn-relay.2");
        Assert.Equal(HttpStatusCode.BadRequest, other.StatusCode);
        Assert.Equal("relay_protocol", await ErrorCode(other));

        Assert.Equal(400, await RefusalAsync(s, protocol: null)); // così lo vede un client WebSocket
        Assert.True(await wg.NothingArrivesAsync(200));
    }

    [Fact]
    public async Task Con_la_VPN_spenta_riceve_503_vpn_disabled()
    {
        using var wg = new UdpWireGuard();
        await using var s = new TestServer(o => o.VpnRelayTarget = $"127.0.0.1:{wg.Port}"); // niente WireGuard né chiave del server
        var r = await UpgradeRequestAsync(s);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.Equal("vpn_disabled", await ErrorCode(r));
        Assert.Equal(503, await RefusalAsync(s));
    }

    [Fact]
    public async Task Al_massimo_8_collegamenti_per_indirizzo_del_cliente()
    {
        using var wg = new UdpWireGuard();
        await using var s = Server(wg);
        var clients = new List<ClientWebSocket>();
        try
        {
            for (int i = 0; i < VpnRelay.MaxConnectionsPerClient; i++)
                clients.Add(await ConnectAsync(s));

            var busy = await UpgradeRequestAsync(s);
            Assert.Equal((HttpStatusCode)429, busy.StatusCode);
            Assert.Equal("relay_busy", await ErrorCode(busy));
            Assert.Equal(429, await RefusalAsync(s));

            // Un altro cliente (dietro il proxy: X-Forwarded-For da loopback) entra lo stesso.
            clients.Add(await ConnectAsync(s, forwardedFor: "203.0.113.50"));

            // Chiuso un collegamento, il posto si libera.
            await clients[0].CloseAsync(WebSocketCloseStatus.NormalClosure, "", Timeout());
            ClientWebSocket? again = null;
            for (int i = 0; i < 50 && again is null; i++)
            {
                try { again = await ConnectAsync(s); }
                catch (WebSocketException) { await Task.Delay(100); }
            }
            Assert.NotNull(again);
            clients.Add(again!);
        }
        finally
        {
            clients.ForEach(c => c.Dispose());
        }
    }

    [Fact]
    public async Task Al_massimo_64_collegamenti_in_tutto()
    {
        using var wg = new UdpWireGuard();
        await using var s = Server(wg);
        var clients = new List<ClientWebSocket>();
        try
        {
            for (int ip = 1; clients.Count < VpnRelay.MaxConnections; ip++)
                for (int i = 0; i < VpnRelay.MaxConnectionsPerClient && clients.Count < VpnRelay.MaxConnections; i++)
                    clients.Add(await ConnectAsync(s, forwardedFor: $"203.0.113.{ip}"));
            Assert.Equal(64, clients.Count);

            var busy = await UpgradeRequestAsync(s, forwardedFor: "198.51.100.7");
            Assert.Equal((HttpStatusCode)429, busy.StatusCode);
            Assert.Equal("relay_busy", await ErrorCode(busy));
        }
        finally
        {
            clients.ForEach(c => c.Dispose());
        }
    }

    [Fact]
    public async Task Un_messaggio_di_testo_chiude_con_1003()
    {
        using var wg = new UdpWireGuard();
        await using var s = Server(wg);
        using var ws = await ConnectAsync(s);
        await SendAsync(ws, Bytes("ciao"), WebSocketMessageType.Text);
        var m = await ReceiveAsync(ws);
        Assert.Equal(WebSocketCloseStatus.InvalidMessageType, m.Close);
        Assert.Equal(1003, (int)m.Close!.Value);
        Assert.True(await wg.NothingArrivesAsync());
    }

    [Fact]
    public async Task Un_messaggio_oltre_2048_byte_chiude_con_1009()
    {
        using var wg = new UdpWireGuard();
        await using var s = Server(wg);
        using var ws = await ConnectAsync(s);
        await SendAsync(ws, new byte[VpnRelay.MaxMessageBytes + 1]);
        var m = await ReceiveAsync(ws);
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, m.Close);
        Assert.Equal(1009, (int)m.Close!.Value);
        Assert.True(await wg.NothingArrivesAsync());
    }

    [Fact]
    public async Task Un_messaggio_troppo_grande_in_piu_pezzi_chiude_con_1009()
    {
        using var wg = new UdpWireGuard();
        await using var s = Server(wg);
        using var ws = await ConnectAsync(s);
        await ws.SendAsync(new byte[1500], WebSocketMessageType.Binary, false, Timeout());
        await ws.SendAsync(new byte[1500], WebSocketMessageType.Binary, true, Timeout());
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, (await ReceiveAsync(ws)).Close);
        Assert.True(await wg.NothingArrivesAsync());
    }

    [Fact]
    public async Task Chiude_dopo_il_tempo_senza_datagrammi()
    {
        using var wg = new UdpWireGuard();
        var idle = TimeSpan.FromMilliseconds(500);
        await using var s = Server(wg, o => o.VpnRelayIdleTimeout = idle);
        // Il conto parte prima di aprire il collegamento: il server comincia a contare solo dopo averlo accettato, quindi
        // anche col PC carico (la risposta di ConnectAsync che arriva tardi) il server non può aver chiuso prima di «idle».
        var waited = System.Diagnostics.Stopwatch.StartNew();
        using var ws = await ConnectAsync(s);
        var m = await ReceiveAsync(ws, seconds: 10);
        waited.Stop();
        Assert.Equal(WebSocketCloseStatus.NormalClosure, m.Close);
        Assert.True(waited.Elapsed >= idle, $"chiuso dopo {waited.Elapsed.TotalMilliseconds:0} ms, prima dei {idle.TotalMilliseconds:0} ms");
        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", Timeout());
    }

    [Fact]
    public async Task I_datagrammi_in_tutti_e_due_i_sensi_tengono_aperto_il_collegamento()
    {
        using var wg = new UdpWireGuard();
        var idle = TimeSpan.FromSeconds(1);
        await using var s = Server(wg, o => o.VpnRelayIdleTimeout = idle);
        using var ws = await ConnectAsync(s);

        // Solo dal client verso WireGuard, per più del tempo massimo.
        IPEndPoint? relay = null;
        for (int i = 0; i < 12; i++)
        {
            await SendAsync(ws, Bytes($"su-{i}"));
            relay = (await wg.ReceiveAsync()).RemoteEndPoint;
            await Task.Delay(200);
        }
        Assert.Equal(WebSocketState.Open, ws.State);

        // Solo da WireGuard verso il client, per più del tempo massimo.
        for (int i = 0; i < 12; i++)
        {
            await wg.SendAsync(Bytes($"giu-{i}"), relay!);
            var m = await ReceiveAsync(ws);
            Assert.Null(m.Close);
            Assert.Equal($"giu-{i}", Encoding.UTF8.GetString(m.Data));
            await Task.Delay(200);
        }

        // Poi più niente: si chiude.
        Assert.Equal(WebSocketCloseStatus.NormalClosure, (await ReceiveAsync(ws, seconds: 10)).Close);
    }

    [Fact]
    public async Task Manda_un_frame_di_controllo_a_intervalli_regolari()
    {
        using var wg = new UdpWireGuard();
        await using var s = Server(wg, o => o.VpnRelayPingInterval = TimeSpan.FromMilliseconds(200));
        var uri = s.Http.BaseAddress!;
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(uri.Host, uri.Port);
        var stream = tcp.GetStream();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"GET {VpnRelay.Path} HTTP/1.1\r\nHost: {uri.Authority}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            $"Sec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Protocol: {VpnRelay.SubProtocol}\r\n\r\n"));

        var head = new StringBuilder();
        var one = new byte[1];
        var ct = Timeout(10);
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            await stream.ReadExactlyAsync(one, ct);
            head.Append((char)one[0]);
        }
        Assert.StartsWith("HTTP/1.1 101", head.ToString());
        Assert.Contains($"Sec-WebSocket-Protocol: {VpnRelay.SubProtocol}", head.ToString(), StringComparison.OrdinalIgnoreCase);

        // Senza nessun dato, il server manda da solo frame di controllo (ping o pong non richiesto, RFC 6455 5.5.2-5.5.3).
        int control = 0;
        var header = new byte[2];
        while (control < 2)
        {
            await stream.ReadExactlyAsync(header, ct);
            int opcode = header[0] & 0x0F;
            long length = header[1] & 0x7F;
            Assert.Equal(0, header[1] & 0x80); // dal server mai mascherati
            if (length == 126)
            {
                var ext = new byte[2];
                await stream.ReadExactlyAsync(ext, ct);
                length = BinaryPrimitives.ReadUInt16BigEndian(ext);
            }
            else if (length == 127)
            {
                var ext = new byte[8];
                await stream.ReadExactlyAsync(ext, ct);
                length = BinaryPrimitives.ReadInt64BigEndian(ext);
            }
            await stream.ReadExactlyAsync(new byte[length], ct);
            Assert.Contains(opcode, new[] { 0x9, 0xA });
            control++;
        }
    }

    [Fact]
    public async Task Il_registro_ha_apertura_e_chiusura_senza_il_contenuto_dei_pacchetti()
    {
        using var wg = new UdpWireGuard();
        await using var s = Server(wg);
        const string marker = "contenuto-riservato-del-pacchetto";
        using (var ws = await ConnectAsync(s, forwardedFor: "203.0.113.77"))
        {
            await SendAsync(ws, Bytes(marker));                       // 33 byte verso WireGuard
            var d = await wg.ReceiveAsync();
            await wg.SendAsync(Bytes(marker + "-risposta"), d.RemoteEndPoint); // 42 byte verso il cliente
            await ReceiveAsync(ws);
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Timeout());
        }

        Assert.True(await EventuallyAsync(() => s.Logs.Any(l => l.Contains("chiuso", StringComparison.Ordinal) && l.Contains("203.0.113.77"))));
        var logs = s.Logs.ToArray();
        Assert.Contains(logs, l => l.Contains("aperto", StringComparison.Ordinal) && l.Contains("203.0.113.77"));
        var closed = Assert.Single(logs, l => l.Contains("chiuso", StringComparison.Ordinal) && l.Contains("203.0.113.77"));
        Assert.Contains("33 byte inviati a WireGuard, 42 byte ricevuti da WireGuard, 0 rifiutati (porta chiusa), 42 byte verso il cliente", closed);
        foreach (var l in logs)
        {
            Assert.DoesNotContain(marker, l);
            Assert.DoesNotContain(Convert.ToBase64String(Bytes(marker))[..20], l);
            Assert.DoesNotContain(Convert.ToHexString(Bytes(marker))[..20], l, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Allo_spegnimento_del_server_chiude_i_collegamenti_con_1001()
    {
        using var wg = new UdpWireGuard();
        var s = Server(wg);
        using var ws = await ConnectAsync(s);
        var stopping = s.DisposeAsync().AsTask();
        var m = await ReceiveAsync(ws, seconds: 10);
        Assert.Equal(WebSocketCloseStatus.EndpointUnavailable, m.Close);
        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", Timeout());
        Assert.Same(stopping, await Task.WhenAny(stopping, Task.Delay(TimeSpan.FromSeconds(10))));
        await stopping;
    }

    [Fact]
    public void Valori_predefiniti_del_relay()
    {
        var o = new SyncOptions();
        Assert.Equal("127.0.0.1:51820", o.VpnRelayTarget);
        Assert.Equal(TimeSpan.FromSeconds(20), o.VpnRelayPingInterval);
        Assert.Equal(TimeSpan.FromSeconds(120), o.VpnRelayIdleTimeout);
        Assert.Equal("marshmellovpn-relay.1", VpnRelay.SubProtocol);
        Assert.Equal("/v1/vpn/relay", VpnRelay.Path);
        Assert.Equal(2048, VpnRelay.MaxMessageBytes);
        Assert.Equal(64, VpnRelay.MaxConnections);
        Assert.Equal(8, VpnRelay.MaxConnectionsPerClient);
    }

    [Fact]
    public void La_destinazione_si_legge_da_RDPM_VPN_RELAY_TARGET()
    {
        Environment.SetEnvironmentVariable("RDPM_VPN_RELAY_TARGET", "10.0.0.5:51999");
        try
        {
            Assert.Equal("10.0.0.5:51999", SyncOptions.FromEnvironment().VpnRelayTarget);
        }
        finally
        {
            Environment.SetEnvironmentVariable("RDPM_VPN_RELAY_TARGET", null);
        }
        Assert.Equal("127.0.0.1:51820", SyncOptions.FromEnvironment().VpnRelayTarget);
    }

    [Theory]
    [InlineData("127.0.0.1:51820", true)]
    [InlineData(" 10.0.0.5:51999 ", true)]
    [InlineData("[::1]:51820", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("127.0.0.1:0", false)]
    [InlineData("wireguard:51820", false)]
    [InlineData("", false)]
    public void Destinazione_valida_solo_come_IP_e_porta(string text, bool valid)
    {
        Assert.Equal(valid, VpnRelay.TryParseTarget(text, out var target));
        Assert.Equal(valid, target is not null);
    }

    [Fact]
    public async Task Con_una_destinazione_non_valida_avvisa_nel_registro_e_usa_quella_predefinita()
    {
        using var wg = new UdpWireGuard();
        await using var s = Server(wg, o => o.VpnRelayTarget = "wireguard:51820");
        Assert.Contains(s.Logs, l => l.Contains("RDPM_VPN_RELAY_TARGET", StringComparison.Ordinal) && l.Contains("127.0.0.1:51820"));
    }

    // ---------- WireGuard che non risponde (rdpm-sync fuori dalla rete del contenitore wireguard) ----------

    /// <summary>Una porta UDP di 127.0.0.1 dove non ascolta nessuno.</summary>
    private static int ClosedPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    private static TestServer ServerOnClosedPort(int port, bool startupCheck = false) =>
        new(o =>
        {
            o.VpnServerPublicKey = ServerKey;
            o.VpnRelayTarget = $"127.0.0.1:{port}";
            o.VpnRelayStartupCheck = startupCheck;
        }, wireGuard: new FakeWireGuard());

    private static string ClosedPortWarning(int port, string ip) =>
        $"Relay: WireGuard non risponde su 127.0.0.1:{port} (porta chiusa): controlla RDPM_VPN_RELAY_TARGET e che rdpm-sync " +
        $"stia nella rete del contenitore di WireGuard (collegamento di {ip})";

    /// <summary>Manda 5 inizi finti (148 byte, come quelli di WireGuard) a un relay senza WireGuard e chiude.</summary>
    private static async Task SendToNobodyAsync(TestServer s, string ip)
    {
        using var ws = await ConnectAsync(s, forwardedFor: ip);
        for (int i = 0; i < 5; i++)
        {
            await SendAsync(ws, RandomNumberGenerator.GetBytes(148));
            await Task.Delay(100);
        }
        Assert.True(await EventuallyAsync(() => s.Logs.Any(l => l.EndsWith($"(collegamento di {ip})", StringComparison.Ordinal))));
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Timeout());
        Assert.True(await EventuallyAsync(() => s.Logs.Any(l => l.Contains("chiuso", StringComparison.Ordinal) && l.Contains(ip))));
    }

    [Fact]
    public async Task Se_WireGuard_non_risponde_un_avviso_solo_per_collegamento_e_i_conteggi_nella_riga_di_chiusura()
    {
        var port = ClosedPort();
        await using var s = ServerOnClosedPort(port);

        await SendToNobodyAsync(s, "203.0.113.78");
        await SendToNobodyAsync(s, "203.0.113.79"); // un altro collegamento ha il suo avviso

        var logs = s.Logs.ToArray();
        Assert.Equal(ClosedPortWarning(port, "203.0.113.78"), Assert.Single(logs, l => l.Contains("non risponde") && l.Contains("203.0.113.78")));
        Assert.Equal(ClosedPortWarning(port, "203.0.113.79"), Assert.Single(logs, l => l.Contains("non risponde") && l.Contains("203.0.113.79")));

        var closed = Assert.Single(logs, l => l.Contains("chiuso", StringComparison.Ordinal) && l.Contains("203.0.113.78"));
        var m = System.Text.RegularExpressions.Regex.Match(closed,
            @"(\d+) byte inviati a WireGuard, (\d+) byte ricevuti da WireGuard, (\d+) rifiutati \(porta chiusa\), (\d+) byte verso il cliente");
        Assert.True(m.Success, closed);
        long sent = long.Parse(m.Groups[1].Value), received = long.Parse(m.Groups[2].Value), refused = long.Parse(m.Groups[3].Value);
        // Il sistema accetta l'invio e poi risponde con un ICMP «porta chiusa»: su Linux un invio che trova l'errore in
        // sospeso fallisce, quindi «inviati» può essere meno di 5 pacchetti, mai di più.
        Assert.InRange(sent, 148, 5 * 148);
        Assert.Equal(0, sent % 148);
        Assert.Equal(0, received);
        Assert.InRange(refused, 1, 10);
        Assert.Equal("0", m.Groups[4].Value);
    }

    [Fact]
    public async Task All_avvio_avvisa_se_WireGuard_non_risponde()
    {
        var port = ClosedPort();
        await using var s = ServerOnClosedPort(port, startupCheck: true);

        Assert.True(await EventuallyAsync(() => s.Logs.Any(l => l.Contains("all'avvio", StringComparison.Ordinal))));
        Assert.Equal(
            $"Relay: all'avvio WireGuard non risponde su 127.0.0.1:{port} (porta chiusa): controlla RDPM_VPN_RELAY_TARGET e che " +
            "rdpm-sync stia nella rete del contenitore di WireGuard",
            Assert.Single(s.Logs, l => l.Contains("all'avvio", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task All_avvio_con_WireGuard_in_ascolto_niente_avviso()
    {
        using var wg = new UdpWireGuard();
        await using var s = Server(wg, o => o.VpnRelayStartupCheck = true);

        // La prova è un datagramma di un byte, che WireGuard scarta: non è un pacchetto WireGuard.
        Assert.Equal(new byte[] { 0 }, (await wg.ReceiveAsync()).Buffer);
        Assert.True(await EventuallyAsync(() => s.Logs.Any(l => l.Contains("non risulta chiusa", StringComparison.Ordinal))));
        Assert.DoesNotContain(s.Logs, l => l.Contains("non risponde", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Con_la_VPN_spenta_niente_controllo_all_avvio()
    {
        var port = ClosedPort();
        await using var s = new TestServer(o =>
        {
            o.VpnRelayTarget = $"127.0.0.1:{port}";
            o.VpnRelayStartupCheck = true;
        });
        await Task.Delay(1500);
        Assert.DoesNotContain(s.Logs, l => l.StartsWith("Relay:", StringComparison.Ordinal));
    }
}
