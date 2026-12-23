using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace RdpManager.Core;

/// <summary>Un file in arrivo da un altro PC dello stesso account: si riceve da solo, senza domande.</summary>
public sealed record IncomingFile(string Id, string From, string FileName, long Size, DateTimeOffset CreatedUtc);

/// <summary>
/// Scambio di file fra i PC della VPN tramite rdpm-sync (<c>/v1/vpn/files</c>, stesso token della plancia). Nessuna
/// interfaccia: la usano sia Windows sia Linux. <paramref name="deviceName"/> è il nome di questo PC nella VPN.
/// </summary>
public sealed partial class VpnFileTransferClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _device;
    private readonly TimeSpan _quick, _idle, _complete;
    private readonly TimeProvider _time;

    /// <param name="timeout">Tempo massimo delle chiamate brevi (elenchi, stato, rifiuto…).</param>
    /// <param name="idleTimeout">
    /// Per i byte dei file (un pezzo, o un file intero con le rotte vecchie): tempo massimo <b>senza</b> byte che passano,
    /// predefinito 2 minuti. Riparte a ogni blocco, quindi un file lungo su una rete lenta non scade mai (un limite sul tempo
    /// totale sarebbe un limite di grandezza); una connessione ferma sì.
    /// </param>
    /// <param name="completeTimeout">
    /// Tempo massimo di <c>complete</c> e del <c>DELETE</c> di un caricamento (predefinito <see cref="CloseTimeout"/>): il
    /// server legge tutto il file per l'impronta, minuti per decine di GB, e il <c>DELETE</c> aspetta un <c>complete</c> in
    /// corso. Scaduto, lo si richiede: un <c>complete</c> ripetuto aspetta il primo.
    /// </param>
    /// <param name="time">L'orologio del tempo senza byte (predefinito quello di sistema; prove: uno finto).</param>
    public VpnFileTransferClient(string baseUrl, string deviceName, HttpMessageHandler? handler = null,
        TimeSpan? timeout = null, TimeSpan? idleTimeout = null, TimeSpan? completeTimeout = null, TimeProvider? time = null)
    {
        // un indirizzo della VPN si chiama solo dalla VPN, senza proxy (VpnInsideServer.HandlerFor)
        _http = handler is not null ? new HttpClient(handler, disposeHandler: false)
            : VpnInsideServer.HandlerFor(SyncHttp.NormalizeUrl(baseUrl)) is { } inside ? new HttpClient(inside, disposeHandler: true)
            : new HttpClient();
        _http.BaseAddress = new Uri(SyncHttp.NormalizeUrl(baseUrl));
        _http.Timeout = Timeout.InfiniteTimeSpan; // i limiti sono per chiamata (sotto)
        _device = deviceName;
        _quick = timeout ?? TimeSpan.FromSeconds(15);
        _idle = idleTimeout ?? TimeSpan.FromMinutes(2);
        _complete = completeTimeout ?? CloseTimeout;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Tempo massimo predefinito di <c>complete</c> e del <c>DELETE</c> di un caricamento (almeno 30 minuti).</summary>
    public static readonly TimeSpan CloseTimeout = TimeSpan.FromMinutes(60);

    private HttpRequestMessage Request(HttpMethod method, string path, string token)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("X-Device-Name", _device);
        return req;
    }

    /// <summary>Esegue la chiamata con un tempo massimo e traduce gli errori di rete nelle eccezioni del contratto.</summary>
    private async Task<T> CallAsync<T>(HttpRequestMessage req, TimeSpan limit, Func<HttpResponseMessage, Task<T>> read,
        CancellationToken ct, bool headersOnly = false)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        try
        {
            using var r = await _http.SendAsync(req, headersOnly ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                cts.Token);
            if (r.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
                throw new SyncUnreachableException(
                    $"Il server di sincronizzazione è spento o si sta riavviando (errore {(int)r.StatusCode}).", serverDown: true);
            if (!r.IsSuccessStatusCode)
                throw VpnDashboardClient.Error(r.StatusCode, await r.Content.ReadAsStringAsync(cts.Token));
            return await read(r);
        }
        catch (HttpRequestException ex)
        {
            throw new SyncUnreachableException("Il server di sincronizzazione non è raggiungibile.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new SyncUnreachableException("Il server di sincronizzazione non risponde.", ex);
        }
    }

    /// <summary>
    /// Invia il file al PC <paramref name="to"/> (un altro PC del tuo account) con la rotta vecchia, in una sola richiesta:
    /// serve con un server senza le rotte a pezzi (<see cref="StartUploadAsync"/>). <paramref name="progress"/> riceve i
    /// byte mandati man mano.
    /// </summary>
    /// <exception cref="SyncServerException">Rifiutato dal server (file troppo grande, PC non trovato, accesso scaduto…).</exception>
    public async Task SendAsync(string token, string to, string fileName, Stream content, CancellationToken ct = default,
        Action<long>? progress = null)
    {
        var path = $"v1/vpn/files?to={Uri.EscapeDataString(to)}&name={Uri.EscapeDataString(fileName)}";
        using var limit = new IdleLimit(_idle, _time, ct);
        using var req = Request(HttpMethod.Post, path, token);
        req.Content = new ProgressStreamContent(content, n =>
        {
            limit.Touch();
            progress?.Invoke(n);
        });
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (content.CanSeek)
            req.Content.Headers.ContentLength = content.Length;
        await CallIdleAsync(req, limit, _ => Task.FromResult(true), ct);
    }

    public async Task<IReadOnlyList<IncomingFile>> ListIncomingAsync(string token, CancellationToken ct = default)
    {
        using var req = Request(HttpMethod.Get, "v1/vpn/files", token);
        return await CallAsync(req, _quick, async r => Parse(await r.Content.ReadAsStringAsync(ct), r.StatusCode), ct);
    }

    /// <summary>
    /// Scarica il file in <paramref name="folder"/> con un nome che non ne sovrascrive altri, in una sola richiesta (rotta
    /// vecchia); il server lo cancella a scaricamento finito. Restituisce il percorso salvato.
    /// </summary>
    public async Task<string> AcceptAsync(string token, IncomingFile file, string folder, CancellationToken ct = default,
        Action<long>? progress = null)
    {
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, ".rdpm-" + Guid.NewGuid().ToString("N") + ".part");
        try
        {
            using var limit = new IdleLimit(_idle, _time, ct);
            using var req = Request(HttpMethod.Post, $"v1/vpn/files/{Uri.EscapeDataString(file.Id)}/accept", token);
            await CallIdleAsync(req, limit, async r =>
            {
                await using var src = await r.Content.ReadAsStreamAsync(limit.Token);
                await using var dst = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await CopyAsync(src, dst, n =>
                {
                    limit.Touch();
                    progress?.Invoke(n);
                }, limit.Token);
                if (dst.Length != file.Size)
                    throw new IOException("Il file è arrivato incompleto: riprova ad accettarlo.");
                return true;
            }, ct, headersOnly: true);
            return MoveToUniqueName(temp, folder, SafeLocalName(file.FileName));
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { /* file temporaneo rimasto: nome nascosto, innocuo */ }
        }
    }

    public async Task RejectAsync(string token, IncomingFile file, CancellationToken ct = default)
    {
        using var req = Request(HttpMethod.Post, $"v1/vpn/files/{Uri.EscapeDataString(file.Id)}/reject", token);
        await CallAsync(req, _quick, _ => Task.FromResult(true), ct);
    }

    /// <summary>Sposta <paramref name="temp"/> in <paramref name="folder"/> col nome dato, o «nome (1)», «nome (2)»… se c'è già.</summary>
    internal static string MoveToUniqueName(string temp, string folder, string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (int n = 0; n < 1000; n++)
        {
            var candidate = Path.Combine(folder, n == 0 ? name : $"{stem} ({n}){ext}");
            try
            {
                File.Move(temp, candidate); // senza overwrite: se esiste, lancia e si prova il nome dopo
                return candidate;
            }
            catch (IOException) when (File.Exists(candidate))
            {
            }
        }
        throw new IOException("Non trovo un nome libero nella cartella scelta.");
    }

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Nome file sicuro da scrivere sul disco: mai percorsi, caratteri riservati o nomi riservati di Windows.</summary>
    public static string SafeLocalName(string? name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var s = new string((name ?? "").Select(c => char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|'
            || invalid.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.', ' ');
        if (s.Length > 150)
            s = s[..150];
        if (s.Length == 0 || s.All(c => c == '.' || c == '_'))
            s = "file";
        if (Reserved.Contains(Path.GetFileNameWithoutExtension(s)))
            s = "_" + s;
        return s;
    }

    private static IReadOnlyList<IncomingFile> Parse(string raw, HttpStatusCode status)
    {
        try
        {
            var list = new List<IncomingFile>();
            foreach (var f in JsonDocument.Parse(raw).RootElement.GetProperty("files").EnumerateArray())
                list.Add(new IncomingFile(
                    f.GetProperty("id").GetString() ?? "",
                    f.GetProperty("from").GetString() ?? "",
                    f.GetProperty("name").GetString() ?? "",
                    f.GetProperty("size").GetInt64(),
                    f.TryGetProperty("createdUtc", out var c) && c.ValueKind == JsonValueKind.String && c.TryGetDateTimeOffset(out var t)
                        ? t : DateTimeOffset.MinValue));
            return list;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new SyncServerException(status, "invalid_response", "Risposta del server non valida.");
        }
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>Testi italiani dello scambio di file (uguali su Windows e Linux).</summary>
public static class VpnFileModel
{
    public static string FormatSize(long bytes)
    {
        var c = CultureInfo.GetCultureInfo("it-IT");
        return bytes switch
        {
            < 1024 => $"{bytes} byte",
            < 1024 * 1024 => (bytes / 1024.0).ToString("0.#", c) + " KB",
            < 1024L * 1024 * 1024 => (bytes / 1048576.0).ToString("0.#", c) + " MB",
            _ => (bytes / 1073741824.0).ToString("0.##", c) + " GB",
        };
    }

    public static string SentText(string to, string fileName) => $"«{fileName}» inviato a {to}.";

    public static string SavedText(string path) => $"File salvato in {path}";

    /// <summary>Il titolo dell'avviso a file arrivato (fumetto su Windows, notifica del desktop su Linux).</summary>
    public static string ReceivedTitle(string fileName, string from) => $"Ricevuto «{fileName}» da {from}";

    /// <summary>Il testo dell'avviso a file arrivato: dove è salvato, e che il clic apre la cartella.</summary>
    public static string ReceivedText(string path) =>
        $"Salvato in {Path.GetDirectoryName(path) ?? path}. Fai clic qui per aprire la cartella.";

    public static string SendError(Exception ex) => ex switch
    {
        SyncUnreachableException => "Il server non risponde: il file non è stato inviato.",
        SyncServerException { Status: HttpStatusCode.Unauthorized } =>
            "L'accesso all'account non è più valido: rifai l'accesso da «Account e sincronizzazione».",
        SyncServerException s => s.Message,
        FileNotFoundException or DirectoryNotFoundException => "Il file scelto non esiste più.",
        UnauthorizedAccessException or IOException => "Non riesco a leggere il file: " + ex.Message,
        _ => "Invio non riuscito: " + ex.Message,
    };

    public static string ReceiveError(Exception ex) => ex switch
    {
        SyncUnreachableException => "Il server non risponde: il file non è stato scaricato. Riproverò al prossimo avvio.",
        SyncServerException { Code: "not_found" } => "Il file non è più disponibile sul server.",
        SyncServerException s => s.Message,
        UnauthorizedAccessException or IOException => "Non riesco a salvare il file: " + ex.Message,
        _ => "Download non riuscito: " + ex.Message,
    };

    /// <summary>
    /// Dove vanno i file in arrivo: la cartella scelta nelle impostazioni (<see cref="AppSettings.ReceivedFilesFolder"/>,
    /// creata se manca), altrimenti quella dei download dell'utente (<see cref="DownloadsFolder"/>). Se la cartella scelta
    /// non si può usare (un disco che non c'è più) si usa quella dei download, e lo si scrive nel registro.
    /// </summary>
    public static string ReceiveFolder(string? chosen)
    {
        if (!string.IsNullOrWhiteSpace(chosen))
        {
            try
            {
                Directory.CreateDirectory(chosen.Trim());
                return chosen.Trim();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                AppLog.Default?.Info($"File: la cartella dei file ricevuti «{chosen}» non si può usare ({ex.Message}): uso quella dei download.");
            }
        }
        return DownloadsFolder();
    }

    /// <summary>
    /// La cartella dei download dell'utente. Su Windows quella di sistema (anche se spostata su un altro disco), altrimenti
    /// «Downloads» nel profilo. Su Linux <c>XDG_DOWNLOAD_DIR</c> (variabile o <c>user-dirs.dirs</c>, per esempio
    /// ~/Scaricati), altrimenti ~/Download o ~/Downloads se c'è, altrimenti ~/Downloads.
    /// </summary>
    public static string DownloadsFolder()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
            return WindowsDownloads() ?? Path.Combine(home, "Downloads");
        return LinuxDownloads(Environment.GetEnvironmentVariable, home);
    }

    /// <summary>La regola di Linux, con ambiente e cartella home dati (per le prove).</summary>
    internal static string LinuxDownloads(Func<string, string?> env, string home)
    {
        if (XdgPath(env("XDG_DOWNLOAD_DIR"), home) is { } fromEnv)
            return fromEnv;
        var config = env("XDG_CONFIG_HOME") is { Length: > 0 } c && Path.IsPathRooted(c) ? c : Path.Combine(home, ".config");
        try
        {
            var dirs = Path.Combine(config, "user-dirs.dirs");
            if (File.Exists(dirs))
                foreach (var line in File.ReadLines(dirs))
                {
                    var trimmed = line.Trim();
                    if (trimmed.StartsWith("XDG_DOWNLOAD_DIR=", StringComparison.Ordinal)
                        && XdgPath(trimmed["XDG_DOWNLOAD_DIR=".Length..].Trim().Trim('"'), home) is { } fromFile)
                        return fromFile;
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // si va avanti con le cartelle solite
        }
        foreach (var name in (string[])["Download", "Downloads"])
        {
            var candidate = Path.Combine(home, name);
            if (Directory.Exists(candidate))
                return candidate;
        }
        return Path.Combine(home, "Downloads");
    }

    /// <summary>Un percorso di <c>user-dirs.dirs</c>: assoluto o «$HOME/…»; «$HOME» da solo vuol dire nessuna cartella.</summary>
    private static string? XdgPath(string? value, string home)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var path = value.Trim();
        if (path == "$HOME" || path == "$HOME/")
            return null;
        if (path.StartsWith("$HOME/", StringComparison.Ordinal))
            return Path.Combine(home, path["$HOME/".Length..]);
        return path.StartsWith('/') ? path : null;
    }

    private static readonly Guid DownloadsId = new("374DE290-123F-4565-9164-39C4925E467B");

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, IntPtr token, out IntPtr path);

    /// <summary>La cartella dei download di Windows (FOLDERID_Downloads); null se non si legge.</summary>
    private static string? WindowsDownloads()
    {
        try
        {
            if (SHGetKnownFolderPath(DownloadsId, 0, IntPtr.Zero, out var raw) != 0)
                return null;
            try
            {
                return System.Runtime.InteropServices.Marshal.PtrToStringUni(raw) is { Length: > 0 } path ? path : null;
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FreeCoTaskMem(raw);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }
}

/// <summary>
/// Controlla i file in arrivo e li riceve da solo, senza domande: ogni file nuovo diventa un trasferimento
/// (<paramref name="receive"/>, di solito <see cref="VpnTransferManager.Receive"/>: a pezzi, o con la rotta vecchia se il
/// server non ha quelle a pezzi) nella cartella data da <paramref name="folder"/>. L'avviso a file arrivato lo dà chi
/// riceve (<see cref="VpnTransferManager.Received"/>); chi non lo vuole lo rifiuta dall'elenco «Trasferimenti».
/// <paramref name="known"/> salta i file già nell'elenco dei trasferimenti (per esempio ripresi dopo un riavvio).
/// <paramref name="receive"/> restituisce falso se il file lo sta già ricevendo l'altra app sullo stesso PC
/// (<see cref="VpnReceiveLock"/>): si salta senza dire niente e si riprova al giro dopo. Un file partito in questa sessione
/// non si riprende più (se la ricezione è fallita, si riprova al prossimo avvio).
/// Con <paramref name="showText"/> i messaggi di testo (<see cref="VpnTextMessage.IsTextMessage"/>) non diventano file: si
/// scaricano con <paramref name="accept"/> in una cartella temporanea sotto %TEMP%, si leggono, si cancellano e se ne
/// mostra il testo, uno alla volta; con <paramref name="textLater"/> vero (programma bloccato col PIN) aspettano. Un
/// testo che con <c>accept</c> dà 404 l'ha già preso l'altra app sullo stesso PC: sparisce senza dire niente.
/// Senza (Linux) sono file normali.
/// </summary>
public sealed class IncomingFilesCoordinator(
    Func<bool> signedIn,
    Func<CancellationToken, Task<IReadOnlyList<IncomingFile>>> load,
    Func<string> folder,
    Func<IncomingFile, string, bool> receive,
    Action<string> notify,
    Func<IncomingFile, string, CancellationToken, Task<string>>? accept = null,
    Func<IncomingFile, string, CancellationToken, Task>? showText = null,
    Func<string, bool>? known = null,
    Func<bool>? textLater = null)
{
    private readonly HashSet<string> _handled = [];
    private int _running;

    /// <summary>Un solo controllo alla volta: se il giro di prima non è finito (un testo ancora aperto), questo non fa nulla.</summary>
    public async Task CheckAsync(CancellationToken ct = default)
    {
        if (!signedIn() || Interlocked.Exchange(ref _running, 1) == 1)
            return;
        try
        {
            IReadOnlyList<IncomingFile> files;
            try
            {
                files = await load(ct);
            }
            catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or InvalidOperationException
                                           or HttpRequestException or IOException)
            {
                return; // controllo in sottofondo: un server che non risponde non deve disturbare, si riprova tra 30 s
            }
            foreach (var file in files)
            {
                if (ct.IsCancellationRequested || known?.Invoke(file.Id) == true)
                    continue;
                bool text = showText is not null && accept is not null && VpnTextMessage.IsTextMessage(file);
                if (text && textLater?.Invoke() == true)
                    continue; // resta sul server: si mostra quando si può
                if (!_handled.Add(file.Id))
                    continue;
                if (text)
                {
                    await ReceiveTextAsync(file, accept!, showText!, ct);
                    continue;
                }
                try
                {
                    if (!receive(file, folder()))
                        _handled.Remove(file.Id); // lo sta ricevendo l'altra app: al giro dopo, finito, non è più nell'elenco
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    // Non è partito (lo stato del trasferimento non si salva): si riprova al prossimo avvio, il file è sul server.
                    notify(VpnFileModel.ReceiveError(ex));
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }

    /// <summary>
    /// Messaggio di testo: scaricato in una cartella temporanea nuova, letto come UTF-8, cancellato, poi mostrato. Se il
    /// server non risponde si riprova al giro dopo (il messaggio è ancora sul server); altri errori si segnalano una volta.
    /// </summary>
    private async Task ReceiveTextAsync(IncomingFile file, Func<IncomingFile, string, CancellationToken, Task<string>> accept,
        Func<IncomingFile, string, CancellationToken, Task> showText, CancellationToken ct)
    {
        string text;
        var folder = VpnTextMessage.NewTempFolder();
        try
        {
            var saved = await accept(file, folder, ct);
            text = await VpnTextMessage.ReadAsync(saved, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _handled.Remove(file.Id); // chiusura del programma: resta sul server per il prossimo avvio
            return;
        }
        catch (SyncServerException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            // Non c'è più: l'ha già preso l'altra app sullo stesso PC (marshmelloVPN), che l'ha mostrato lei. Niente da dire.
            AppLog.Default?.Info("Testo da " + file.From + " non più sul server (" + ex.Code + "): già preso dall'altra app.");
            return;
        }
        catch (Exception ex) when (ex is SyncServerException or SyncUnreachableException or InvalidOperationException
                                       or HttpRequestException or IOException or UnauthorizedAccessException)
        {
            if (ex is SyncUnreachableException)
                _handled.Remove(file.Id);
            notify(VpnTextMessage.ReceiveError(file, ex));
            return;
        }
        finally
        {
            VpnTextMessage.DeleteTempFolder(folder);
        }
        await showText(file, text, ct);
    }
}
