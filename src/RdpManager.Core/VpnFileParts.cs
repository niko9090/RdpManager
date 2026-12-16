using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace RdpManager.Core;

/// <summary>Un caricamento a pezzi appena aperto sul server (<c>POST /v1/vpn/files/uploads</c>).</summary>
public sealed record VpnUploadInfo(string Id, long PartSize, long Parts);

/// <summary>Che cosa ha il server di un caricamento (<c>GET /v1/vpn/files/uploads/{id}</c>): per riprenderlo.</summary>
/// <param name="State"><c>uploading</c> o <c>ready</c> (già completo: tutti i pezzi in <paramref name="Received"/>).</param>
public sealed record VpnUploadStatus(string Id, string To, string Name, long Size, long PartSize, long Parts, string State,
    IReadOnlyList<long> Received);

/// <summary>
/// Le rotte a pezzi di rdpm-sync 1.4.0 (contratto «File fra i PC senza limite»): l'invio in pezzi da <c>partSize</c>, ognuno
/// col suo SHA-256, e la ricezione con <c>Range</c>. Un server vecchio risponde 404 senza corpo JSON (o 405) alle rotte che non
/// conosce: <see cref="IsUnknownRoute"/>.
/// </summary>
public sealed partial class VpnFileTransferClient
{
    public const string PartShaHeader = "X-Part-Sha256";
    public const string FileShaHeader = "X-File-Sha256";

    /// <summary>
    /// Vero se il server non conosce la rotta (server vecchio): 405, o 404 senza un corpo JSON con un codice (il 404 di una
    /// rotta conosciuta ha sempre <c>error</c>, per esempio <c>recipient_not_found</c> o <c>not_found</c>).
    /// </summary>
    public static bool IsUnknownRoute(Exception ex) =>
        ex is SyncServerException { Status: HttpStatusCode.MethodNotAllowed }
            or SyncServerException { Status: HttpStatusCode.NotFound, Code: "error" };

    /// <summary>Apre un caricamento a pezzi verso <paramref name="to"/>. <paramref name="size"/> può essere 0 (zero pezzi).</summary>
    public async Task<VpnUploadInfo> StartUploadAsync(string token, string to, string fileName, long size, CancellationToken ct = default)
    {
        using var req = Request(HttpMethod.Post, "v1/vpn/files/uploads", token);
        req.Content = JsonContent.Create(new { to, name = fileName, size });
        return await CallAsync(req, _quick, async r =>
        {
            var raw = await r.Content.ReadAsStringAsync(ct);
            return Read(raw, r.StatusCode, root => new VpnUploadInfo(Str(root, "id"), root.GetProperty("partSize").GetInt64(),
                root.GetProperty("parts").GetInt64()));
        }, ct);
    }

    /// <summary>
    /// Manda il pezzo <paramref name="index"/> (i suoi byte e il loro SHA-256 in esadecimale). Ripetere un pezzo è lecito.
    /// <paramref name="progress"/> riceve i byte mandati man mano.
    /// </summary>
    public async Task PutPartAsync(string token, string id, long index, ReadOnlyMemory<byte> data, string sha256,
        Action<long>? progress = null, CancellationToken ct = default)
    {
        using var limit = new IdleLimit(_idle, _time, ct);
        using var req = Request(HttpMethod.Put,
            $"v1/vpn/files/uploads/{Uri.EscapeDataString(id)}/parts/{index.ToString(CultureInfo.InvariantCulture)}", token);
        req.Content = new ProgressMemoryContent(data, n =>
        {
            limit.Touch();
            progress?.Invoke(n);
        });
        req.Headers.Add(PartShaHeader, sha256);
        await CallIdleAsync(req, limit, _ => Task.FromResult(true), ct);
    }

    public async Task<VpnUploadStatus> GetUploadAsync(string token, string id, CancellationToken ct = default)
    {
        using var req = Request(HttpMethod.Get, $"v1/vpn/files/uploads/{Uri.EscapeDataString(id)}", token);
        return await CallAsync(req, _quick, async r =>
        {
            var raw = await r.Content.ReadAsStringAsync(ct);
            return Read(raw, r.StatusCode, root => new VpnUploadStatus(Str(root, "id"), Str(root, "to"), Str(root, "name"),
                root.GetProperty("size").GetInt64(), root.GetProperty("partSize").GetInt64(),
                root.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Number ? parts.GetInt64() : -1,
                root.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.String ? state.GetString() ?? "" : "",
                root.GetProperty("received").EnumerateArray().Select(e => e.GetInt64()).ToList()));
        }, ct);
    }

    /// <summary>
    /// Chiude il caricamento: il file diventa pronto per il destinatario. Il server legge tutto il file per l'impronta, quindi
    /// può volerci molto; un <c>complete</c> ripetuto aspetta il primo e risponde uguale. Se mancano pezzi lancia
    /// <see cref="SyncServerException"/> col codice <c>parts_missing</c>.
    /// </summary>
    public async Task CompleteUploadAsync(string token, string id, CancellationToken ct = default)
    {
        using var req = Request(HttpMethod.Post, $"v1/vpn/files/uploads/{Uri.EscapeDataString(id)}/complete", token);
        await CallAsync(req, _complete, _ => Task.FromResult(true), ct);
    }

    /// <summary>
    /// Annulla il caricamento: il server cancella il file parziale. Il server prima aspetta i pezzi in scrittura e un
    /// <c>complete</c> in corso (l'impronta di un file grande vuole minuti), quindi il limite è quello di <c>complete</c>.
    /// Un file già pronto risponde 409 <c>upload_closed</c>: ormai lo può rifiutare solo il destinatario.
    /// </summary>
    public async Task CancelUploadAsync(string token, string id, CancellationToken ct = default)
    {
        using var req = Request(HttpMethod.Delete, $"v1/vpn/files/uploads/{Uri.EscapeDataString(id)}", token);
        await CallAsync(req, _complete, _ => Task.FromResult(true), ct);
    }

    /// <summary>
    /// Scarica i byte da <paramref name="offset"/> per tutta la lunghezza di <paramref name="buffer"/> (<c>Range</c> su
    /// <c>/content</c>). Restituisce l'impronta di tutto il file (<c>X-File-Sha256</c>; null se il server non ce l'ha). Un
    /// pezzo arrivato a metà è <see cref="SyncUnreachableException"/>: si riprova.
    /// </summary>
    public async Task<string?> ReadRangeAsync(string token, string fileId, long offset, Memory<byte> buffer,
        Action<long>? progress = null, CancellationToken ct = default)
    {
        using var limit = new IdleLimit(_idle, _time, ct);
        using var req = Request(HttpMethod.Get, $"v1/vpn/files/{Uri.EscapeDataString(fileId)}/content", token);
        req.Headers.Range = new RangeHeaderValue(offset, offset + buffer.Length - 1);
        return await CallIdleAsync(req, limit, async r =>
        {
            // 206 col pezzo chiesto; 200 solo se il pezzo è tutto il file (il server allora può mandarlo intero).
            var whole = r.StatusCode == HttpStatusCode.OK && offset == 0 && r.Content.Headers.ContentLength == buffer.Length;
            if (r.StatusCode != HttpStatusCode.PartialContent && !whole)
                throw new SyncServerException(r.StatusCode, "invalid_response", "Risposta del server non valida al download a pezzi.");
            if (r.StatusCode == HttpStatusCode.PartialContent && r.Content.Headers.ContentRange is { } range
                && (range.From != offset || range.To != offset + buffer.Length - 1))
                throw new SyncServerException(r.StatusCode, "invalid_response", "Il server ha mandato un pezzo diverso da quello chiesto.");
            await using var src = await r.Content.ReadAsStreamAsync(limit.Token);
            var got = 0;
            while (got < buffer.Length)
            {
                var n = await src.ReadAsync(buffer[got..], limit.Token);
                if (n == 0)
                    throw new SyncUnreachableException("Il pezzo del file è arrivato a metà: lo riscarico.");
                got += n;
                limit.Touch();
                progress?.Invoke(n);
            }
            return r.Headers.TryGetValues(FileShaHeader, out var values) ? values.FirstOrDefault()?.Trim().ToLowerInvariant() : null;
        }, ct, headersOnly: true);
    }

    /// <summary>Chi riceve ha tutto il file e l'ha controllato: il server lo cancella.</summary>
    public async Task DoneAsync(string token, string fileId, CancellationToken ct = default)
    {
        using var req = Request(HttpMethod.Post, $"v1/vpn/files/{Uri.EscapeDataString(fileId)}/done", token);
        await CallAsync(req, _quick, _ => Task.FromResult(true), ct);
    }

    /// <summary>
    /// <see cref="CallAsync{T}"/> col limite di <paramref name="limit"/> (tempo senza byte): scaduto è
    /// <see cref="SyncUnreachableException"/>, come la rete giù; l'annullamento di chi chiama resta annullamento.
    /// </summary>
    private async Task<T> CallIdleAsync<T>(HttpRequestMessage req, IdleLimit limit, Func<HttpResponseMessage, Task<T>> read,
        CancellationToken ct, bool headersOnly = false)
    {
        try
        {
            return await CallAsync(req, Timeout.InfiniteTimeSpan, read, limit.Token, headersOnly);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new SyncUnreachableException("Il server di sincronizzazione non manda più byte: riprovo.", ex);
        }
    }

    /// <summary>
    /// Un limite di tempo che riparte a ogni blocco di byte: un trasferimento lento ma vivo non scade, uno fermo sì. Il tempo
    /// lo misura l'orologio del client (il timer di <c>CancelAfter</c> è il suo).
    /// </summary>
    private sealed class IdleLimit : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly CancellationTokenRegistration _link;
        private readonly TimeSpan _idle;

        public IdleLimit(TimeSpan idle, TimeProvider time, CancellationToken ct)
        {
            _cts = new CancellationTokenSource(idle, time);
            _idle = idle;
            // Come un CancellationTokenSource collegato: l'annullamento di chi chiama annulla anche il limite.
            _link = ct.UnsafeRegister(static s => ((CancellationTokenSource)s!).Cancel(), _cts);
        }

        public CancellationToken Token => _cts.Token;

        public void Touch()
        {
            try
            {
                _cts.CancelAfter(_idle);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            _link.Dispose(); // aspetta un annullamento in corso: dopo il CancellationTokenSource si può chiudere
            _cts.Dispose();
        }
    }

    /// <summary>Copia con l'avanzamento (byte copiati man mano).</summary>
    private static async Task CopyAsync(Stream src, Stream dst, Action<long>? progress, CancellationToken ct)
    {
        var buffer = new byte[81920];
        int n;
        while ((n = await src.ReadAsync(buffer, ct)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, n), ct);
            progress?.Invoke(n);
        }
    }

    private static T Read<T>(string raw, HttpStatusCode status, Func<JsonElement, T> read)
    {
        try
        {
            return read(JsonDocument.Parse(raw).RootElement);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new SyncServerException(status, "invalid_response", "Risposta del server non valida.");
        }
    }

    private static string Str(JsonElement root, string name) => root.GetProperty(name).GetString() ?? "";
}

/// <summary>Il corpo di un pezzo: i byte in memoria, mandati a blocchi da 64 KB con l'avanzamento.</summary>
internal sealed class ProgressMemoryContent : HttpContent
{
    private const int Chunk = 64 * 1024;
    private readonly ReadOnlyMemory<byte> _data;
    private readonly Action<long>? _progress;

    public ProgressMemoryContent(ReadOnlyMemory<byte> data, Action<long>? progress)
    {
        _data = data;
        _progress = progress;
        Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        for (var at = 0; at < _data.Length; at += Chunk)
        {
            var piece = _data.Slice(at, Math.Min(Chunk, _data.Length - at));
            await stream.WriteAsync(piece, cancellationToken);
            _progress?.Invoke(piece.Length);
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _data.Length;
        return true;
    }
}

/// <summary>Il corpo di un file intero (rotta vecchia), con l'avanzamento.</summary>
internal sealed class ProgressStreamContent : HttpContent
{
    private readonly Stream _source;
    private readonly Action<long> _progress;

    public ProgressStreamContent(Stream source, Action<long> progress)
    {
        _source = source;
        _progress = progress;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        int n;
        while ((n = await _source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await stream.WriteAsync(buffer.AsMemory(0, n), cancellationToken);
            _progress(n);
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        if (_source.CanSeek)
        {
            length = _source.Length - _source.Position;
            return true;
        }
        length = 0;
        return false;
    }
}
