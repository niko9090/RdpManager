using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RdpManager.Core;

namespace RdpManager.Tests;

/// <summary>
/// Server finto con le rotte a pezzi di rdpm-sync 1.4.0 (e quelle vecchie), in memoria: un HttpMessageHandler sotto il vero
/// <see cref="VpnFileTransferClient"/>. Segue server/rdpm-sync/VpnFiles.cs: stessi codici, nello stesso ordine di controllo.
/// <list type="bullet">
/// <item>Caricamento e file sono la stessa cosa (stesso id): dopo <c>complete</c> il file è pronto per il destinatario, e
/// quando lui lo ritira (<c>done</c>, <c>accept</c>) o lo rifiuta sparisce anche per chi l'ha mandato (404 <c>upload_not_found</c>).</item>
/// <item>Un pezzo per un caricamento già completo, o mentre <c>complete</c> o il <c>DELETE</c> lo stanno chiudendo, riceve 409
/// <c>upload_closed</c>; dopo il <c>DELETE</c> riceve 404 <c>upload_not_found</c>.</item>
/// <item><c>complete</c> e <c>DELETE</c> aspettano i pezzi in scrittura e si aspettano fra loro; un <c>complete</c> ripetuto
/// risponde di nuovo 201; il <c>DELETE</c> di un file già pronto risponde 409 <c>upload_closed</c>.</item>
/// <item>Un pezzo interrotto (pausa) non conta. <c>Range</c> fuori dal file: 416 con <c>Content-Range: bytes */grandezza</c>;
/// più intervalli: tutto il file con 200.</item>
/// <item>Le rotte che un server di prima non conosce: 404 senza corpo JSON.</item>
/// </list>
/// </summary>
internal sealed class FakeFilesServer : HttpMessageHandler
{
    public sealed class Upload
    {
        public required string To, Name;
        public long Size;
        public byte[] Data = [];
        public HashSet<long> Received = [];
        public bool Ready;
        public DateTimeOffset CreatedUtc = DateTimeOffset.UnixEpoch;
        /// <summary>complete o DELETE in corso (i pezzi nuovi ricevono 409 upload_closed).</summary>
        internal bool Closing;
        internal readonly SemaphoreSlim CloseGate = new(1, 1);
    }

    public sealed record Stored(string From, string To, string Name, byte[] Data);

    private readonly object _lock;
    private int _putsNow;
    private int _rangesNow;

    public FakeFilesServer() => _lock = Uploads; // le prove che toccano Uploads prendono lo stesso lucchetto

    /// <summary>Falso: server di prima, le rotte nuove rispondono 404 senza corpo.</summary>
    public bool NewRoutes = true;
    public long PartSize = 10;
    /// <summary>Byte liberi sul server (null = senza limite): oltre, 507 server_full.</summary>
    public long? FreeBytes;
    public Dictionary<string, Upload> Uploads { get; } = [];
    public Dictionary<string, Stored> Files { get; } = [];
    public List<string> Calls { get; } = [];
    public List<long> Puts { get; } = [];
    /// <summary>I pezzi salvati davvero (non quelli rifiutati o interrotti).</summary>
    public List<long> SavedParts { get; } = [];
    public List<string> Ranges { get; } = [];
    public List<string> Done { get; } = [];
    public List<string> Rejected { get; } = [];
    public List<string> Deleted { get; } = [];
    public List<string> Completes { get; } = [];
    public int MaxPutsAtOnce, MaxRangesAtOnce;

    /// <summary>Prima di salvare un pezzo: può aspettare, lanciare o dare una risposta diversa (non null).</summary>
    public Func<string, long, CancellationToken, Task<HttpResponseMessage?>>? BeforePut;

    /// <summary>Prima di mandare un pezzo scaricato: può aspettare o dare una risposta diversa.</summary>
    public Func<long, CancellationToken, Task<HttpResponseMessage?>>? BeforeRange;

    /// <summary><c>done</c> aspetta questo prima di rispondere; <see cref="DoneWaiting"/> conta chi aspetta.</summary>
    public Task? DoneGate;

    private int _doneWaiting;

    public int DoneWaiting => Volatile.Read(ref _doneWaiting);

    /// <summary>
    /// Dentro <c>complete</c>, con il caricamento già chiuso ai pezzi e prima dell'impronta (un file grande): può aspettare o
    /// dare una risposta diversa. Come il server vero, l'impronta va avanti anche se chi ha chiamato rinuncia.
    /// </summary>
    public Func<string, CancellationToken, Task<HttpResponseMessage?>>? BeforeComplete;

    /// <summary>Dopo un complete andato a buon fine: può sostituire la risposta (per esempio una risposta persa).</summary>
    public Func<string, HttpResponseMessage?>? AfterComplete;

    /// <summary>La risposta all'apertura di un caricamento, al posto di quella normale.</summary>
    public Func<HttpResponseMessage?>? StartAnswer;

    /// <summary>L'impronta mandata con <c>X-File-Sha256</c> (predefinita quella vera; null = nessuna, file di prima della 1.4.0).</summary>
    public Func<byte[], string?> ShaHeader = data => Sha(data);

    /// <summary>I byte mandati dal download (prove: rovinati).</summary>
    public Func<byte[], byte[]> Serve = data => data;

    public static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public string AddFile(string from, string name, byte[] data)
    {
        var id = Guid.NewGuid().ToString("N");
        lock (_lock)
            Files[id] = new Stored(from, "Ufficio", name, data);
        return id;
    }

    /// <summary>Il destinatario ritira il file (come <c>done</c>): sparisce anche per chi l'ha mandato.</summary>
    public void PickUp(string id)
    {
        lock (_lock)
        {
            Files.Remove(id);
            Uploads.Remove(id);
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath.TrimStart('/');
        var parts = path.Split('/');
        var method = request.Method;
        lock (_lock)
            Calls.Add(method + " " + path);

        bool isNew = path.StartsWith("v1/vpn/files/uploads", StringComparison.Ordinal) || path.EndsWith("/content") || path.EndsWith("/done");
        if (isNew && !NewRoutes)
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        if (!request.Headers.TryGetValues("X-Device-Name", out var device) || string.IsNullOrWhiteSpace(device.FirstOrDefault()))
            return Error(HttpStatusCode.BadRequest, "device_unknown", "Questo PC non è registrato.");

        if (method == HttpMethod.Post && path == "v1/vpn/files/uploads")
            return await StartAsync(request, ct);
        if (parts is ["v1", "vpn", "files", "uploads", var uid, "parts", var n] && method == HttpMethod.Put)
            return await PutAsync(request, uid, n, ct);
        if (parts is ["v1", "vpn", "files", "uploads", var gid] && method == HttpMethod.Get)
        {
            lock (_lock)
                return Uploads.TryGetValue(gid, out var up) ? Json(HttpStatusCode.OK, UploadView(gid, up)) : UploadNotFound();
        }
        if (parts is ["v1", "vpn", "files", "uploads", var cid, "complete"] && method == HttpMethod.Post)
            return await CompleteAsync(cid, ct);
        if (parts is ["v1", "vpn", "files", "uploads", var did] && method == HttpMethod.Delete)
            return await DeleteAsync(did, ct);
        if (parts is ["v1", "vpn", "files", var fid, "content"] && method == HttpMethod.Get)
            return await ContentAsync(request, fid, ct);
        if (parts is ["v1", "vpn", "files", var doneId, "done"] && method == HttpMethod.Post)
        {
            if (DoneGate is { } gate)
            {
                Interlocked.Increment(ref _doneWaiting);
                await gate.WaitAsync(ct);
            }
            lock (_lock)
            {
                Done.Add(doneId);
                if (!Files.ContainsKey(doneId))
                    return NotFound();
                PickUp(doneId);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
        }
        if (parts is ["v1", "vpn", "files", var rid, "reject"] && method == HttpMethod.Post)
        {
            lock (_lock)
            {
                Rejected.Add(rid);
                if (!Files.ContainsKey(rid))
                    return NotFound();
                PickUp(rid);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
        }
        if (path == "v1/vpn/files" && method == HttpMethod.Post)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            var id = Guid.NewGuid().ToString("N");
            lock (_lock)
                Files[id] = new Stored("Ufficio", query["to"]!, query["name"]!, body);
            return Json(HttpStatusCode.Created, new { id, from = "Ufficio", to = query["to"], name = query["name"], size = body.Length });
        }
        if (parts is ["v1", "vpn", "files", var aid, "accept"] && method == HttpMethod.Post)
        {
            Stored? file;
            lock (_lock)
                Files.TryGetValue(aid, out file);
            if (file is null)
                return NotFound();
            PickUp(aid); // cancellato solo a scaricamento finito
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file.Data) };
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private async Task<HttpResponseMessage> StartAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (StartAnswer?.Invoke() is { } special)
            return special;
        var req = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct)).RootElement;
        var name = req.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "";
        if (name.Length == 0 || name.IndexOfAny(['/', '\\']) >= 0)
            return Error(HttpStatusCode.BadRequest, "invalid_file_name", "Nome del file non valido (niente percorsi o caratteri speciali).");
        if (!req.TryGetProperty("size", out var sz) || sz.ValueKind != JsonValueKind.Number || sz.GetInt64() < 0)
            return Error(HttpStatusCode.BadRequest, "invalid_size", "Serve la grandezza del file in byte (size, da 0 in su).");
        var size = sz.GetInt64();
        var to = req.GetProperty("to").GetString()!;
        lock (_lock)
        {
            // Allo spazio libero si tolgono i byte che i caricamenti non finiti devono ancora scrivere.
            if (FreeBytes is { } free)
            {
                var usable = free - Uploads.Values.Where(u => !u.Ready).Sum(u => u.Size - u.Received.Sum(i => Math.Min(PartSize, u.Size - i * PartSize)));
                if (size > usable)
                    return Error(HttpStatusCode.InsufficientStorage, "server_full",
                        $"Sul server ci sono {FormatBytes(Math.Max(0, usable))} liberi: il file ne occupa {FormatBytes(size)}.");
            }
            var id = Guid.NewGuid().ToString("N");
            Uploads[id] = new Upload { To = to, Name = name, Size = size, Data = new byte[size] };
            return Json(HttpStatusCode.Created, new { id, partSize = PartSize, parts = Count(size) });
        }
    }

    private async Task<HttpResponseMessage> PutAsync(HttpRequestMessage request, string uid, string n, CancellationToken ct)
    {
        lock (_lock)
        {
            Puts.Add(n is { Length: > 0 } && long.TryParse(n, out var asked) ? asked : -1);
            MaxPutsAtOnce = Math.Max(MaxPutsAtOnce, ++_putsNow);
        }
        try
        {
            if (BeforePut is not null && await BeforePut(uid, long.TryParse(n, out var hooked) ? hooked : -1, ct) is { } special)
                return special;
            return await PutCheckedAsync(request, uid, n, ct);
        }
        finally
        {
            lock (_lock)
                _putsNow--;
        }
    }

    /// <summary>I controlli del server vero, nello stesso ordine.</summary>
    private async Task<HttpResponseMessage> PutCheckedAsync(HttpRequestMessage request, string uid, string n, CancellationToken ct)
    {
        Upload? up;
        lock (_lock)
        {
            if (!Uploads.TryGetValue(uid, out up))
                return UploadNotFound();
            if (up.Ready)
                return UploadClosed();
        }
        if (!long.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index >= Count(up.Size))
            return Error(HttpStatusCode.BadRequest, "invalid_part", up.Size == 0
                ? "Questo file è vuoto: non ha pezzi, si completa subito."
                : $"Numero del pezzo non valido: vanno da 0 a {Count(up.Size) - 1}.");
        var sha = request.Headers.TryGetValues(VpnFileTransferClient.PartShaHeader, out var v) ? v.Single() : "";
        if (sha.Length != 64)
            return Error(HttpStatusCode.BadRequest, "part_sha_missing", $"Serve l'intestazione {VpnFileTransferClient.PartShaHeader}.");
        var length = (int)Math.Min(PartSize, up.Size - index * PartSize);
        if (request.Content?.Headers.ContentLength is { } declared && declared != length)
            return PartSizeError(length);

        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            // Interrotto da chi manda (pausa): non conta.
            ct.ThrowIfCancellationRequested();
            if (body.Length != length)
                return PartSizeError(length);
            if (!string.Equals(sha, Sha(body), StringComparison.OrdinalIgnoreCase))
                return Error((HttpStatusCode)422, "part_corrupt", "Il pezzo è arrivato rovinato (lo SHA-256 non corrisponde): rimandalo.");
            lock (_lock)
            {
                // Mentre arrivava il corpo il caricamento può essere stato completato, annullato o chiuso.
                if (up.Closing)
                    return UploadClosed();
                if (!Uploads.TryGetValue(uid, out var now) || !ReferenceEquals(now, up))
                    return UploadNotFound();
                if (up.Ready)
                    return UploadClosed();
                body.CopyTo(up.Data, index * PartSize);
                up.Received.Add(index);
                SavedParts.Add(index);
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    /// <summary>Chiude il caricamento ai pezzi nuovi e aspetta quelli in scrittura (come _uploads.CloseAsync del server).</summary>
    private async Task<IDisposable?> CloseAsync(string id, CancellationToken ct)
    {
        Upload? up;
        lock (_lock)
            Uploads.TryGetValue(id, out up);
        if (up is null)
            return null;
        await up.CloseGate.WaitAsync(ct);
        lock (_lock)
            up.Closing = true;
        return new Closer(this, up);
    }

    private sealed class Closer(FakeFilesServer server, Upload up) : IDisposable
    {
        public void Dispose()
        {
            lock (server._lock)
                up.Closing = false;
            up.CloseGate.Release();
        }
    }

    private async Task<HttpResponseMessage> CompleteAsync(string cid, CancellationToken ct)
    {
        lock (_lock)
        {
            Completes.Add(cid);
            if (!Uploads.ContainsKey(cid))
                return UploadNotFound();
        }
        var closing = await CloseAsync(cid, ct);
        // Da qui il server va fino in fondo anche se chi ha chiamato si stanca e chiude (l'impronta di un file grande): chi
        // chiama smette solo di aspettare, e il caricamento resta chiuso finché il lavoro non è finito.
        var work = Task.Run(async () =>
        {
            using (closing)
                return await CompleteClosedAsync(cid, closing is not null);
        });
        return await work.WaitAsync(ct);
    }

    private async Task<HttpResponseMessage> CompleteClosedAsync(string cid, bool closed)
    {
        Upload? up;
        lock (_lock)
        {
            // Dopo l'attesa si rilegge: un altro complete o un annullamento può essere passato prima.
            if (!closed || !Uploads.TryGetValue(cid, out up))
                return UploadNotFound();
            if (up.Ready)
                return Json(HttpStatusCode.Created, View(cid, up)); // già completato: stessa risposta (la prima si era persa)
            var missing = Enumerable.Range(0, (int)Count(up.Size)).Select(i => (long)i).Where(i => !up.Received.Contains(i)).ToArray();
            if (missing.Length > 0)
                return Json(HttpStatusCode.Conflict, new { error = "parts_missing", message = $"Mancano {missing.Length} pezzi: mandali e riprova.", missing });
        }
        if (BeforeComplete is not null && await BeforeComplete(cid, CancellationToken.None) is { } special)
            return special;
        lock (_lock)
        {
            if (!Uploads.ContainsKey(cid))
                return UploadNotFound();
            up.Ready = true;
            Files[cid] = new Stored("Ufficio", up.To, up.Name, up.Data);
        }
        return AfterComplete?.Invoke(cid) ?? Json(HttpStatusCode.Created, View(cid, up));
    }

    private async Task<HttpResponseMessage> DeleteAsync(string did, CancellationToken ct)
    {
        lock (_lock)
        {
            Deleted.Add(did);
            if (!Uploads.ContainsKey(did))
                return UploadNotFound();
        }
        using var closing = await CloseAsync(did, ct);
        lock (_lock)
        {
            if (closing is null || !Uploads.TryGetValue(did, out var up))
                return UploadNotFound();
            if (up.Ready)
                return Error(HttpStatusCode.Conflict, "upload_closed", "Il file è già pronto per il destinatario: ora lo può solo rifiutare lui.");
            Uploads.Remove(did);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    private async Task<HttpResponseMessage> ContentAsync(HttpRequestMessage request, string fid, CancellationToken ct)
    {
        Stored? file;
        lock (_lock)
            Files.TryGetValue(fid, out file);
        if (file is null)
            return NotFound();
        var ranges = request.Headers.Range?.Ranges.ToList() ?? [];
        var range = ranges.Count == 1 ? ranges[0] : null; // più intervalli: tutto il file con 200
        var from = range?.From ?? 0;
        lock (_lock)
        {
            Ranges.Add(range is null ? "tutto" : $"{range.From}-{range.To}");
            MaxRangesAtOnce = Math.Max(MaxRangesAtOnce, ++_rangesNow);
        }
        try
        {
            if (BeforeRange is not null && await BeforeRange(from, ct) is { } special)
                return special;
            var data = Serve(file.Data);
            HttpResponseMessage r;
            if (range is not null && from >= data.Length)
            {
                r = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new ByteArrayContent([]) };
                r.Content.Headers.ContentRange = new ContentRangeHeaderValue(data.Length);
                return r;
            }
            var to = Math.Min(range?.To ?? data.Length - 1, data.Length - 1);
            r = new HttpResponseMessage(range is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(data[(int)from..(int)(to + 1)]),
            };
            if (range is not null)
                r.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, data.Length);
            r.Headers.Add("X-File-Name", Uri.EscapeDataString(file.Name));
            if (ShaHeader(file.Data) is { } sha)
                r.Headers.Add(VpnFileTransferClient.FileShaHeader, sha);
            return r;
        }
        finally
        {
            lock (_lock)
                _rangesNow--;
        }
    }

    private object View(string id, Upload up) => new { id, from = "Ufficio", to = up.To, name = up.Name, size = up.Size, createdUtc = up.CreatedUtc };

    private object UploadView(string id, Upload up) => new
    {
        id, to = up.To, name = up.Name, size = up.Size, partSize = PartSize, parts = Count(up.Size),
        state = up.Ready ? "ready" : "uploading", createdUtc = up.CreatedUtc,
        // Pronto: tutti i pezzi ci sono (un'app che non guarda lo stato chiama complete e riceve la stessa risposta).
        received = up.Ready ? Enumerable.Range(0, (int)Count(up.Size)).Select(i => (long)i).ToArray() : up.Received.Order().ToArray(),
    };

    private long Count(long size) => size / PartSize + (size % PartSize == 0 ? 0 : 1);

    /// <summary>Come FormatBytes del server: «12,3 GB», «512,0 MB», «3,5 KB», «100 byte».</summary>
    public static string FormatBytes(long bytes)
    {
        static string One(double v, string unit) => v.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',') + " " + unit;
        return bytes switch
        {
            >= 1L << 30 => One(bytes / (double)(1L << 30), "GB"),
            >= 1L << 20 => One(bytes / (double)(1L << 20), "MB"),
            >= 1L << 10 => One(bytes / (double)(1L << 10), "KB"),
            _ => bytes + " byte",
        };
    }

    private static HttpResponseMessage NotFound() => Error(HttpStatusCode.NotFound, "not_found", "Nessun file in arrivo con questo identificativo.");

    private static HttpResponseMessage UploadNotFound() => Error(HttpStatusCode.NotFound, "upload_not_found",
        "Nessun caricamento con questo identificativo da questo PC: forse è scaduto o è stato annullato. Ricomincia da capo.");

    private static HttpResponseMessage UploadClosed() => Error(HttpStatusCode.Conflict, "upload_closed",
        "Il caricamento è già finito: il file è pronto per il destinatario.");

    private static HttpResponseMessage PartSizeError(long expected) =>
        Error(HttpStatusCode.BadRequest, "part_size", $"Lunghezza del pezzo sbagliata: dev'essere di {expected} byte.");

    public static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Error(HttpStatusCode status, string code, string message) =>
        Json(status, new { error = code, message });
}

/// <summary>
/// I trasferimenti a pezzi (contratto «File fra i PC senza limite»): pezzi in parallelo, pausa e ripresa, ripresa dopo un
/// riavvio, file cambiato, ripiego sulla rotta vecchia, Range, SHA sbagliato, 507, annulla.
/// </summary>
public sealed class VpnTransfersTests : IDisposable
{
    private readonly string _dir = Path.Combine(AppPaths.TestRoot!, "trasferimenti-" + Guid.NewGuid().ToString("N"));
    private readonly FakeFilesServer _server = new();
    private readonly VpnFileTransferClient _client;
    private readonly List<TimeSpan> _delays = [];
    private readonly List<string> _notices = [];
    /// <summary>I file in arrivo salvati (<see cref="VpnTransferManager.Received"/>): nome e percorso.</summary>
    private readonly List<(string Name, string Path)> _received = [];
    private readonly List<VpnTransferManager> _managers = [];
    private int _parallel = 4;

    public VpnTransfersTests()
    {
        Directory.CreateDirectory(_dir);
        _client = new VpnFileTransferClient("https://server.example.com:8443", "Ufficio", _server);
    }

    public void Dispose()
    {
        foreach (var m in _managers)
            m.Dispose();
        _client.Dispose();
        try { Directory.Delete(_dir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private sealed class FixedCaller(VpnFileTransferClient client) : IVpnFileCaller
    {
        public Task<T> CallVpnFilesAsync<T>(Func<VpnFileTransferClient, string, Task<T>> call, CancellationToken ct = default) =>
            call(client, "tok");
    }

    private string State => Path.Combine(_dir, "stato");
    private string Arrivals => Path.Combine(_dir, "arrivi");
    private string Locks => Path.Combine(_dir, "lucchetti");

    private VpnTransferManager Manager(VpnFileTransferClient? client = null)
    {
        var m = new VpnTransferManager(new VpnFileServer(new FixedCaller(client ?? _client)), State, () => _parallel,
            delay: (d, ct) =>
            {
                lock (_delays)
                    _delays.Add(d);
                return Task.Delay(1, ct);
            }, log: _ => { }, receivePartSize: 10, receiveLocks: Locks);
        m.Notice += (_, line) =>
        {
            lock (_notices)
                _notices.Add(line);
        };
        m.Received += (t, path) =>
        {
            lock (_received)
                _received.Add((t.Name, path));
        };
        _managers.Add(m);
        return m;
    }

    private string NewFile(int size, string name = "relazione.bin")
    {
        var data = new byte[size];
        new Random(size).NextBytes(data);
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    /// <summary>Aspetta una condizione, letta col lucchetto del server finto (i suoi elenchi cambiano da altri thread).</summary>
    private async Task Until(Func<bool> condition)
    {
        bool Check()
        {
            lock (_server.Uploads)
                return condition();
        }
        for (var i = 0; i < 500 && !Check(); i++)
            await Task.Delay(10);
        Assert.True(Check(), "condizione non arrivata in tempo");
    }

    // --- Invio ---

    [Fact]
    public async Task Invio_APezziInParallelo_QuattroAllaVolta_EIlFileArrivaUguale()
    {
        var path = NewFile(95);
        var four = new TaskCompletionSource();
        var waiting = 0;
        _server.BeforePut = async (_, _, ct) =>
        {
            if (Interlocked.Increment(ref waiting) == 4)
                four.TrySetResult();
            await four.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            return null;
        };
        var m = Manager();

        var t = m.Send("PC-AZIENDA", "PC-AZIENDA", path);
        await m.WaitAsync(t);

        Assert.Equal(4, _server.MaxPutsAtOnce);
        var stored = Assert.Single(_server.Files.Values);
        Assert.Equal(await File.ReadAllBytesAsync(path), stored.Data);
        Assert.Equal(("PC-AZIENDA", "relazione.bin"), (stored.To, stored.Name));
        Assert.Equal(Enumerable.Range(0, 10).Select(i => (long)i), _server.Puts.Order());
        Assert.Contains("«relazione.bin» inviato a PC-AZIENDA.", _notices);
        Assert.Empty(m.Transfers);
        Assert.Empty(Directory.GetFiles(State));                  // finito: niente stato da riprendere
    }

    [Fact]
    public async Task Invio_SceltaDaUnoAOtto_UnoVuolDireUnPezzoAllaVolta()
    {
        _parallel = 1;
        var m = Manager();
        await m.WaitAsync(m.Send("PC-AZIENDA", "PC-AZIENDA", NewFile(55)));
        Assert.Equal(1, _server.MaxPutsAtOnce);
        _parallel = 50;                                           // oltre 8 vale 8
        await m.WaitAsync(m.Send("PC-AZIENDA", "PC-AZIENDA", NewFile(200, "grande.bin")));
        Assert.True(_server.MaxPutsAtOnce <= VpnTransferManager.MaxParallel);
    }

    [Fact]
    public async Task Invio_PausaERipresa_SiMandanoSoloIPezziCheMancano()
    {
        _parallel = 1;
        var path = NewFile(100);
        var hold = new TaskCompletionSource();
        _server.BeforePut = async (_, index, ct) =>
        {
            if (index >= 3)
                await hold.Task.WaitAsync(ct);                    // il quarto pezzo resta in viaggio
            return null;
        };
        var m = Manager();
        var t = m.Send("PC-AZIENDA", "PC-AZIENDA", path);
        await Until(() => _server.Puts.Contains(3));

        m.Pause(t);
        await m.WaitAsync(t);

        Assert.Equal(VpnTransferState.Paused, t.State);
        Assert.False(t.CanPause);
        Assert.True(t.CanResume);
        Assert.Equal([0, 1, 2], _server.Uploads.Values.Single().Received.Order());
        Assert.Equal(30, t.Transferred);                          // il pezzo interrotto non conta

        _server.BeforePut = null;
        m.Resume(t);
        await m.WaitAsync(t);

        Assert.Contains(_server.Calls, c => c.StartsWith("GET v1/vpn/files/uploads/", StringComparison.Ordinal));
        Assert.Equal(1, _server.Puts.Count(i => i == 0));          // quelli già arrivati non si rimandano
        Assert.Equal(1, _server.Puts.Count(i => i == 2));
        Assert.Equal(await File.ReadAllBytesAsync(path), _server.Files.Values.Single().Data);
    }

    [Fact]
    public async Task Invio_RipresaDopoIlRiavvio_InPausaRestaInPausa_SenoRiparteDaSolo()
    {
        _parallel = 1;
        var paused = NewFile(60, "pausa.bin");
        var running = NewFile(70, "via.bin");
        var hold = new TaskCompletionSource();
        _server.BeforePut = async (_, index, ct) =>
        {
            if (index >= 2)
                await hold.Task.WaitAsync(ct);
            return null;
        };
        var first = Manager();
        var a = first.Send("PC-AZIENDA", "PC-AZIENDA", paused);
        var b = first.Send("PC-CASA", "PC-CASA", running);
        await Until(() => _server.Uploads.Values.Count(u => u.Received.Count == 2) == 2);
        first.Pause(a);
        first.Dispose();                                          // chiusura dell'app: lo stato è già sul disco
        await first.WaitAsync(a);
        await first.WaitAsync(b);
        _server.BeforePut = null;

        var second = Manager();
        second.Load();

        var resumed = second.Transfers.Single(t => t.Name == "via.bin");
        var stillPaused = second.Transfers.Single(t => t.Name == "pausa.bin");
        Assert.Equal(VpnTransferState.Paused, stillPaused.State);
        await second.WaitAsync(resumed);
        Assert.Contains(_server.Files.Values, f => f.Name == "via.bin" && f.Data.SequenceEqual(File.ReadAllBytes(running)));

        second.Resume(stillPaused);
        await second.WaitAsync(stillPaused);
        Assert.Contains(_server.Files.Values, f => f.Name == "pausa.bin" && f.Data.SequenceEqual(File.ReadAllBytes(paused)));
        Assert.Equal(2, _server.Calls.Count(c => c == "POST v1/vpn/files/uploads")); // nessun caricamento ricominciato
        Assert.Empty(second.Transfers);
    }

    [Fact]
    public async Task Invio_FileCambiatoMentreEraInPausa_SiAnnullaELoSiDice()
    {
        _parallel = 1;
        var path = NewFile(50);
        var hold = new TaskCompletionSource();
        _server.BeforePut = async (_, index, ct) =>
        {
            if (index >= 1)
                await hold.Task.WaitAsync(ct);
            return null;
        };
        var m = Manager();
        var t = m.Send("PC-AZIENDA", "PC-AZIENDA", path);
        await Until(() => _server.Puts.Contains(1));
        m.Pause(t);
        await m.WaitAsync(t);
        await File.AppendAllTextAsync(path, "altro");
        _server.BeforePut = null;
        var id = _server.Uploads.Keys.Single();

        m.Resume(t);
        await m.WaitAsync(t);

        Assert.Contains(id, _server.Deleted);                     // DELETE sul server
        Assert.Contains(_notices, n => n.Contains("cambiato"));
        Assert.Empty(m.Transfers);
        Assert.Empty(_server.Files);
    }

    [Fact]
    public async Task Invio_ServerVecchio_404_SiUsaLaRottaVecchia_SenzaPausa()
    {
        _server.NewRoutes = false;
        var path = NewFile(42);
        var m = Manager();

        var t = m.Send("PC-AZIENDA", "PC-AZIENDA", path);
        await m.WaitAsync(t);

        Assert.True(t.Legacy);
        Assert.False(t.CanPause);
        Assert.Equal(await File.ReadAllBytesAsync(path), _server.Files.Values.Single().Data);
        Assert.Contains("POST v1/vpn/files", _server.Calls);
        Assert.Contains("«relazione.bin» inviato a PC-AZIENDA.", _notices);
    }

    [Fact]
    public async Task Invio_IlServerHaPersoIlCaricamento_SiRicominciaDaCapoUnaVolta_DicendoloE_PoiBasta()
    {
        _parallel = 1;
        var path = NewFile(40);
        var lost = 0;
        _server.BeforePut = (id, index, _) =>
        {
            if (index == 2 && Interlocked.Increment(ref lost) <= 1)
            {
                lock (_server.Uploads)
                    _server.Uploads.Remove(id);                    // scaduto sul server
            }
            return Task.FromResult<HttpResponseMessage?>(null);
        };
        var m = Manager();
        await m.WaitAsync(m.Send("PC-AZIENDA", "PC-AZIENDA", path));

        Assert.Equal(2, _server.Calls.Count(c => c == "POST v1/vpn/files/uploads"));
        Assert.Contains(_notices, n => n.Contains("ricomincio da capo"));
        Assert.Equal(await File.ReadAllBytesAsync(path), _server.Files.Values.Single().Data);

        // La seconda volta no: si dice e ci si ferma.
        _server.Files.Clear();
        lost = -10;
        _server.BeforePut = (id, index, _) =>
        {
            if (index == 1)
                lock (_server.Uploads)
                    _server.Uploads.Remove(id);
            return Task.FromResult<HttpResponseMessage?>(null);
        };
        _notices.Clear();
        await m.WaitAsync(m.Send("PC-AZIENDA", "PC-AZIENDA", NewFile(30, "due.bin")));
        Assert.Equal(2, _notices.Count);
        Assert.Contains("ricomincio da capo", _notices[0]);
        Assert.StartsWith("Nessun caricamento con questo identificativo da questo PC", _notices[1]); // il messaggio del server
        Assert.Empty(_server.Files);
    }

    [Fact]
    public async Task Invio_ReteO503_SiRiprova_ConAtteseCrescenti()
    {
        _parallel = 1;
        var failures = 0;
        _server.BeforePut = (_, index, _) =>
        {
            if (index == 1 && failures < 3)
            {
                failures++;
                return failures == 2
                    ? throw new HttpRequestException("rete giù")
                    : Task.FromResult<HttpResponseMessage?>(FakeFilesServer.Error(HttpStatusCode.ServiceUnavailable, "error", "giù"));
            }
            return Task.FromResult<HttpResponseMessage?>(null);
        };
        var m = Manager();
        var path = NewFile(30);
        await m.WaitAsync(m.Send("PC-AZIENDA", "PC-AZIENDA", path));

        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], _delays);
        Assert.Equal(await File.ReadAllBytesAsync(path), _server.Files.Values.Single().Data);
        Assert.Equal(TimeSpan.FromSeconds(60), VpnTransferManager.Backoff(6));
        Assert.Equal(TimeSpan.FromSeconds(60), VpnTransferManager.Backoff(40));
    }

    [Fact]
    public async Task Invio_507ServerPieno_SiDiceQuantoSpazioC_E_NonSiRiprova()
    {
        _server.FreeBytes = 12;
        var m = Manager();

        await m.WaitAsync(m.Send("PC-AZIENDA", "PC-AZIENDA", NewFile(20)));

        Assert.Equal(["Sul server ci sono 12 byte liberi: il file ne occupa 20 byte."], _notices);
        Assert.Empty(_delays);
        Assert.Empty(m.Transfers);
        Assert.Empty(Directory.GetFiles(State));
    }

    [Fact]
    public async Task Invio_Annulla_DeleteSulServer_ENienteDaRiprendere()
    {
        _parallel = 1;
        var hold = new TaskCompletionSource();
        _server.BeforePut = async (_, index, ct) =>
        {
            if (index >= 1)
                await hold.Task.WaitAsync(ct);
            return null;
        };
        var m = Manager();
        var removed = new List<VpnTransfer>();
        m.Removed += removed.Add;
        var t = m.Send("PC-AZIENDA", "PC-AZIENDA", NewFile(50));
        await Until(() => _server.Puts.Contains(1));
        var id = _server.Uploads.Keys.Single();

        await m.CancelAsync(t);

        Assert.Contains(id, _server.Deleted);
        Assert.Empty(_server.Uploads);
        Assert.Equal([t], removed);
        Assert.Empty(m.Transfers);
        Assert.Empty(Directory.GetFiles(State));
    }

    // --- complete, DELETE e i loro 409/404 (punti del contratto di rdpm-sync 1.4.0) ---

    [Fact]
    public void Client_CompleteEDelete_AspettanoAlmenoMezzOra()
    {
        Assert.True(VpnFileTransferClient.CloseTimeout >= TimeSpan.FromMinutes(30));
    }

    [Fact]
    public async Task Invio_AnnullatoMentreIlServerCalcolaLImpronta_IlDeleteAspetta_E_SeEGiaProntoLoSiDice()
    {
        _parallel = 1;
        var path = NewFile(30);
        var hashing = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        _server.BeforeComplete = async (_, _) =>
        {
            hashing.TrySetResult();
            await release.Task; // un file grande: minuti
            return null;
        };
        // Un client con il limite corto di 100 ms: il DELETE non deve usarlo.
        using var client = new VpnFileTransferClient("https://server.example.com:8443", "Ufficio", _server,
            timeout: TimeSpan.FromMilliseconds(100));
        var m = Manager(client);
        var t = m.Send("PC-AZIENDA", "PC-AZIENDA", path);
        await hashing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(VpnTransferState.Checking, t.State);
        var id = _server.Uploads.Keys.Single();

        var cancel = m.CancelAsync(t);
        await Until(() => _server.Deleted.Contains(id));
        await Task.Delay(400);                                  // ben oltre i 100 ms del limite corto
        Assert.False(cancel.IsCompleted);                       // il DELETE aspetta la fine di complete

        release.TrySetResult();
        await cancel.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(["«relazione.bin» era già pronto per PC-AZIENDA: non si può più annullare, ora può solo rifiutarlo chi lo riceve."],
            _notices);
        Assert.Single(_server.Files);                           // il file resta al destinatario
        Assert.Empty(m.Transfers);
        Assert.Empty(Directory.GetFiles(State));
    }

    [Fact]
    public async Task Invio_UnPezzoRiceve409UploadClosed_NonSiRimandaNiente_SiChiamaComplete()
    {
        _parallel = 1;
        var path = NewFile(50);
        var bytes = await File.ReadAllBytesAsync(path);
        _server.BeforePut = (id, index, _) =>
        {
            if (index == 2)
                lock (_server.Uploads)
                {
                    // Un complete di prima è già passato (la risposta si era persa): il file è pronto.
                    var up = _server.Uploads[id];
                    up.Data = bytes;
                    up.Received = [0, 1, 2, 3, 4];
                    up.Ready = true;
                    _server.Files[id] = new FakeFilesServer.Stored("Ufficio", up.To, up.Name, bytes);
                }
            return Task.FromResult<HttpResponseMessage?>(null);
        };
        var m = Manager();

        await m.WaitAsync(m.Send("PC-AZIENDA", "PC-AZIENDA", path));

        Assert.Equal([0, 1, 2], _server.Puts);                  // dopo il 409 nessun altro pezzo, e nessuno rimandato
        Assert.Single(_server.Completes);                       // complete risponde di nuovo 201
        Assert.Contains("«relazione.bin» inviato a PC-AZIENDA.", _notices);
        Assert.Empty(_delays);
        Assert.Empty(Directory.GetFiles(State));
    }

    [Fact]
    public async Task Invio_SoloPartsMissingFaRimandareIPezzi_QuelliCheMancano()
    {
        _parallel = 1;
        var path = NewFile(50);
        var lost = 0;
        _server.BeforePut = (_, index, _) => Task.FromResult(index == 3 && Interlocked.Increment(ref lost) == 1
            ? new HttpResponseMessage(HttpStatusCode.NoContent)  // risposta buona, ma il pezzo non è stato salvato
            : null);
        var m = Manager();

        await m.WaitAsync(m.Send("PC-AZIENDA", "PC-AZIENDA", path));

        Assert.Equal(2, _server.Completes.Count);               // 409 parts_missing, poi 201
        Assert.Equal(2, _server.Puts.Count(i => i == 3));       // solo il pezzo che mancava
        Assert.Equal(6, _server.Puts.Count);
        Assert.Equal(await File.ReadAllBytesAsync(path), _server.Files.Values.Single().Data);
    }

    [Fact]
    public async Task Invio_RispostaDiCompletePersa_PoiIl404_NonSiRicomincia_ProbabilmenteRicevuto()
    {
        var path = NewFile(30);
        var first = true;
        _server.AfterComplete = id =>
        {
            if (!first)
                return null;
            first = false;
            _server.PickUp(id); // il destinatario l'ha già ritirato
            return FakeFilesServer.Error(HttpStatusCode.BadGateway, "bad_gateway", "Risposta persa.");
        };
        var m = Manager();

        await m.WaitAsync(m.Send("PC-AZIENDA", "PC-AZIENDA", path));

        Assert.Equal(1, _server.Calls.Count(c => c == "POST v1/vpn/files/uploads")); // non si ricomincia da capo
        Assert.Equal(["Il server non ha più «relazione.bin»: era già completo, quindi probabilmente PC-AZIENDA l'ha già ricevuto."],
            _notices);
        Assert.Empty(m.Transfers);
        Assert.Empty(Directory.GetFiles(State));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Invio_AppChiusaDuranteComplete_AlRiavvio_NienteRicominciaNePezziRimandati(bool pickedUp)
    {
        _parallel = 1;
        var path = NewFile(30);
        var hashing = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        _server.BeforeComplete = async (_, _) =>
        {
            hashing.TrySetResult();
            await release.Task;
            return null;
        };
        var first = Manager();
        var t = first.Send("PC-AZIENDA", "PC-AZIENDA", path);
        await hashing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var id = _server.Uploads.Keys.Single();
        first.Dispose();                                        // l'app si chiude mentre il server calcola l'impronta
        await first.WaitAsync(t);
        release.TrySetResult();                                 // il server finisce lo stesso
        await Until(() => _server.Files.ContainsKey(id));
        if (pickedUp)
            _server.PickUp(id);
        _server.BeforeComplete = null;
        File.AppendAllText(path, "cambiato dopo complete"); // il file sul disco non conta più: il server ha già tutto
        var puts = _server.Puts.Count;

        var again = Manager();
        again.Load();
        await Until(() => again.Transfers.Count == 0);

        Assert.Equal(1, _server.Calls.Count(c => c == "POST v1/vpn/files/uploads"));
        Assert.Equal(puts, _server.Puts.Count);
        Assert.Empty(_server.Deleted);
        Assert.Equal(pickedUp
            ? "Il server non ha più «relazione.bin»: era già completo, quindi probabilmente PC-AZIENDA l'ha già ricevuto."
            : "«relazione.bin» inviato a PC-AZIENDA.", Assert.Single(_notices));
        Assert.Empty(Directory.GetFiles(State));
    }

    [Fact]
    public async Task Client_RangeFuoriDalFile_416()
    {
        var (file, _) = Offered(25);
        var ex = await Assert.ThrowsAsync<SyncServerException>(() => _client.ReadRangeAsync("tok", file.Id, 30, new byte[10]));
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, ex.Status);
    }

    [Fact]
    public async Task InCorso_FaAspettareLAggiornamentoAutomatico_InPausaNo()
    {
        _parallel = 1;
        var hold = new TaskCompletionSource();
        _server.BeforePut = async (_, index, ct) =>
        {
            if (index >= 1)
                await hold.Task.WaitAsync(ct);
            return null;
        };
        var m = Manager();
        Assert.False(m.AnyActive);
        var t = m.Send("PC-AZIENDA", "PC-AZIENDA", NewFile(40));
        Assert.True(m.AnyActive);
        await Until(() => _server.Puts.Contains(1));
        Assert.True(m.AnyActive);

        m.Pause(t);
        await m.WaitAsync(t);
        Assert.Equal(VpnTransferState.Paused, t.State);
        Assert.False(m.AnyActive);                              // in pausa resta in pausa anche dopo il riavvio

        hold.TrySetResult();
        m.Resume(t);
        Assert.True(m.AnyActive);
        await m.WaitAsync(t);
        Assert.False(m.AnyActive);
    }

    [Fact]
    public async Task Invio_FileVuoto_ZeroPezzi_SiCompletaSubito()
    {
        var m = Manager();
        await m.WaitAsync(m.Send("PC-AZIENDA", "PC-AZIENDA", NewFile(0, "vuoto.txt")));
        Assert.Empty(_server.Puts);
        Assert.Empty(_server.Files.Values.Single().Data);
    }

    // --- Ricezione ---

    private (IncomingFile File, byte[] Data) Offered(int size, string name = "foto.jpg")
    {
        var data = new byte[size];
        new Random(size + 7).NextBytes(data);
        var id = _server.AddFile("PC-CASA", name, data);
        return (new IncomingFile(id, "PC-CASA", name, size, DateTimeOffset.UnixEpoch), data);
    }

    [Fact]
    public async Task Ricezione_APezziConRange_InParallelo_PoiSiChiamaDone()
    {
        var (file, data) = Offered(95);
        // I primi quattro pezzi aspettano di essere tutti in viaggio insieme: il parallelo si vede senza dipendere dai tempi.
        var four = new TaskCompletionSource();
        var waiting = 0;
        _server.BeforeRange = async (_, ct) =>
        {
            if (Interlocked.Increment(ref waiting) == 4)
                four.TrySetResult();
            await four.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            return null;
        };
        var m = Manager();

        var t = m.Receive(file, Arrivals)!;
        Assert.True(m.Knows(file.Id));
        await m.WaitAsync(t);

        var saved = Path.Combine(Arrivals, "foto.jpg");
        Assert.Equal(data, await File.ReadAllBytesAsync(saved));
        Assert.Equal(10, _server.Ranges.Count);
        Assert.Contains("0-9", _server.Ranges);
        Assert.Contains("90-94", _server.Ranges);                // l'ultimo pezzo è più corto
        Assert.Equal(4, _server.MaxRangesAtOnce);
        Assert.Equal(1, m.HashesComputed);                      // con X-File-Sha256 l'impronta si controlla
        Assert.Equal([file.Id], _server.Done);
        Assert.Equal([("foto.jpg", saved)], _received);         // un solo avviso, quello a file salvato
        Assert.Empty(_notices);
        Assert.Empty(Directory.GetFiles(Arrivals, "*.part"));
        Assert.False(m.Knows(file.Id));
    }

    [Fact]
    public async Task Ricezione_PausaERipresaDopoIlRiavvio_SiScaricanoSoloIPezziCheMancano()
    {
        _parallel = 1;
        var (file, data) = Offered(80);
        var hold = new TaskCompletionSource();
        _server.BeforeRange = async (from, ct) =>
        {
            if (from >= 30)
                await hold.Task.WaitAsync(ct);
            return null;
        };
        var first = Manager();
        var t = first.Receive(file, Arrivals)!;
        await Until(() => _server.Ranges.Contains("30-39"));
        first.Pause(t);
        await first.WaitAsync(t);
        Assert.Equal(VpnTransferState.Paused, t.State);
        Assert.Single(Directory.GetFiles(Arrivals, "foto.jpg.part"));
        first.Dispose();
        _server.BeforeRange = null;

        var second = Manager();
        second.Load();
        var again = Assert.Single(second.Transfers);
        Assert.Equal(VpnTransferState.Paused, again.State);
        Assert.Equal(30, again.Transferred);
        Assert.True(second.Knows(file.Id));
        second.Resume(again);
        await second.WaitAsync(again);

        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(Arrivals, "foto.jpg")));
        Assert.Equal(1, _server.Ranges.Count(r => r == "0-9"));   // quelli già arrivati non si riscaricano
        Assert.Equal(2, _server.Ranges.Count(r => r == "30-39")); // quello interrotto sì
    }

    [Fact]
    public async Task Ricezione_ShaSbagliato_SiRiscaricaUnaVolta_ESeTornaSiSalva()
    {
        var (file, data) = Offered(35);
        var served = 0;
        _server.Serve = d =>
        {
            if (Interlocked.Increment(ref served) > 4)
                return d;
            var bad = (byte[])d.Clone();
            bad[0] ^= 0xFF;                                       // il primo giro arriva rovinato
            return bad;
        };
        var m = Manager();

        await m.WaitAsync(m.Receive(file, Arrivals)!);

        Assert.Equal(8, _server.Ranges.Count);                    // 4 pezzi, due volte
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(Arrivals, "foto.jpg")));
        Assert.Equal([file.Id], _server.Done);
    }

    [Fact]
    public async Task Ricezione_ShaSbagliatoAncheLaSecondaVolta_FileArrivatoRovinato_NienteDone()
    {
        var (file, _) = Offered(35);
        _server.ShaHeader = _ => new string('0', 64);
        var m = Manager();

        await m.WaitAsync(m.Receive(file, Arrivals)!);

        Assert.Contains(_notices, n => n.StartsWith("File arrivato rovinato", StringComparison.Ordinal));
        Assert.Empty(_server.Done);
        Assert.Empty(Directory.GetFiles(Arrivals));               // niente file, niente .part
        Assert.Empty(m.Transfers);
    }

    [Fact]
    public async Task Ricezione_SenzaImpronta_FileDiPrimaDella140_NonSiConfronta()
    {
        var (file, data) = Offered(25);
        _server.ShaHeader = _ => null;
        var m = Manager();
        await m.WaitAsync(m.Receive(file, Arrivals)!);
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(Arrivals, "foto.jpg")));
        Assert.Equal(0, m.HashesComputed);                      // senza X-File-Sha256 non si calcola niente
        Assert.Equal([file.Id], _server.Done);
    }

    [Fact]
    public async Task Ricezione_ServerVecchio_404SuContent_SiUsaAccept()
    {
        var (file, data) = Offered(42);
        _server.NewRoutes = false;
        var m = Manager();

        var t = m.Receive(file, Arrivals)!;
        await m.WaitAsync(t);

        Assert.True(t.Legacy);
        Assert.Contains($"POST v1/vpn/files/{file.Id}/accept", _server.Calls);
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(Arrivals, "foto.jpg")));
        Assert.Empty(Directory.GetFiles(Arrivals, "*.part"));
        Assert.Equal([("foto.jpg", Path.Combine(Arrivals, "foto.jpg"))], _received); // anche qui un solo avviso
        Assert.Empty(_notices);
    }

    [Fact]
    public async Task Ricezione_FileGiaRitirato_404Subito_SparisceSenzaAvvisi()
    {
        // Fra l'elenco e il lucchetto l'altra app l'ha finito e ha chiamato done: l'avviso «Ricevuto» l'ha dato lei.
        var m = Manager();
        var t = m.Receive(new IncomingFile("sparito", "PC-CASA", "x.bin", 30, DateTimeOffset.UnixEpoch), Arrivals)!;
        await m.WaitAsync(t!);

        Assert.Empty(_notices);
        Assert.Empty(_received);
        Assert.Empty(m.Transfers);
        Assert.Empty(Directory.GetFiles(Arrivals));               // niente .part lasciati
        Assert.True(LockIsFree("sparito"));
    }

    [Fact]
    public async Task Ricezione_404DopoIPrimiPezzi_SiDice()
    {
        // Già arrivati dei pezzi e nessuna altra app di mezzo: il file è sparito davvero (scaduto), si dice.
        _parallel = 1;
        var (file, _) = Offered(60);
        _server.BeforeRange = (from, _) => Task.FromResult(from >= 20
            ? FakeFilesServer.Error(HttpStatusCode.NotFound, "not_found", "Nessun file in arrivo con questo identificativo.")
            : null);
        var m = Manager();
        await m.WaitAsync(m.Receive(file, Arrivals)!);

        Assert.Contains("Il file non è più disponibile sul server.", _notices);
        Assert.Empty(m.Transfers);
        Assert.Empty(Directory.GetFiles(Arrivals));
    }

    [Fact]
    public async Task Ricezione_ServerVecchio_404SuAccept_SparisceSenzaAvvisi()
    {
        _server.NewRoutes = false;
        var m = Manager();
        await m.WaitAsync(m.Receive(new IncomingFile("ritirato", "PC-CASA", "x.bin", 30, DateTimeOffset.UnixEpoch), Arrivals)!);

        Assert.Contains("POST v1/vpn/files/ritirato/accept", _server.Calls);
        Assert.Empty(_notices);
        Assert.Empty(m.Transfers);
        Assert.Empty(Directory.GetFiles(Arrivals));
    }

    [Fact]
    public async Task Ricezione_Rifiuta_SiCancellaIlFileParziale_ESiRifiutaSulServer()
    {
        _parallel = 1;
        var (file, _) = Offered(60);
        var hold = new TaskCompletionSource();
        _server.BeforeRange = async (from, ct) =>
        {
            if (from >= 20)
                await hold.Task.WaitAsync(ct);
            return null;
        };
        var m = Manager();
        var t = m.Receive(file, Arrivals)!;
        await Until(() => _server.Ranges.Contains("20-29"));

        Assert.Equal("Rifiuta", VpnTransferText.CancelText(t));   // per chi riceve il pulsante è «Rifiuta»
        await m.CancelAsync(t);

        Assert.Empty(Directory.GetFiles(Arrivals));
        Assert.Empty(m.Transfers);
        Assert.Empty(_server.Done);
        Assert.Equal([file.Id], _server.Rejected);                // rifiutato: il server non lo propone più
        Assert.False(_server.Files.ContainsKey(file.Id));
        Assert.Empty(_received);
    }

    [Fact]
    public async Task Ricezione_RifiutoCheNonArrivaAlServer_SiDice()
    {
        _parallel = 1;
        var (file, _) = Offered(60);
        var hold = new TaskCompletionSource();
        _server.BeforeRange = async (from, ct) =>
        {
            if (from >= 20)
                await hold.Task.WaitAsync(ct);
            return null;
        };
        using var client = new VpnFileTransferClient("https://server.example.com:8443", "Ufficio", new RejectFailsHandler(_server));
        var m = Manager(client);
        var t = m.Receive(file, Arrivals)!;
        await Until(() => _server.Ranges.Contains("20-29"));

        await m.CancelAsync(t);

        Assert.Empty(m.Transfers);
        Assert.Contains(_notices, n => n.Contains("non è stato rifiutato") && n.Contains("foto.jpg"));
    }

    /// <summary>Come il server finto, ma il rifiuto non arriva (server giù proprio in quel momento).</summary>
    private sealed class RejectFailsHandler(FakeFilesServer inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            request.RequestUri!.AbsolutePath.EndsWith("/reject", StringComparison.Ordinal)
                ? throw new HttpRequestException("connessione rifiutata")
                : base.SendAsync(request, ct);
    }

    [Fact]
    public void Invio_IlPulsanteResta_Annulla()
    {
        var m = Manager();
        var t = m.Send("PC-AZIENDA", "PC-AZIENDA", NewFile(30));

        Assert.Equal("Annulla", VpnTransferText.CancelText(t));
    }

    [Fact]
    public async Task Ricezione_NomeGiaPresente_NonSiSovrascrive()
    {
        Directory.CreateDirectory(Arrivals);
        await File.WriteAllTextAsync(Path.Combine(Arrivals, "foto.jpg"), "di prima");
        var (file, data) = Offered(15);
        var m = Manager();
        await m.WaitAsync(m.Receive(file, Arrivals)!);
        Assert.Equal("di prima", await File.ReadAllTextAsync(Path.Combine(Arrivals, "foto.jpg")));
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(Arrivals, "foto (1).jpg")));
    }

    // --- Tempi: nessun limite di grandezza, solo il tempo senza byte ---

    /// <summary>
    /// Orologio finto per il tempo senza byte: i timer (quello di <c>CancelAfter</c>) scattano solo con <see cref="Advance"/>,
    /// così la prova non dipende da quanto è carico il PC.
    /// </summary>
    private sealed class ManualClock : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<ClockTimer> _timers = [];
        private TimeSpan _elapsed;

        public TimeSpan Elapsed
        {
            get
            {
                lock (_lock)
                    return _elapsed;
            }
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
                return new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero) + _elapsed;
        }

        public override long GetTimestamp()
        {
            lock (_lock)
                return _elapsed.Ticks;
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan span)
        {
            List<ClockTimer> due;
            lock (_lock)
            {
                _elapsed += span;
                due = _timers.Where(t => t.Due is { } d && d <= _elapsed).ToList();
                foreach (var t in due)
                    t.Due = null; // solo timer a un colpo: CancelAfter non ne usa altri
            }
            foreach (var t in due)
                t.Fire();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var t = new ClockTimer(this, callback, state);
            t.Change(dueTime, period);
            return t;
        }

        private sealed class ClockTimer(ManualClock owner, TimerCallback callback, object? state) : ITimer
        {
            public TimeSpan? Due;

            public void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._lock)
                {
                    Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._elapsed + dueTime;
                    if (!owner._timers.Contains(this))
                        owner._timers.Add(this);
                }
                return true;
            }

            public void Dispose()
            {
                lock (owner._lock)
                    owner._timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>Dà un byte alla volta; prima di ognuno passa il tempo che dice <paramref name="pause"/> (sull'orologio finto).</summary>
    private sealed class SlowStream(byte[] data, ManualClock clock, Func<int, TimeSpan> pause) : Stream
    {
        private int _at;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _at; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_at >= data.Length)
                return ValueTask.FromResult(0);
            clock.Advance(pause(_at));
            ct.ThrowIfCancellationRequested(); // come una lettura di rete annullata mentre aspettava
            buffer.Span[0] = data[_at++];
            return ValueTask.FromResult(1);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private void SlowRange(byte[] data, ManualClock clock, Func<int, TimeSpan> pause) =>
        _server.BeforeRange = (_, _) =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new StreamContent(new SlowStream(data, clock, pause)),
            };
            r.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, data.Length - 1, data.Length);
            return Task.FromResult<HttpResponseMessage?>(r);
        };

    [Fact]
    public async Task Pezzo_LentoMaVivo_NonScade_AncheOltreIlLimite()
    {
        var (file, data) = Offered(10);
        var clock = new ManualClock();
        SlowRange(data, clock, _ => TimeSpan.FromMilliseconds(240));
        using var client = new VpnFileTransferClient("https://server.example.com:8443", "Ufficio", _server,
            idleTimeout: TimeSpan.FromMilliseconds(250), time: clock);
        var buffer = new byte[10];

        await client.ReadRangeAsync("tok", file.Id, 0, buffer);

        Assert.Equal(data, buffer);
        Assert.Equal(TimeSpan.FromMilliseconds(2400), clock.Elapsed); // quasi 10 volte il limite, mai 250 ms senza byte
    }

    [Fact]
    public async Task Pezzo_CheSiFermaAMeta_ScadeColTempoSenzaByte()
    {
        var (file, data) = Offered(10);
        var clock = new ManualClock();
        SlowRange(data, clock, at => TimeSpan.FromMilliseconds(at == 5 ? 250 : 100)); // il sesto byte arriva tardi
        using var client = new VpnFileTransferClient("https://server.example.com:8443", "Ufficio", _server,
            idleTimeout: TimeSpan.FromMilliseconds(250), time: clock);

        var ex = await Assert.ThrowsAsync<SyncUnreachableException>(() => client.ReadRangeAsync("tok", file.Id, 0, new byte[10]));

        Assert.Contains("non manda più byte", ex.Message);
        Assert.Equal(TimeSpan.FromMilliseconds(750), clock.Elapsed);
    }

    [Fact]
    public async Task Pezzo_Fermo_ScadeColTempoSenzaByte_ComeLaReteGiu()
    {
        _server.BeforePut = async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        };
        using var client = new VpnFileTransferClient("https://server.example.com:8443", "Ufficio", _server,
            idleTimeout: TimeSpan.FromMilliseconds(150));
        var up = await client.StartUploadAsync("tok", "PC-AZIENDA", "a.bin", 5);

        await Assert.ThrowsAsync<SyncUnreachableException>(() =>
            client.PutPartAsync("tok", up.Id, 0, new byte[5], FakeFilesServer.Sha(new byte[5])));
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.PutPartAsync("tok", up.Id, 0, new byte[5], FakeFilesServer.Sha(new byte[5]), ct: cts.Token));
    }

    [Fact]
    public async Task ServerVecchio_SoloI404SenzaCodice_SonoRotteSconosciute()
    {
        Assert.True(VpnFileTransferClient.IsUnknownRoute(new SyncServerException(HttpStatusCode.NotFound, "error", "x")));
        Assert.True(VpnFileTransferClient.IsUnknownRoute(new SyncServerException(HttpStatusCode.MethodNotAllowed, "error", "x")));
        Assert.False(VpnFileTransferClient.IsUnknownRoute(new SyncServerException(HttpStatusCode.NotFound, "recipient_not_found", "x")));
        Assert.False(VpnFileTransferClient.IsUnknownRoute(new SyncServerException(HttpStatusCode.NotFound, "not_found", "x")));

        // Il destinatario sconosciuto non fa ripiegare sulla rotta vecchia.
        _server.StartAnswer = () => FakeFilesServer.Error(HttpStatusCode.NotFound, "recipient_not_found", "PC non trovato.");
        var m = Manager();
        await m.WaitAsync(m.Send("PC-SPARITO", "PC-SPARITO", NewFile(10)));
        Assert.Equal(["PC non trovato."], _notices);
        Assert.DoesNotContain("POST v1/vpn/files", _server.Calls);
    }

    // --- Accesso, file in arrivo, impostazioni ---

    private sealed class SignedOutCaller : IVpnFileCaller
    {
        public Task<T> CallVpnFilesAsync<T>(Func<VpnFileTransferClient, string, Task<T>> call, CancellationToken ct = default) =>
            throw new InvalidOperationException("Serve prima l'accesso all'account.");
    }

    [Fact]
    public async Task SenzaAccessoAllAccount_IlTrasferimentoVaInPausa_ESiRiprendeDopo()
    {
        var m = new VpnTransferManager(new VpnFileServer(new SignedOutCaller()), State, log: _ => { }, receiveLocks: Locks);
        _managers.Add(m);
        m.Notice += (_, line) => _notices.Add(line);
        var t = m.Send("PC-AZIENDA", "PC-AZIENDA", NewFile(30));
        await m.WaitAsync(t);

        Assert.Equal(VpnTransferState.Paused, t.State);
        Assert.Contains(_notices, n => n.Contains("Serve prima l'accesso all'account") && n.Contains("in pausa"));
        m.Dispose();

        var again = Manager();                                   // dopo l'accesso (e un riavvio)
        again.Load();
        var resumed = Assert.Single(again.Transfers);
        Assert.Equal(VpnTransferState.Paused, resumed.State);
        again.Resume(resumed);
        await again.WaitAsync(resumed);
        Assert.Single(_server.Files);
    }

    [Fact]
    public async Task FileInArrivo_SiRiceveDaSolo_EQuelliGiaInCorsoNonRipartono()
    {
        var (file, data) = Offered(25);
        var (other, _) = Offered(12, "altro.bin");
        var m = Manager();
        _parallel = 1;
        var hold = new TaskCompletionSource();
        _server.BeforeRange = async (_, ct) =>
        {
            await hold.Task.WaitAsync(ct);
            return null;
        };
        m.Receive(other, Arrivals);                              // già in corso (per esempio ripreso dopo un riavvio)
        var started = new List<string>();
        var c = new IncomingFilesCoordinator(() => true,
            _ => Task.FromResult<IReadOnlyList<IncomingFile>>([file, other]),
            () => Arrivals,
            (f, folder) =>
            {
                started.Add(f.Id);
                return m.Receive(f, folder) is not null;
            },
            _ => { },
            known: m.Knows);

        await c.CheckAsync();

        Assert.Equal([file.Id], started);                         // niente domande; quello già in corso non riparte
        Assert.True(m.Knows(file.Id));
        hold.SetResult();
        foreach (var t in m.Transfers)
            await m.WaitAsync(t);
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(Arrivals, "foto.jpg")));
    }

    // --- Lucchetto comune con marshmelloVPN: un file lo riceve una sola app per PC ---

    private string LockPath(string fileId) => Path.Combine(Locks, VpnReceiveLock.FileName(fileId));

    /// <summary>«L'altra app» (marshmelloVPN) che prende il lucchetto con la regola comune.</summary>
    private FileStream OtherApp(string fileId)
    {
        Directory.CreateDirectory(Locks);
        return new FileStream(LockPath(fileId), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    private bool LockIsFree(string fileId)
    {
        try
        {
            using var _ = OtherApp(fileId);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private int ContentCalls(string fileId)
    {
        lock (_server.Uploads)
            return _server.Calls.Count(c => c == $"GET v1/vpn/files/{fileId}/content");
    }

    [Fact]
    public async Task Lucchetto_TenutoDallAltraApp_IlFileSiSalta_SenzaAvvisi_EQuandoLoLasciaArriva()
    {
        var (file, data) = Offered(25);
        var m = Manager();
        var c = new IncomingFilesCoordinator(() => true, _ => Task.FromResult<IReadOnlyList<IncomingFile>>(_server.Files.ContainsKey(file.Id) ? [file] : []),
            () => Arrivals, (f, folder) => m.Receive(f, folder) is not null, _notices.Add, known: m.Knows);

        using (OtherApp(file.Id))
        {
            await c.CheckAsync();
            await c.CheckAsync();
            Assert.Empty(m.Transfers);
            Assert.Empty(_notices);
            Assert.Empty(_received);
            Assert.Equal(0, ContentCalls(file.Id));               // niente richieste a /content
            Assert.False(Directory.Exists(State) && Directory.EnumerateFiles(State).Any()); // niente stato salvato
            Assert.True(_server.Files.ContainsKey(file.Id));      // lo sta ricevendo l'altra app: sul server c'è ancora
        }

        await c.CheckAsync();                                     // lasciato senza ritirarlo (chiusa o bloccata): lo prende questa
        var t = Assert.Single(m.Transfers);
        await m.WaitAsync(t);
        var saved = Path.Combine(Arrivals, "foto.jpg");
        Assert.Equal(data, await File.ReadAllBytesAsync(saved));
        Assert.Equal([("foto.jpg", saved)], _received);
        Assert.Empty(_notices);
    }

    [Fact]
    public async Task Lucchetto_SiTieneFinoADoneCompreso_PoiSiChiude()
    {
        var gate = new TaskCompletionSource();
        _server.DoneGate = gate.Task;
        var (file, data) = Offered(25);
        var m = Manager();

        var t = m.Receive(file, Arrivals)!;
        await Until(() => _server.DoneWaiting == 1);
        var saved = Path.Combine(Arrivals, "foto.jpg");
        Assert.Equal(data, await File.ReadAllBytesAsync(saved));  // scaricato e rinominato...
        Assert.True(File.Exists(LockPath(file.Id)));
        Assert.False(LockIsFree(file.Id));                        // ...ma il lucchetto è ancora preso: done non ha risposto
        Assert.Empty(_received);

        gate.SetResult();
        await m.WaitAsync(t);
        Assert.Equal([file.Id], _server.Done);
        Assert.Single(_received);
        Assert.False(File.Exists(LockPath(file.Id)));             // chiuso subito dopo done (DeleteOnClose)
        Assert.True(LockIsFree(file.Id));
    }

    [Fact]
    public async Task Lucchetto_InPausaELibero_EAllaRipresaSiAspettaLAltraApp_PoiSiRiparteDaiPezzi()
    {
        _parallel = 1;
        var (file, data) = Offered(60);
        var hold = new TaskCompletionSource();
        _server.BeforeRange = async (from, ct) =>
        {
            if (from >= 20)
                await hold.Task.WaitAsync(ct);
            return null;
        };
        var m = Manager();
        var t = m.Receive(file, Arrivals)!;
        await Until(() => _server.Ranges.Contains("20-29"));
        Assert.False(LockIsFree(file.Id));

        m.Pause(t);
        await m.WaitAsync(t);
        Assert.Equal(VpnTransferState.Paused, t.State);
        Assert.True(LockIsFree(file.Id));                         // in pausa il lucchetto si rilascia
        Assert.False(File.Exists(LockPath(file.Id)));

        // intanto lo prende l'altra app: alla ripresa questa aspetta, senza scaricare e senza avvisi
        hold.SetResult();
        int ranges;
        lock (_server.Uploads)
            ranges = _server.Ranges.Count;
        using (OtherApp(file.Id))
        {
            m.Resume(t);
            await Until(() => t.OtherAppReceiving);
            Assert.StartsWith(VpnTransferText.OtherAppText, VpnTransferText.Status(t, DateTimeOffset.UtcNow));
            Assert.True(t.CanPause);
            await Task.Delay(50);
            lock (_server.Uploads)
                Assert.Equal(ranges, _server.Ranges.Count);
            lock (_delays)
                Assert.Contains(VpnTransferManager.LockRetry, _delays); // si riprova ogni 5 s
        }

        // l'altra app lo lascia senza averlo ritirato: questa riparte dai pezzi che aveva e lo finisce
        await m.WaitAsync(t);
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(Arrivals, "foto.jpg")));
        Assert.DoesNotContain("0-9", _server.Ranges.Skip(ranges)); // i primi due pezzi non si riscaricano
        Assert.Single(_received);
        Assert.Empty(_notices);
        Assert.False(t.OtherAppReceiving);
    }

    [Fact]
    public async Task Lucchetto_DopoAverAspettatoLAltraApp_FileSparito_SparisceSenzaAvvisi()
    {
        _parallel = 1;
        var (file, _) = Offered(60);
        var hold = new TaskCompletionSource();
        _server.BeforeRange = async (from, ct) =>
        {
            if (from >= 20)
                await hold.Task.WaitAsync(ct);
            return null;
        };
        var m = Manager();
        var t = m.Receive(file, Arrivals)!;
        await Until(() => _server.Ranges.Contains("20-29"));
        m.Pause(t);
        await m.WaitAsync(t);
        hold.SetResult();

        using (OtherApp(file.Id))
        {
            m.Resume(t);
            await Until(() => t.OtherAppReceiving);
            _server.PickUp(file.Id);                              // l'altra app lo finisce e chiama done
        }

        await m.WaitAsync(t);
        Assert.Empty(m.Transfers);
        Assert.Empty(_notices);                                   // «Ricevuto» l'ha già detto l'altra app
        Assert.Empty(_received);
        Assert.Empty(Directory.GetFiles(Arrivals));               // il .part di questa si cancella
    }

    [Fact]
    public async Task Lucchetto_AllAvvioUnaRicezioneLasciataAMetaAspettaLAltraApp()
    {
        _parallel = 1;
        var (file, data) = Offered(60);
        var hold = new TaskCompletionSource();
        _server.BeforeRange = async (from, ct) =>
        {
            if (from >= 20)
                await hold.Task.WaitAsync(ct);
            return null;
        };
        var first = Manager();
        var t = first.Receive(file, Arrivals)!;
        await Until(() => _server.Ranges.Contains("20-29"));
        first.Dispose();                                          // chiusura dell'app a metà
        await first.WaitAsync(t);
        Assert.True(LockIsFree(file.Id));
        hold.SetResult();

        var again = Manager();
        VpnTransfer resumed;
        using (OtherApp(file.Id))
        {
            again.Load();
            resumed = Assert.Single(again.Transfers);
            await Until(() => resumed.OtherAppReceiving);
        }
        await again.WaitAsync(resumed);
        Assert.Equal(data, await File.ReadAllBytesAsync(Path.Combine(Arrivals, "foto.jpg")));
        Assert.Single(_received);
    }

    [Theory]
    [InlineData("0f3c9a5e7b2d4c18a6e9f0b1c2d3e4f5")]
    [InlineData("Ab_9-z")]
    public void Lucchetto_IdSemplice_EIlNomeDelFile(string fileId) =>
        Assert.Equal(fileId + ".lock", VpnReceiveLock.FileName(fileId));

    /// <summary>Valori fissi, gli stessi delle prove di marshmelloVPN: le due app devono dare lo stesso nome.</summary>
    [Theory]
    [InlineData("../segreto", "3177a1fc68c6453d0546f298275c14fdac6b31f053aca136996f4fee248af220")]
    [InlineData("foto di casa", "da8fc841d49e285a07a447ae0e8283953c9429ce3b077979a534cc86dee89b8f")]
    public void Lucchetto_IdConCaratteriStrani_UsaLImpronta(string fileId, string sha256)
    {
        Assert.Equal(sha256 + ".lock", VpnReceiveLock.FileName(fileId)); // SHA-256 dei byte UTF-8, esadecimale minuscolo

        using var held = VpnReceiveLock.TryTake(Locks, fileId);
        Assert.NotNull(held);
        Assert.True(File.Exists(Path.Combine(Locks, sha256 + ".lock"))); // dentro la cartella, mai fuori
        Assert.Null(VpnReceiveLock.TryTake(Locks, fileId));       // preso: per l'altra app è occupato
    }

    [Fact]
    public void Lucchetto_IdVuotoOAccentato_UsaLImpronta()
    {
        foreach (var fileId in new[] { "", "caffè", "a.b" })
        {
            var expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fileId))).ToLowerInvariant() + ".lock";
            Assert.Equal(expected, VpnReceiveLock.FileName(fileId));
        }
    }

    [Fact]
    public void Lucchetto_CartellaNonScrivibile_SiRiceveLoStessoSenza()
    {
        var blocker = Path.Combine(_dir, "un-file");
        File.WriteAllText(blocker, "x"); // un file al posto della cartella: il lucchetto non si può creare

        using var held = VpnReceiveLock.TryTake(Path.Combine(blocker, "ricezioni"), "a1b2");

        Assert.NotNull(held);
    }

    [Fact]
    public void Lucchetto_Cartella_SuWindowsQuellaDiMarshmelloVpn_SuLinuxNeiDatiDellApp()
    {
        Assert.Equal(Path.Combine("C:", "Locale", "RdpManagerVPN", "ricezioni"),
            VpnReceiveLock.ResolveFolder(windows: true, Path.Combine("C:", "Locale"), Path.Combine("C:", "Locale", "RdpManager")));
        Assert.Equal(Path.Combine("/home/utente/.local/share/RdpManager", "ricezioni"),
            VpnReceiveLock.ResolveFolder(windows: false, "", "/home/utente/.local/share/RdpManager"));
        Assert.StartsWith(AppPaths.TestRoot!, VpnReceiveLock.DefaultFolder); // le prove non scrivono in %LOCALAPPDATA%
    }

    [Fact]
    public void Impostazioni_PezziAllaVolta_DaUnoAOtto_PredefinitoQuattro()
    {
        Assert.Equal(4, new AppSettings().FileTransferParts);
        var low = new AppSettings { FileTransferParts = 0 };
        low.Normalize();
        Assert.Equal(1, low.FileTransferParts);
        var high = new AppSettings { FileTransferParts = 99 };
        high.Normalize();
        Assert.Equal(8, high.FileTransferParts);
        var mine = new AppSettings();
        mine.ApplyPortable(new AppSettings { FileTransferParts = 2 });
        Assert.Equal(2, mine.FileTransferParts);
    }

    // --- Testi ---

    [Fact]
    public void Testi_TempoCheManca_EVelocita()
    {
        Assert.Equal("manca meno di un minuto", VpnTransferText.Left(TimeSpan.FromSeconds(40)));
        Assert.Equal("mancano 3 min", VpnTransferText.Left(TimeSpan.FromSeconds(150)));
        Assert.Equal("mancano 1 h 20 min", VpnTransferText.Left(TimeSpan.FromMinutes(80)));
        Assert.Equal("2 h", VpnTransferText.Left(TimeSpan.FromHours(2)).Replace("mancano ", ""));
        Assert.Equal("1,5 MB/s", VpnTransferText.Speed(1.5 * 1024 * 1024));
    }

    [Fact]
    public void Testi_RigaDellElenco_VelocitaTempoCheMancaEStati()
    {
        const long Mb = 1024 * 1024;
        var t0 = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        var t = new VpnTransfer(new VpnTransferRecord { Key = "k", Name = "film.mkv", PeerLabel = "PC-CASA", Size = 1000 * Mb },
            VpnTransferState.Running);
        t.AddConfirmed(10 * Mb);
        t.Sample(t0);
        t.AddConfirmed(10 * Mb);
        t.Sample(t0.AddSeconds(2));

        Assert.Equal("20 MB di 1000 MB · 5 MB/s · mancano 4 min", VpnTransferText.Status(t, t0.AddSeconds(2)));
        Assert.Equal("a PC-CASA", VpnTransferText.PeerText(t));
        Assert.Equal(2, VpnTransferText.Percent(t));
        Assert.Equal("20 MB di 1000 MB", VpnTransferText.Status(t, t0.AddSeconds(30))); // fermo da un po': niente velocità

        t.State = VpnTransferState.Paused;
        Assert.Equal("In pausa · 20 MB di 1000 MB", VpnTransferText.Status(t, t0));
        t.State = VpnTransferState.Retrying;
        t.Problem = "Il server si sta riavviando";
        t.RetryAt = t0.AddSeconds(4);
        Assert.Equal("Il server si sta riavviando: riprovo fra 4 s · 20 MB di 1000 MB", VpnTransferText.Status(t, t0));
        t.State = VpnTransferState.Checking;
        Assert.Equal("Il server controlla il file…", VpnTransferText.Status(t, t0));
    }
}
