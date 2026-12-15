using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;

namespace RdpmSync;

/// <summary>Corpo di <c>POST /v1/vpn/files/uploads</c>.</summary>
public sealed record UploadRequest(string? To, string? Name, long? Size);

/// <summary>
/// Scambio di file fra i PC dello stesso account (stessi token di /v1/vpn/overview). Il chiamante dice chi è con
/// l'intestazione <c>X-Device-Name</c> (un PC registrato nella VPN dell'account); il destinatario è un altro PC dello
/// stesso account. Sul disco il file si chiama come l'id generato dal server: il nome scelto dall'utente non tocca mai
/// un percorso. Nessun limite di grandezza: un file si accetta se ci sta sul disco lasciando
/// <see cref="SyncOptions.FileFreeReserve"/> libero.
/// <para>
/// Due modi di mandare: la rotta vecchia (<c>POST /v1/vpn/files</c>, tutto in una richiesta) e il caricamento a pezzi
/// (<c>/v1/vpn/files/uploads</c>), che si riprende e si completa con <c>complete</c>. Un caricamento non finito sta sul
/// disco come <c>&lt;id&gt;.part</c> e il destinatario non lo vede; un file pronto è <c>&lt;id&gt;.bin</c>. Un file pronto
/// sparisce con <c>accept</c>, <c>done</c> o <c>reject</c>, oppure dopo <see cref="SyncOptions.FileRetention"/>; un
/// caricamento non toccato da altrettanto tempo pure.
/// </para>
/// </summary>
public sealed partial class VpnEndpoints
{
    public const string DeviceHeader = "X-Device-Name";
    public const string PartShaHeader = "X-Part-Sha256";
    private const int MaxFileNameLength = 200;
    /// <summary>Margine del corpo di un pezzo oltre la sua grandezza, per il limite di Kestrel.</summary>
    private const int PartBodyMargin = 4096;

    private delegate IResult? GateFn(HttpContext ctx, out TokenInfo t);

    private readonly UploadGuard _uploads = new();

    private string TransferDir
    {
        get
        {
            var dir = options.TransferDirectory.Length > 0
                ? Path.GetFullPath(options.TransferDirectory)
                : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(options.DatabasePath))!, "transfers");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    private string PathOf(string id) => Path.Combine(TransferDir, id + ".bin");
    private string PartPathOf(string id) => Path.Combine(TransferDir, id + ".part");

    /// <summary>Nome file accettabile: niente percorsi, caratteri di controllo o riservati, né «.» e «..».</summary>
    public static bool ValidFileName(string? n) =>
        n is { Length: >= 1 and <= MaxFileNameLength }
        && n == n.Trim() && !n.EndsWith('.')
        && n.All(ch => !char.IsControl(ch) && "/\\:*?\"<>|".IndexOf(ch) < 0)
        && n is not ("." or "..");

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex IdRegex();

    /// <summary>Byte liberi sul disco di <paramref name="dir"/> (su Linux quelli del volume montato); null se non si leggono.</summary>
    public static long? DiskFreeBytes(string dir)
    {
        try { return new DriveInfo(dir).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private long? FreeBytes()
    {
        var dir = TransferDir;
        var free = options.FreeSpaceProbe is { } probe ? probe(dir) : DiskFreeBytes(dir);
        if (free is null)
            log.LogWarning("File: non riesco a leggere lo spazio libero in {Dir}, accetto lo stesso", dir);
        return free;
    }

    /// <summary>
    /// Un file nuovo di <paramref name="size"/> byte ci sta? Allo spazio libero si tolgono la riserva e i byte che i
    /// caricamenti non finiti devono ancora scrivere. Null se ci sta, altrimenti la risposta 507.
    /// </summary>
    private IResult? CheckSpace(long size)
    {
        if (FreeBytes() is not { } free)
            return null;
        var usable = free - options.FileFreeReserve - store.PendingUploadBytes();
        return size <= usable ? null : ServerFull(Math.Max(0, usable), $"ne occupa {FormatBytes(size)}");
    }

    private static IResult ServerFull(long usable, string what) =>
        SyncApp.Err(507, "server_full", $"Sul server ci sono {FormatBytes(usable)} liberi: il file {what}.");

    /// <summary>Grandezza da leggere: «12,3 GB», «512,0 MB», «3,5 KB», «100 byte».</summary>
    internal static string FormatBytes(long bytes)
    {
        static string One(double v, string unit) =>
            v.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',') + " " + unit;
        return bytes switch
        {
            >= 1L << 30 => One(bytes / (double)(1L << 30), "GB"),
            >= 1L << 20 => One(bytes / (double)(1L << 20), "MB"),
            >= 1L << 10 => One(bytes / (double)(1L << 10), "KB"),
            _ => bytes + " byte",
        };
    }

    /// <summary>Cancella i file non ritirati e i caricamenti non toccati da troppo tempo (con le righe del database).</summary>
    public void PurgeExpiredFiles()
    {
        foreach (var t in store.ListTransfersOlderThan(_time.GetUtcNow() - options.FileRetention))
        {
            if (_uploads.IsBusy(t.Id))
                continue; // qualcuno lo sta toccando proprio ora: non è fermo
            Remove(t.Id);
            if (t.State == TransferInfo.Uploading)
                log.LogInformation("File: {From} → {To}, caricamento di «{Name}» scaduto senza essere finito", t.FromName, t.ToName, t.FileName);
        }
    }

    private void Remove(string id)
    {
        foreach (var path in new[] { PathOf(id), PartPathOf(id) })
        {
            try { File.Delete(path); }
            catch (IOException ex) { log.LogWarning(ex, "File in transito {Id} non cancellato", id); }
        }
        store.DeleteTransfer(id);
    }

    private static object View(TransferInfo t) => new
    {
        id = t.Id, from = t.FromName, to = t.ToName, name = t.FileName, size = t.Size, createdUtc = t.CreatedUtc,
    };

    /// <summary>Lo stato di un caricamento per chi lo manda: per riprenderlo bastano i pezzi già arrivati.</summary>
    private object UploadView(TransferInfo t) => new
    {
        id = t.Id, to = t.ToName, name = t.FileName, size = t.Size, partSize = t.PartSize, parts = t.Parts, state = t.State,
        createdUtc = t.CreatedUtc,
        // Pronto: tutti i pezzi ci sono (un'app che non guarda lo stato chiama complete e riceve la stessa risposta).
        received = t.State == TransferInfo.Ready ? LongRange(t.Parts) : store.ReceivedParts(t.Id),
    };

    private static List<long> LongRange(long count)
    {
        var list = new List<long>();
        for (long i = 0; i < count; i++)
            list.Add(i);
        return list;
    }

    private static IResult NotFound() => SyncApp.Err(404, "not_found", "Nessun file in arrivo con questo identificativo.");

    private static IResult UploadNotFound() => SyncApp.Err(404, "upload_not_found",
        "Nessun caricamento con questo identificativo da questo PC: forse è scaduto o è stato annullato. Ricomincia da capo.");

    private static IResult UploadClosed() => SyncApp.Err(409, "upload_closed",
        "Il caricamento è già finito: il file è pronto per il destinatario.");

    private static IResult PartSize(long expected) =>
        SyncApp.Err(400, "part_size", $"Lunghezza del pezzo sbagliata: dev'essere di {expected} byte.");

    private static void SetBodyLimit(HttpContext ctx, long? max)
    {
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = max;
    }

    private static bool TryParseSha(string header, out byte[] sha)
    {
        sha = [];
        if (header.Length != 64)
            return false;
        try { sha = Convert.FromHexString(header); }
        catch (FormatException) { return false; }
        return true;
    }

    private void MapFiles(WebApplication app, GateFn gate)
    {
        // Il PC che chiama: deve essere un dispositivo dell'account, altrimenti non esiste per questo scambio.
        IResult? Caller(HttpContext ctx, out TokenInfo t, out VpnDevice me)
        {
            me = null!;
            if (gate(ctx, out t) is { } denied)
                return denied;
            var name = ctx.Request.Headers[DeviceHeader].ToString().Trim();
            if (name.Length == 0 || store.FindDevice(t.AccountId, name) is not { } d)
                return SyncApp.Err(400, "device_unknown",
                    "Questo PC non è registrato in marshmelloVPN con il tuo account (manca o è sbagliata l'intestazione X-Device-Name).");
            me = d;
            return null;
        }

        // Un caricamento di questo PC (in corso o già pronto). Prima si tolgono quelli scaduti.
        IResult? Upload(HttpContext ctx, string id, out TokenInfo t, out VpnDevice me, out TransferInfo up)
        {
            up = null!;
            if (Caller(ctx, out t, out me) is { } denied)
                return denied;
            PurgeExpiredFiles();
            if (!IdRegex().IsMatch(id) || store.FindUpload(t.AccountId, me.Id, id) is not { } found)
                return UploadNotFound();
            up = found;
            return null;
        }

        // ---------- rotta vecchia: tutto il file in una richiesta ----------

        app.MapPost("/v1/vpn/files", async (HttpContext ctx) =>
        {
            if (Caller(ctx, out var t, out var me) is { } denied)
                return denied;
            var to = ctx.Request.Query["to"].ToString().Trim();
            var fileName = ctx.Request.Query["name"].ToString();
            if (!ValidFileName(fileName))
                return SyncApp.Err(400, "invalid_file_name", "Nome del file non valido (niente percorsi o caratteri speciali).");
            if (store.FindDevice(t.AccountId, to) is not { } target)
                return SyncApp.Err(404, "recipient_not_found", "Il PC destinatario non è nel tuo account.");
            if (target.Id == me.Id)
                return SyncApp.Err(400, "same_device", "Scegli un altro PC: il file non si invia a se stessi.");
            // Nessun limite di grandezza: conta solo lo spazio, controllato prima e durante la scrittura.
            SetBodyLimit(ctx, null);

            PurgeExpiredFiles();
            if (store.CountTransfers(t.AccountId) >= options.MaxPendingFiles)
                return SyncApp.Err(429, "too_many_files", "Ci sono già troppi file in attesa di essere ritirati.");
            if (CheckSpace(ctx.Request.ContentLength ?? 0) is { } full)
                return full;

            var id = Guid.NewGuid().ToString("N");
            var path = PathOf(id);
            long size = 0;
            string sha;
            try
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    long nextCheck = options.FilePartSize;
                    int read;
                    while ((read = await ctx.Request.Body.ReadAsync(buffer, ctx.RequestAborted)) > 0)
                    {
                        await fs.WriteAsync(buffer.AsMemory(0, read), ctx.RequestAborted);
                        hash.AppendData(buffer, 0, read);
                        size += read;
                        // Ogni tanto si ricontrolla: un file senza Content-Length, o altri invii insieme, possono riempire il disco.
                        if (size >= nextCheck)
                        {
                            nextCheck = size + options.FilePartSize;
                            if (FreeBytes() is { } free && free < options.FileFreeReserve)
                                throw new DiskFullException(Math.Max(0, free - options.FileFreeReserve), size);
                        }
                    }
                }
                sha = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                if (size == 0)
                {
                    File.Delete(path);
                    return SyncApp.Err(400, "empty_file", "Il file è vuoto.");
                }
            }
            catch (DiskFullException ex)
            {
                TryDelete(path);
                return ServerFull(ex.Usable, $"ne occupa più di {FormatBytes(ex.Written)}");
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException && ctx.RequestAborted.IsCancellationRequested)
            {
                TryDelete(path); // chi manda ha interrotto: non è un errore del server
                return Results.Empty;
            }
            catch
            {
                TryDelete(path);
                throw;
            }

            // Il nome del destinatario si rilegge ora, sotto lo stesso lucchetto del rinomina: se il PC è stato
            // rinominato durante il caricamento, il file va al nome nuovo invece di restare senza destinatario.
            TransferInfo info;
            await _gate.WaitAsync();
            try
            {
                var toName = store.GetDevice(target.Id)?.Name ?? target.Name;
                info = new TransferInfo(id, t.AccountId, me.Name, toName, fileName, size, _time.GetUtcNow(), Sha256: sha);
                store.InsertTransfer(info);
            }
            finally
            {
                _gate.Release();
            }
            log.LogInformation("File: {User} {From} → {To} ({Size} byte)", t.Username, me.Name, info.ToName, size);
            return Results.Json(View(info), statusCode: 201);
        });

        // ---------- caricamento a pezzi ----------

        app.MapPost("/v1/vpn/files/uploads", async (HttpContext ctx, UploadRequest? body) =>
        {
            if (Caller(ctx, out var t, out var me) is { } denied)
                return denied;
            var to = body?.To?.Trim() ?? "";
            var fileName = body?.Name ?? "";
            if (!ValidFileName(fileName))
                return SyncApp.Err(400, "invalid_file_name", "Nome del file non valido (niente percorsi o caratteri speciali).");
            if (body?.Size is not { } size || size < 0)
                return SyncApp.Err(400, "invalid_size", "Serve la grandezza del file in byte (size, da 0 in su).");
            if (store.FindDevice(t.AccountId, to) is not { } target)
                return SyncApp.Err(404, "recipient_not_found", "Il PC destinatario non è nel tuo account.");
            if (target.Id == me.Id)
                return SyncApp.Err(400, "same_device", "Scegli un altro PC: il file non si invia a se stessi.");

            PurgeExpiredFiles();
            if (store.CountTransfers(t.AccountId) >= options.MaxPendingFiles)
                return SyncApp.Err(429, "too_many_files", "Ci sono già troppi file in attesa di essere ritirati.");

            var id = Guid.NewGuid().ToString("N");
            TransferInfo info;
            // Spazio e riga insieme, sotto il lucchetto: due caricamenti che cominciano insieme non si prendono lo stesso spazio.
            await _gate.WaitAsync();
            try
            {
                if (CheckSpace(size) is { } full)
                    return full;
                // Il file parziale nasce vuoto; ogni pezzo lo scrive al suo posto (i buchi non occupano il disco su Linux).
                using (new FileStream(PartPathOf(id), FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { }
                var toName = store.GetDevice(target.Id)?.Name ?? target.Name;
                info = new TransferInfo(id, t.AccountId, me.Name, toName, fileName, size, _time.GetUtcNow(),
                    TransferInfo.Uploading, options.FilePartSize, null, me.Id);
                try { store.InsertTransfer(info); }
                catch { TryDelete(PartPathOf(id)); throw; }
            }
            finally
            {
                _gate.Release();
            }
            log.LogInformation("File: {User} {From} → {To}, comincia l'invio a pezzi di «{Name}» ({Size} byte)",
                t.Username, me.Name, info.ToName, fileName, size);
            return Results.Json(new { id, partSize = info.PartSize, parts = info.Parts }, statusCode: 201);
        });

        app.MapGet("/v1/vpn/files/uploads", (HttpContext ctx) =>
        {
            if (Caller(ctx, out var t, out var me) is { } denied)
                return denied;
            PurgeExpiredFiles();
            return Results.Json(new { uploads = store.ListUploads(t.AccountId, me.Id).Select(UploadView) });
        });

        app.MapGet("/v1/vpn/files/uploads/{id}", (HttpContext ctx, string id) =>
            Upload(ctx, id, out _, out _, out var up) is { } denied ? denied : Results.Json(UploadView(up)));

        app.MapPut("/v1/vpn/files/uploads/{id}/parts/{n}", async (HttpContext ctx, string id, string n) =>
        {
            if (Upload(ctx, id, out var t, out var me, out var up) is { } denied)
                return denied;
            if (up.State != TransferInfo.Uploading)
                return UploadClosed();
            if (!long.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out var idx) || idx >= up.Parts)
                return SyncApp.Err(400, "invalid_part", up.Parts == 0
                    ? "Questo file è vuoto: non ha pezzi, si completa subito."
                    : $"Numero del pezzo non valido: vanno da 0 a {up.Parts - 1}.");
            if (!TryParseSha(ctx.Request.Headers[PartShaHeader].ToString(), out var expectedSha))
                return SyncApp.Err(400, "part_sha_missing", $"Serve l'intestazione {PartShaHeader} con lo SHA-256 del pezzo in esadecimale.");
            var offset = idx * up.PartSize;
            var length = (int)Math.Min(up.PartSize, up.Size - offset);
            // Il corpo di un pezzo: la sua grandezza più un margine, qualunque sia il limite degli altri corpi.
            SetBodyLimit(ctx, up.PartSize + PartBodyMargin);
            if (ctx.Request.ContentLength is { } declared && declared != length)
                return PartSize(length);

            // Il pezzo si legge tutto e si controlla prima di scrivere: uno rovinato non tocca il file. Il byte in più dice se
            // il corpo è più lungo del pezzo (8 MiB + 1 nel pool diventerebbero 16).
            var buffer = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                int got = 0, read;
                while (got < length && (read = await ctx.Request.Body.ReadAsync(buffer.AsMemory(got, length - got), ctx.RequestAborted)) > 0)
                    got += read;
                if (got != length || await ctx.Request.Body.ReadAsync(new byte[1], ctx.RequestAborted) > 0)
                    return PartSize(length);
                if (!SHA256.HashData(buffer.AsSpan(0, length)).AsSpan().SequenceEqual(expectedSha))
                    return SyncApp.Err(422, "part_corrupt", "Il pezzo è arrivato rovinato (lo SHA-256 non corrisponde): rimandalo.");

                using var writing = _uploads.TryWrite(id);
                if (writing is null)
                    return UploadClosed();
                // Mentre arrivava il corpo il caricamento può essere stato completato, annullato o scaduto.
                if (store.FindUpload(t.AccountId, me.Id, id) is not { } now)
                    return UploadNotFound();
                if (now.State != TransferInfo.Uploading)
                    return UploadClosed();
                try
                {
                    using var handle = File.OpenHandle(PartPathOf(id), FileMode.Open, FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
                    // Scrittura fino in fondo anche se chi manda chiude adesso: niente pezzi scritti a metà.
                    await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, length), offset, CancellationToken.None);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    Remove(id); // il file parziale non c'è più: il caricamento non si può finire
                    return UploadNotFound();
                }
                return store.MarkPart(id, idx, _time.GetUtcNow()) ? Results.NoContent() : UploadNotFound();
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException && ctx.RequestAborted.IsCancellationRequested)
            {
                return Results.Empty; // chi manda ha interrotto il pezzo (pausa): non conta, e non è un errore del server
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        });

        app.MapPost("/v1/vpn/files/uploads/{id}/complete", async (HttpContext ctx, string id) =>
        {
            if (Upload(ctx, id, out var t, out var me, out _) is { } denied)
                return denied;
            using var closing = await _uploads.CloseAsync(id, ctx.RequestAborted);
            // Dopo l'attesa dei pezzi in scrittura si rilegge: un altro complete o un annullamento può essere passato prima.
            if (store.FindUpload(t.AccountId, me.Id, id) is not { } up)
                return UploadNotFound();
            if (up.State == TransferInfo.Ready)
                return Results.Json(View(up), statusCode: 201); // già completato: stessa risposta (la prima si era persa)

            var received = store.ReceivedParts(id).ToHashSet();
            var missing = new List<long>();
            for (long i = 0; i < up.Parts; i++)
                if (!received.Contains(i))
                    missing.Add(i);
            if (missing.Count > 0)
                return Results.Json(new
                {
                    error = "parts_missing",
                    message = $"Mancano {missing.Count} pezzi: mandali e riprova.",
                    missing,
                }, statusCode: 409);

            // L'impronta legge tutto il file: per un file grande ci vogliono minuti. Si va fino in fondo anche se chi ha
            // chiamato si stanca e chiude; se richiama complete, aspetta questo e riceve la stessa risposta.
            string sha;
            try
            {
                await using var fs = new FileStream(PartPathOf(id), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
                sha = Convert.ToHexString(await SHA256.HashDataAsync(fs, CancellationToken.None)).ToLowerInvariant();
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                Remove(id);
                return UploadNotFound();
            }
            File.Move(PartPathOf(id), PathOf(id));
            if (!store.CompleteUpload(id, sha, _time.GetUtcNow()))
            {
                TryDelete(PathOf(id)); // la riga non c'è più (non succede: chi chiude è uno solo)
                return UploadNotFound();
            }
            var info = store.FindUpload(t.AccountId, me.Id, id)!;
            log.LogInformation("File: {User} {From} → {To}, finito l'invio a pezzi di «{Name}» ({Size} byte)",
                t.Username, me.Name, info.ToName, info.FileName, info.Size);
            return Results.Json(View(info), statusCode: 201);
        });

        app.MapDelete("/v1/vpn/files/uploads/{id}", async (HttpContext ctx, string id) =>
        {
            if (Upload(ctx, id, out var t, out var me, out _) is { } denied)
                return denied;
            using var closing = await _uploads.CloseAsync(id, ctx.RequestAborted);
            if (store.FindUpload(t.AccountId, me.Id, id) is not { } up)
                return UploadNotFound();
            if (up.State != TransferInfo.Uploading)
                return SyncApp.Err(409, "upload_closed", "Il file è già pronto per il destinatario: ora lo può solo rifiutare lui.");
            Remove(id);
            log.LogInformation("File: {User} {From} ha annullato l'invio di «{Name}» a {To}", t.Username, me.Name, up.FileName, up.ToName);
            return Results.NoContent();
        });

        // ---------- ricezione ----------

        app.MapGet("/v1/vpn/files", (HttpContext ctx) =>
        {
            if (Caller(ctx, out var t, out var me) is { } denied)
                return denied;
            PurgeExpiredFiles();
            return Results.Json(new { files = store.ListTransfersFor(t.AccountId, me.Name).Select(View) });
        });

        // Scaricamento di un file pronto, anche a pezzi con Range (206 e Content-Range). Non cancella niente: lo fa done.
        app.MapGet("/v1/vpn/files/{id}/content", (HttpContext ctx, string id) =>
        {
            if (Caller(ctx, out var t, out var me) is { } denied)
                return denied;
            PurgeExpiredFiles();
            if (!IdRegex().IsMatch(id) || store.FindTransfer(t.AccountId, me.Name, id) is not { } info)
                return NotFound();
            FileStream fs;
            try
            {
                // FileShare.Delete: done o reject di un altro scaricamento in parallelo cancellano anche su Windows.
                fs = new FileStream(PathOf(id), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    1 << 16, FileOptions.Asynchronous);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return NotFound();
            }
            ctx.Response.Headers["X-File-Name"] = Uri.EscapeDataString(info.FileName);
            if (info.Sha256 is { } sha)
                ctx.Response.Headers["X-File-Sha256"] = sha;
            return Results.File(fs, "application/octet-stream", enableRangeProcessing: true);
        });

        app.MapPost("/v1/vpn/files/{id}/accept", async (HttpContext ctx, string id) =>
        {
            if (Caller(ctx, out var t, out var me) is { } denied)
                return denied;
            PurgeExpiredFiles();
            if (!IdRegex().IsMatch(id) || store.FindTransfer(t.AccountId, me.Name, id) is not { } info || !File.Exists(PathOf(id)))
                return NotFound();
            await using (var fs = new FileStream(PathOf(id), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                ctx.Response.ContentType = "application/octet-stream";
                ctx.Response.ContentLength = fs.Length;
                ctx.Response.Headers["X-File-Name"] = Uri.EscapeDataString(info.FileName);
                await fs.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
            }
            // Cancellato solo a scaricamento finito: se la connessione cade prima, il file resta in attesa.
            Remove(id);
            log.LogInformation("File: {User} {To} ha accettato «{Name}»", t.Username, me.Name, info.FileName);
            return Results.Empty;
        });

        app.MapPost("/v1/vpn/files/{id}/done", (HttpContext ctx, string id) =>
        {
            if (Caller(ctx, out var t, out var me) is { } denied)
                return denied;
            if (!IdRegex().IsMatch(id) || store.FindTransfer(t.AccountId, me.Name, id) is not { } info)
                return NotFound();
            Remove(id);
            log.LogInformation("File: {User} {To} ha ricevuto «{Name}»", t.Username, me.Name, info.FileName);
            return Results.NoContent();
        });

        app.MapPost("/v1/vpn/files/{id}/reject", (HttpContext ctx, string id) =>
        {
            if (Caller(ctx, out var t, out var me) is { } denied)
                return denied;
            if (!IdRegex().IsMatch(id) || store.FindTransfer(t.AccountId, me.Name, id) is not { } info)
                return NotFound();
            Remove(id);
            log.LogInformation("File: {User} {To} ha rifiutato «{Name}»", t.Username, me.Name, info.FileName);
            return Results.NoContent();
        });
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { /* resta un file orfano: nessun record lo indica */ }
    }

    private sealed class DiskFullException(long usable, long written) : Exception
    {
        public long Usable { get; } = usable;
        public long Written { get; } = written;
    }
}
