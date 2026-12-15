using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace RdpmSync;

/// <summary>
/// Collegamento di riserva di marshmelloVPN via HTTPS (protocollo «relay» versione 1, docs/sync-server-api.md). Quando una
/// rete blocca WireGuard in UDP, il client manda gli stessi pacchetti WireGuard dentro un WebSocket verso questo server
/// (dietro Caddy, lo stesso indirizzo HTTPS della plancia): per ogni connessione si apre un socket UDP collegato al
/// WireGuard locale (<see cref="SyncOptions.VpnRelayTarget"/>), ogni messaggio binario diventa un datagramma e ogni
/// datagramma ricevuto un messaggio binario. WireGuard vede il PC come 127.0.0.1:&lt;porta&gt; e col roaming gli risponde lì.
/// Nessun accesso con account: WireGuard autentica e cifra ogni pacchetto con le chiavi dei due lati, e il relay
/// raggiunge solo la porta di WireGuard. Il contenuto dei pacchetti non finisce mai nel registro.
/// Se su quella porta non ascolta nessuno (per esempio rdpm-sync non sta nella rete del contenitore di WireGuard), il
/// sistema risponde a ogni pacchetto con un ICMP «porta chiusa»: il relay lo dice nel registro all'avvio e una volta per
/// collegamento, e la riga di chiusura conta i byte nei due sensi e i rifiuti.
/// </summary>
public sealed class VpnRelay
{
    public const string Path = "/v1/vpn/relay";
    public const string SubProtocol = "marshmellovpn-relay.1";
    /// <summary>Un messaggio = un datagramma WireGuard, da 1 a 2048 byte.</summary>
    public const int MaxMessageBytes = 2048;
    public const int MaxConnections = 64;
    /// <summary>Collegamenti aperti al massimo per indirizzo del cliente (<see cref="SyncApp.ClientIp"/>).</summary>
    public const int MaxConnectionsPerClient = 8;
    public const string DefaultTarget = "127.0.0.1:51820";

    /// <summary>Dopo una chiusura chiesta dal server, quanto si aspetta la conferma del cliente prima di troncare.</summary>
    private static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(5);

    /// <summary>Quanto il controllo all'avvio aspetta l'ICMP «porta chiusa» (in locale arriva in pochi millisecondi).</summary>
    private static readonly TimeSpan StartupCheckWait = TimeSpan.FromSeconds(1);

    /// <summary>Il consiglio dopo «porta chiusa», uguale all'avvio e nei collegamenti.</summary>
    private const string ClosedPortAdvice =
        "controlla RDPM_VPN_RELAY_TARGET e che rdpm-sync stia nella rete del contenitore di WireGuard";

    private readonly SyncOptions _options;
    private readonly Func<bool> _vpnEnabled;
    private readonly ILogger _log;
    private readonly IPEndPoint _target;
    private readonly object _lock = new();
    private readonly Dictionary<string, int> _perClient = new(StringComparer.Ordinal);
    private int _open;

    public VpnRelay(SyncOptions options, Func<bool> vpnEnabled, ILogger log)
    {
        _options = options;
        _vpnEnabled = vpnEnabled;
        _log = log;
        if (TryParseTarget(options.VpnRelayTarget, out var target))
            _target = target;
        else
        {
            TryParseTarget(DefaultTarget, out target);
            _target = target!;
            log.LogWarning("RDPM_VPN_RELAY_TARGET non valido ({Valore}): serve IP:porta, uso {Predefinito}",
                options.VpnRelayTarget, DefaultTarget);
        }
        if (vpnEnabled())
            log.LogInformation("VPN via HTTPS: {Percorso} consegna i pacchetti a WireGuard su {Destinazione}", Path, _target);
    }

    /// <summary>Destinazione come IP:porta (per esempio 127.0.0.1:51820 o [::1]:51820); nessun nome da risolvere.</summary>
    public static bool TryParseTarget(string? text, [NotNullWhen(true)] out IPEndPoint? target)
    {
        target = null;
        if (string.IsNullOrWhiteSpace(text) || !IPEndPoint.TryParse(text.Trim(), out var endpoint) || endpoint.Port == 0)
            return false;
        target = endpoint;
        return true;
    }

    public void Map(WebApplication app)
    {
        // Il keep-alive di ASP.NET Core manda da solo un frame di controllo ogni VpnRelayPingInterval (in .NET 8 è un
        // Pong non richiesto, RFC 6455 §5.5.3): tiene viva la connessione attraverso Caddy, i proxy e i firewall.
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = _options.VpnRelayPingInterval });
        var stopping = app.Lifetime.ApplicationStopping;
        if (_vpnEnabled() && _options.VpnRelayStartupCheck)
            app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(() => CheckTargetAsync(stopping)));
        // Tipo esplicito: così è un gestore di rotta e il risultato (gli errori JSON) si scrive; una lambda che prende solo
        // HttpContext e restituisce un Task diventerebbe un RequestDelegate, che il risultato lo scarta.
        app.MapGet(Path, (Func<HttpContext, Task<IResult>>)(ctx => HandleAsync(ctx, stopping)));
    }

    /// <summary>
    /// All'avvio: un datagramma di un byte verso WireGuard con un socket collegato, poi una ricezione breve. Se sulla porta
    /// non ascolta nessuno il sistema risponde con un ICMP «porta chiusa» e la ricezione fallisce (ConnectionRefused su
    /// Linux, ConnectionReset su Windows). WireGuard scarta il byte, che non è un suo pacchetto, e non risponde: il silenzio
    /// vuol dire che la porta non risulta chiusa (un firewall che scarta gli ICMP lo nasconderebbe, ma in locale non c'è).
    /// </summary>
    private async Task CheckTargetAsync(CancellationToken stopping)
    {
        try
        {
            using var probe = new Socket(_target.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect(_target);
            await probe.SendAsync(new byte[] { 0 }, SocketFlags.None, stopping);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            wait.CancelAfter(StartupCheckWait);
            try
            {
                await probe.ReceiveAsync(new byte[MaxMessageBytes], SocketFlags.None, wait.Token);
            }
            catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
            {
                // nessuna risposta: normale per WireGuard
            }
            _log.LogInformation("VPN via HTTPS: la porta di WireGuard su {Destinazione} non risulta chiusa", _target);
        }
        catch (SocketException ex) when (PortClosed(ex.SocketErrorCode))
        {
            _log.LogWarning("Relay: all'avvio WireGuard non risponde su {Destinazione} (porta chiusa): " + ClosedPortAdvice, _target);
        }
        catch (SocketException ex)
        {
            _log.LogWarning("VPN via HTTPS: controllo di WireGuard su {Destinazione} non riuscito ({Errore})", _target, ex.SocketErrorCode);
        }
        catch (OperationCanceledException)
        {
            // server in arresto
        }
    }

    private async Task<IResult> HandleAsync(HttpContext ctx, CancellationToken stopping)
    {
        if (!_vpnEnabled())
            return SyncApp.Err(503, "vpn_disabled", "La marshmelloVPN automatica non è attiva su questo server.");
        if (!ctx.WebSockets.IsWebSocketRequest)
            return SyncApp.Err(400, "websocket_required", "Questo indirizzo accetta solo connessioni WebSocket.");
        if (!ctx.WebSockets.WebSocketRequestedProtocols.Contains(SubProtocol, StringComparer.Ordinal))
            return SyncApp.Err(400, "relay_protocol", $"Serve il sottoprotocollo WebSocket {SubProtocol}.");

        var ip = SyncApp.ClientIp(ctx.Connection.RemoteIpAddress, ctx.Request.Headers["X-Forwarded-For"].ToString());
        if (!TryEnter(ip, out var open))
        {
            _log.LogWarning("VPN via HTTPS: troppi collegamenti aperti, rifiutato {Ip}", ip);
            return SyncApp.Err(429, "relay_busy", "Troppi collegamenti via HTTPS aperti: riprova più tardi.");
        }
        try
        {
            Socket udp;
            try
            {
                udp = new Socket(_target.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                udp.Connect(_target);
            }
            catch (SocketException ex)
            {
                _log.LogError(ex, "VPN via HTTPS: socket UDP verso {Destinazione} non aperto", _target);
                return SyncApp.Err(503, "vpn_unavailable", "Il server WireGuard non risponde: riprova fra poco.");
            }
            using (udp)
            {
                using var ws = await ctx.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
                {
                    SubProtocol = SubProtocol,
                    KeepAliveInterval = _options.VpnRelayPingInterval,
                });
                _log.LogInformation("VPN via HTTPS: collegamento aperto da {Ip} ({Aperti} in tutto)", ip, open);
                var started = Stopwatch.GetTimestamp();
                // Il primo «porta chiusa» di ogni collegamento va nel registro; gli altri si contano soltanto.
                var session = new Session(ws, udp, _options.VpnRelayIdleTimeout, () =>
                    _log.LogWarning("Relay: WireGuard non risponde su {Destinazione} (porta chiusa): " + ClosedPortAdvice +
                                    " (collegamento di {Ip})", _target, ip));
                var reason = "errore inatteso";
                try
                {
                    reason = await session.RunAsync(ctx.RequestAborted, stopping);
                }
                finally
                {
                    _log.LogInformation(
                        "VPN via HTTPS: collegamento di {Ip} chiuso dopo {Durata:0.0} s ({Motivo}): {VersoWireGuard} byte inviati a WireGuard, " +
                        "{DaWireGuard} byte ricevuti da WireGuard, {Rifiuti} rifiutati (porta chiusa), {VersoCliente} byte verso il cliente",
                        ip, Stopwatch.GetElapsedTime(started).TotalSeconds, reason, session.BytesToWireGuard, session.BytesFromWireGuard,
                        session.Refusals, session.BytesToClient);
                }
            }
        }
        finally
        {
            Leave(ip);
        }
        return Results.Empty;
    }

    private bool TryEnter(string ip, out int open)
    {
        lock (_lock)
        {
            open = _open;
            var mine = _perClient.GetValueOrDefault(ip);
            if (_open >= MaxConnections || mine >= MaxConnectionsPerClient)
                return false;
            _perClient[ip] = mine + 1;
            open = ++_open;
            return true;
        }
    }

    private void Leave(string ip)
    {
        lock (_lock)
        {
            _open--;
            if (_perClient.TryGetValue(ip, out var mine) && mine > 1)
                _perClient[ip] = mine - 1;
            else
                _perClient.Remove(ip);
        }
    }

    /// <summary>Errori UDP che non chiudono il collegamento: WireGuard non è in ascolto (riavvio) o la rete locale è piena.</summary>
    private static bool Transient(SocketError e) => e is SocketError.ConnectionRefused or SocketError.ConnectionReset
        or SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NoBufferSpaceAvailable or SocketError.MessageSize;

    /// <summary>
    /// L'ICMP «porta chiusa» su un socket UDP collegato: ConnectionRefused su Linux, ConnectionReset su Windows (WSAECONNRESET).
    /// </summary>
    private static bool PortClosed(SocketError e) => e is SocketError.ConnectionRefused or SocketError.ConnectionReset;

    /// <summary>Un collegamento: due pompe (WebSocket → UDP e UDP → WebSocket) e il controllo dell'inattività.</summary>
    /// <param name="firstRefusal">Chiamato una volta sola, al primo «porta chiusa» del collegamento.</param>
    private sealed class Session(WebSocket ws, Socket udp, TimeSpan idleTimeout, Action firstRefusal)
    {
        private readonly SemaphoreSlim _send = new(1, 1);
        private CancellationTokenSource _abort = null!;
        private long _lastDatagram = Stopwatch.GetTimestamp();
        private long _toWireGuard, _fromWireGuard, _toClient, _refusals;
        private int _closing;
        private string? _reason;

        public long BytesToWireGuard => Interlocked.Read(ref _toWireGuard);
        /// <summary>Tutti i byte arrivati da WireGuard, anche quelli scartati (vuoti, troppo grandi o in chiusura).</summary>
        public long BytesFromWireGuard => Interlocked.Read(ref _fromWireGuard);
        public long BytesToClient => Interlocked.Read(ref _toClient);
        /// <summary>Quante volte il sistema ha detto «porta chiusa» (un ICMP per pacchetto, più o meno).</summary>
        public long Refusals => Interlocked.Read(ref _refusals);

        private void Refused(SocketError e)
        {
            if (PortClosed(e) && Interlocked.Increment(ref _refusals) == 1)
                firstRefusal();
        }

        /// <summary>Resta finché il WebSocket è aperto; restituisce il motivo della chiusura (per il registro).</summary>
        public async Task<string> RunAsync(CancellationToken requestAborted, CancellationToken stopping)
        {
            using var abort = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
            using var watch = new CancellationTokenSource();
            _abort = abort;
            var fromWireGuard = FromWireGuardAsync(abort.Token);
            var watchdog = WatchAsync(watch.Token, stopping);
            try
            {
                await FromClientAsync(abort.Token);
            }
            catch (OperationCanceledException)
            {
                SetReason("connessione interrotta");
            }
            catch (WebSocketException)
            {
                SetReason("connessione interrotta");
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException or InvalidOperationException)
            {
                SetReason("errore: " + ex.GetType().Name);
            }
            finally
            {
                watch.Cancel();
                abort.Cancel();
                await Task.WhenAll(fromWireGuard, watchdog);
            }
            return _reason ?? "chiuso";
        }

        private void SetReason(string reason) => Interlocked.CompareExchange(ref _reason, reason, null);

        private void Touch() => Interlocked.Exchange(ref _lastDatagram, Stopwatch.GetTimestamp());

        private bool Closing => Volatile.Read(ref _closing) == 1;

        private async Task FromClientAsync(CancellationToken ct)
        {
            var buffer = new byte[MaxMessageBytes + 1];
            int count = 0;
            while (true)
            {
                // Mai più di MaxMessageBytes in attesa: resta sempre almeno un byte libero per accorgersi dell'eccesso.
                var r = await ws.ReceiveAsync(buffer.AsMemory(count), ct);
                if (r.MessageType == WebSocketMessageType.Close)
                {
                    SetReason("chiuso dal cliente");
                    // Se ha cominciato il cliente si conferma; se l'aveva chiesta il server, la chiusura è conclusa.
                    if (ws.State == WebSocketState.CloseReceived)
                        await SendCloseAsync(WebSocketCloseStatus.NormalClosure, "", ct);
                    return;
                }
                if (Closing)
                {
                    count = 0; // chiusura già chiesta: si scarta tutto finché il cliente non conferma
                    continue;
                }
                if (r.MessageType == WebSocketMessageType.Text)
                {
                    await CloseAsync(WebSocketCloseStatus.InvalidMessageType, "solo messaggi binari", "messaggio di testo dal cliente");
                    count = 0;
                    continue;
                }
                count += r.Count;
                if (count > MaxMessageBytes)
                {
                    await CloseAsync(WebSocketCloseStatus.MessageTooBig, $"messaggio oltre {MaxMessageBytes} byte", "messaggio troppo grande dal cliente");
                    count = 0;
                    continue;
                }
                if (!r.EndOfMessage)
                    continue;
                if (count > 0)
                    await ToWireGuardAsync(buffer.AsMemory(0, count), ct);
                count = 0;
            }
        }

        private async Task ToWireGuardAsync(ReadOnlyMemory<byte> datagram, CancellationToken ct)
        {
            try
            {
                await udp.SendAsync(datagram, SocketFlags.None, ct);
                Interlocked.Add(ref _toWireGuard, datagram.Length);
                Touch();
            }
            catch (SocketException ex) when (Transient(ex.SocketErrorCode))
            {
                // WireGuard non è in ascolto (per esempio si sta riavviando): il pacchetto si perde e WireGuard lo ritrasmette.
                Refused(ex.SocketErrorCode);
            }
            catch (SocketException ex)
            {
                await CloseAsync(WebSocketCloseStatus.InternalServerError, "errore verso WireGuard", "errore UDP: " + ex.SocketErrorCode);
            }
        }

        private async Task FromWireGuardAsync(CancellationToken ct)
        {
            var buffer = new byte[64 * 1024];
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int n;
                    try
                    {
                        n = await udp.ReceiveAsync(buffer, SocketFlags.None, ct);
                    }
                    catch (SocketException ex) when (Transient(ex.SocketErrorCode))
                    {
                        Refused(ex.SocketErrorCode);
                        continue;
                    }
                    Interlocked.Add(ref _fromWireGuard, n);
                    // Datagrammi vuoti o più grandi di un messaggio del protocollo non ci sono in WireGuard: si scartano.
                    if (n is 0 or > MaxMessageBytes || Closing)
                        continue;
                    await _send.WaitAsync(ct);
                    try
                    {
                        if (ws.State != WebSocketState.Open)
                            continue;
                        await ws.SendAsync(buffer.AsMemory(0, n), WebSocketMessageType.Binary, true, ct);
                    }
                    finally
                    {
                        _send.Release();
                    }
                    Interlocked.Add(ref _toClient, n);
                    Touch();
                }
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { } // il cliente non c'è più: se ne accorge anche la lettura
            catch (Exception ex) when (ex is SocketException or InvalidOperationException)
            {
                // Fuori dalla chiusura (socket già chiusi) non si resta con un senso solo: si chiude e il client riapre.
                if (!ct.IsCancellationRequested)
                    await CloseAsync(WebSocketCloseStatus.InternalServerError, "errore da WireGuard",
                        "errore da WireGuard: " + (ex is SocketException se ? se.SocketErrorCode.ToString() : ex.GetType().Name));
            }
        }

        /// <summary>Chiude dopo <c>idleTimeout</c> senza datagrammi in nessuna delle due direzioni, e allo spegnimento del server.</summary>
        private async Task WatchAsync(CancellationToken ct, CancellationToken stopping)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
            try
            {
                while (true)
                {
                    var remaining = idleTimeout - Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastDatagram));
                    if (remaining <= TimeSpan.Zero)
                    {
                        await CloseAsync(WebSocketCloseStatus.NormalClosure, "nessun datagramma",
                            $"nessun datagramma da {idleTimeout.TotalSeconds:0.#} s");
                        return;
                    }
                    await Task.Delay(remaining, linked.Token);
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                await CloseAsync(WebSocketCloseStatus.EndpointUnavailable, "server in arresto", "server in arresto");
            }
            catch (OperationCanceledException) { }
        }

        /// <summary>Chiusura chiesta dal server: manda il frame di chiusura e lascia al cliente <see cref="CloseGrace"/> per confermare.</summary>
        private async Task CloseAsync(WebSocketCloseStatus status, string description, string reason)
        {
            if (Interlocked.Exchange(ref _closing, 1) == 1)
                return;
            SetReason(reason);
            try
            {
                _abort.CancelAfter(CloseGrace);
                await SendCloseAsync(status, description, _abort.Token);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        }

        private async Task SendCloseAsync(WebSocketCloseStatus status, string description, CancellationToken ct)
        {
            await _send.WaitAsync(ct);
            try
            {
                if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await ws.CloseOutputAsync(status, description, ct);
            }
            finally
            {
                _send.Release();
            }
        }
    }
}
