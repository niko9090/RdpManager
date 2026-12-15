using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RdpManager.TestCondivisi;

/// <summary>
/// Server rdpm-sync finto su HTTP vero (127.0.0.1), per le prove che usano il <c>SyncService</c> dell'app così com'è:
/// accesso, elenco dei file in arrivo, scaricamento a pezzi con <c>Range</c> e <c>X-File-Sha256</c>, <c>done</c>,
/// <c>reject</c> e, con <see cref="Legacy"/>, la rotta vecchia <c>accept</c> (le rotte a pezzi rispondono 404 senza corpo,
/// come un server di prima della 1.4.0). Usato dalle prove di Windows e di Linux.
/// </summary>
public sealed class FintoServerFileInArrivo : IDisposable
{
    public const string Password = "frase segreta lunga";

    private readonly HttpListener _listener;
    private readonly object _lock = new();
    private readonly Dictionary<string, (string From, string Name, byte[] Data)> _files = [];

    public FintoServerFileInArrivo()
    {
        (_listener, Url) = Start();
        _ = Task.Run(LoopAsync);
    }

    public string Url { get; }

    /// <summary>Vero: server di prima, senza le rotte a pezzi (si scarica tutto con <c>accept</c>).</summary>
    public bool Legacy { get; set; }

    public List<string> Calls { get; } = [];

    public int Logins { get; private set; }

    /// <summary>Mette un file in arrivo per questo PC; restituisce l'identificativo.</summary>
    public string AddFile(string from, string name, byte[] data)
    {
        var id = Guid.NewGuid().ToString("N");
        lock (_lock)
            _files[id] = (from, name, data);
        return id;
    }

    public bool Has(string id)
    {
        lock (_lock)
            return _files.ContainsKey(id);
    }

    public IReadOnlyList<string> CallsSnapshot()
    {
        lock (_lock)
            return [.. Calls];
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
            _ = Task.Run(() => AnswerAsync(ctx));
        }
    }

    private async Task AnswerAsync(HttpListenerContext ctx)
    {
        try
        {
            using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                await reader.ReadToEndAsync();
            var method = ctx.Request.HttpMethod;
            var path = ctx.Request.Url!.AbsolutePath.TrimStart('/');
            var parts = path.Split('/');
            lock (_lock)
                Calls.Add(method + " " + path);
            var res = ctx.Response;

            if (path == "v1/login" && method == "POST")
            {
                lock (_lock)
                    Logins++;
                await JsonAsync(res, 200, new { token = "token-file" });
                return;
            }
            if (path == "v1/vpn/files" && method == "GET")
            {
                object[] list;
                lock (_lock)
                    list = [.. _files.Select(f => new { id = f.Key, from = f.Value.From, name = f.Value.Name, size = f.Value.Data.Length, createdUtc = "2026-12-15T08:00:00Z" })];
                await JsonAsync(res, 200, new { files = list });
                return;
            }
            bool newRoute = path.EndsWith("/content", StringComparison.Ordinal) || path.EndsWith("/done", StringComparison.Ordinal);
            if (newRoute && Legacy)
            {
                res.StatusCode = 404; // rotta sconosciuta: niente corpo JSON
                res.Close();
                return;
            }
            if (parts is ["v1", "vpn", "files", var fid, "content"] && method == "GET")
            {
                (string From, string Name, byte[] Data) file;
                bool found;
                lock (_lock)
                    found = _files.TryGetValue(fid, out file);
                if (!found)
                {
                    await NotFoundAsync(res);
                    return;
                }
                var range = ctx.Request.Headers["Range"]; // «bytes=a-b»
                long from = 0, to = file.Data.Length - 1;
                if (range is { } r && r.StartsWith("bytes=", StringComparison.Ordinal))
                {
                    var ab = r["bytes=".Length..].Split('-');
                    from = long.Parse(ab[0], System.Globalization.CultureInfo.InvariantCulture);
                    if (ab[1].Length > 0)
                        to = Math.Min(to, long.Parse(ab[1], System.Globalization.CultureInfo.InvariantCulture));
                }
                var slice = file.Data[(int)from..(int)(to + 1)];
                res.StatusCode = 206;
                res.AddHeader("X-File-Sha256", Convert.ToHexString(SHA256.HashData(file.Data)).ToLowerInvariant());
                res.ContentType = "application/octet-stream";
                res.ContentLength64 = slice.Length;
                await res.OutputStream.WriteAsync(slice);
                res.Close();
                return;
            }
            if (parts is ["v1", "vpn", "files", var did, "done" or "reject"] && method == "POST")
            {
                bool had;
                lock (_lock)
                    had = _files.Remove(did);
                if (!had)
                    await NotFoundAsync(res);
                else
                    await JsonAsync(res, 200, new { });
                return;
            }
            if (parts is ["v1", "vpn", "files", var aid, "accept"] && method == "POST")
            {
                (string From, string Name, byte[] Data) file;
                bool found;
                lock (_lock)
                    found = _files.Remove(aid, out file);
                if (!found)
                {
                    await NotFoundAsync(res);
                    return;
                }
                res.StatusCode = 200;
                res.ContentType = "application/octet-stream";
                res.ContentLength64 = file.Data.Length;
                await res.OutputStream.WriteAsync(file.Data);
                res.Close();
                return;
            }
            await NotFoundAsync(res); // per esempio /v1/vpn/overview: il nome del PC resta quello del sistema
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException or IOException)
        {
        }
    }

    private static Task NotFoundAsync(HttpListenerResponse res) =>
        JsonAsync(res, 404, new { error = "not_found", message = "Nessun file in arrivo con questo identificativo." });

    private static async Task JsonAsync(HttpListenerResponse res, int status, object body)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body));
        res.StatusCode = status;
        res.ContentType = "application/json";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    public void Dispose()
    {
        _listener.Stop();
        _listener.Close();
    }
}
