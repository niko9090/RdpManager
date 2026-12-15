using System.Net;
using System.Text;
using System.Text.Json;
using RdpManager.Core;

namespace RdpManager.Tests;

/// <summary>
/// Il token scade mentre i pezzi di un file viaggiano in parallelo: tutti ricevono 401, aspettano un solo nuovo accesso
/// condiviso e riprovano col token nuovo (prima ognuno rifaceva il suo, fino a 8 accessi insieme).
/// </summary>
public sealed class NuovoAccessoCondivisoTests : IDisposable
{
    private const string Password = "frase segreta lunga";
    private const int Pieces = 8;

    private readonly HttpListener _listener;
    private readonly string _url;
    private readonly string _dir = Path.Combine(AppPaths.TestRoot!, "accesso-condiviso-" + Guid.NewGuid().ToString("N"));
    private readonly object _lock = new();

    private int _logins;
    /// <summary>Il token che il server accetta: l'ultimo dato a un accesso, oppure nessuno (scaduto).</summary>
    private string? _valid;
    private readonly List<(string Token, int Status)> _parts = [];
    private int _refused;
    /// <summary>I 401 partono solo quando tutti i pezzi col token scaduto sono arrivati: li ricevono insieme.</summary>
    private readonly TaskCompletionSource _allRefused = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public NuovoAccessoCondivisoTests()
    {
        Directory.CreateDirectory(_dir);
        (_listener, _url) = Start();
        _ = Task.Run(LoopAsync);
    }

    private static (HttpListener, string) Start()
    {
        for (var attempt = 0; ; attempt++)
        {
            var probe = System.Net.Sockets.TcpListener.Create(0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            var url = $"http://127.0.0.1:{port}/";
            var listener = new HttpListener();
            listener.Prefixes.Add(url);
            try
            {
                listener.Start();
                return (listener, url);
            }
            catch (HttpListenerException) when (attempt < 5)
            {
            }
        }
    }

    private async Task LoopAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            _ = Task.Run(() => AnswerAsync(ctx)); // in parallelo: i pezzi aspettano gli altri dentro il server
        }
    }

    private async Task AnswerAsync(HttpListenerContext ctx)
    {
        try
        {
            using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                await reader.ReadToEndAsync();
            var path = ctx.Request.Url!.AbsolutePath;
            var token = (ctx.Request.Headers["Authorization"] ?? "").Replace("Bearer ", "");
            int status;
            string json;
            if (path == "/v1/login")
            {
                lock (_lock)
                {
                    _logins++;
                    _valid = "token-" + _logins;
                    json = JsonSerializer.Serialize(new { token = _valid });
                }
                status = 200;
            }
            else if (ctx.Request.HttpMethod == "PUT" && path.StartsWith("/v1/vpn/files/uploads/u1/parts/", StringComparison.Ordinal))
            {
                bool valid;
                lock (_lock)
                    valid = token == _valid;
                if (valid)
                {
                    status = 200;
                    json = "{}";
                }
                else
                {
                    if (Interlocked.Increment(ref _refused) == Pieces)
                        _allRefused.TrySetResult();
                    await _allRefused.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    status = 401;
                    json = JsonSerializer.Serialize(new { error = "unauthorized", message = "Accesso scaduto." });
                }
                lock (_lock)
                    _parts.Add((token, status));
            }
            else
            {
                status = 404;
                json = JsonSerializer.Serialize(new { error = "not_found", message = "Non trovato." });
            }
            var bytes = Encoding.UTF8.GetBytes(json);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException or TimeoutException)
        {
        }
    }

    [Fact]
    public async Task OttoPezziCon401Insieme_UnSoloNuovoAccesso_ERiprovanoColTokenNuovo()
    {
        using var sync = new SyncService(Path.Combine(_dir, "sync.json"), 1000);
        await sync.SignInAsync(_url, "Utente", Password);
        lock (_lock)
            _valid = null; // il token dell'accesso scade sul server
        var server = new VpnFileServer(sync);
        var data = new byte[1024];

        await Task.WhenAll(Enumerable.Range(0, Pieces).Select(i =>
            server.PutPartAsync("u1", i, data, new string('0', 64), null, CancellationToken.None)))
            .WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(2, _logins);                         // l'accesso iniziale e un solo nuovo accesso
        lock (_lock)
        {
            Assert.Equal(Pieces * 2, _parts.Count);
            Assert.Equal(Pieces, _parts.Count(p => p is { Token: "token-1", Status: 401 }));
            Assert.Equal(Pieces, _parts.Count(p => p is { Token: "token-2", Status: 200 })); // tutti col token nuovo
        }
    }

    public void Dispose()
    {
        _listener.Stop();
        _listener.Close();
        try { Directory.Delete(_dir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
