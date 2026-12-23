using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace RdpManager.Core;

/// <summary>Il server ha risposto con un errore del contratto (<c>Code</c> è il codice, mai il testo, a decidere).</summary>
public sealed class SyncServerException(HttpStatusCode status, string code, string message, int? retryAfterSeconds = null)
    : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
    public string Code { get; } = code;
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;
}

/// <summary>Il server non risponde (VPN spenta, indirizzo sbagliato, tempo scaduto), oppure il proxy davanti
/// al server risponde ma il servizio dietro è spento (502/504: <see cref="ServerDown"/>).</summary>
public sealed class SyncUnreachableException(string message, Exception? inner = null, bool serverDown = false)
    : Exception(message, inner)
{
    /// <summary>Vero se l'indirizzo è giusto e raggiungibile, ma il servizio di sincronizzazione è spento.</summary>
    public bool ServerDown { get; } = serverDown;
}

public enum RemoteDocumentKind { Missing, NotModified, Found }

/// <param name="Generation">Generazione attuale dell'account (<c>X-Rdpm-Generation</c>; null = server vecchio).</param>
/// <param name="DocumentGeneration">Generazione con cui il documento è stato scritto (<c>X-Rdpm-Document-Generation</c>;
/// null = server vecchio o documento mancante). Più bassa di <paramref name="Generation"/> = cifrato con una password di prima.</param>
public sealed record RemoteDocument(RemoteDocumentKind Kind, byte[]? Blob, string? Etag, long? Generation = null,
    long? DocumentGeneration = null);

/// <param name="Conflict">Vero se la versione è cambiata: nulla è stato scritto.</param>
public sealed record PutOutcome(bool Conflict, string? Etag, long? Generation = null);

/// <summary>Esito dell'accesso: token, obbligo di cambiare la password (provvisoria) e generazione dell'account (null = server vecchio).</summary>
public sealed record LoginResult(string Token, bool MustChangePassword, long? Generation);

/// <summary>Esito del cambio password: nuovo ETag del documento (null se l'account non ne ha) e nuova generazione.</summary>
public sealed record PasswordChanged(string? Etag, long Generation);

/// <summary>Chiamate HTTP del contratto v1 (docs/sync-server-api.md), senza logica di sincronizzazione.</summary>
public sealed class SyncHttp : IDisposable
{
    private readonly HttpClient _http;

    public SyncHttp(string baseUrl, TimeSpan? timeout = null)
    {
        var url = NormalizeUrl(baseUrl);
        // un indirizzo della VPN si chiama solo dalla VPN, senza proxy (VpnInsideServer.HandlerFor)
        _http = VpnInsideServer.HandlerFor(url) is { } inside ? new HttpClient(inside, disposeHandler: true) : new HttpClient();
        _http.BaseAddress = new Uri(url);
        _http.Timeout = timeout ?? TimeSpan.FromSeconds(20);
    }

    /// <summary>Rende buono l'indirizzo scritto a mano: senza schema aggiunge «https://» (solo per IP e nomi di rete
    /// locale «http://»), «http://» verso le porte HTTPS (443, 8443) diventa «https://», toglie le barre finali e un
    /// «/api» o «/v1» in fondo. Lancia ArgumentException se non è un indirizzo.</summary>
    public static string NormalizeUrl(string? url)
    {
        var text = (url ?? "").Trim();
        if (text.Length == 0)
            throw new ArgumentException("Indica l'indirizzo del server.");
        if (!text.Contains("://", StringComparison.Ordinal))
            text = (IsLocalHostText(text) ? "http://" : "https://") + text; // il server reale è solo HTTPS; IP e nomi locali restano http
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0)
            throw new ArgumentException("L'indirizzo del server non è valido (esempio: https://sync.example.com:8443).");
        var scheme = uri.Scheme;
        // Caddy sulla 8443 parla solo HTTPS: con «http://» risponde 400 «Client sent an HTTP request to an HTTPS server».
        if (scheme == "http" && uri.Port is 443 or 8443)
            scheme = "https";
        var path = uri.AbsolutePath.TrimEnd('/');
        foreach (var suffix in new[] { "/api", "/v1" })
            if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                path = path[..^suffix.Length].TrimEnd('/');
        var defaultPort = scheme == "https" ? 443 : 80;
        var port = uri.Port == defaultPort ? "" : ":" + uri.Port;
        return $"{scheme}://{uri.Host}{port}{path}/";
    }

    private static bool IsLocalHostText(string text)
    {
        var host = text.Split('/', 2)[0];
        if (host.StartsWith('['))
            return true;
        host = host.Split(':', 2)[0];
        return IPAddress.TryParse(host, out _) || !host.Contains('.') || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Messaggio chiaro per un 400 senza il formato del server (di solito risponde il proxy, non rdpm-sync).</summary>
    public static string BadRequestMessage(string body) =>
        body.Contains("HTTP request to an HTTPS server", StringComparison.OrdinalIgnoreCase)
            ? "L'indirizzo usa «http://» ma il server vuole una connessione protetta: scrivi «https://» davanti (esempio: https://server.example.com:8443)."
            : "Il server ha rifiutato la richiesta (errore 400): controlla l'indirizzo (senza «/api» o altro in fondo) e che il programma sia aggiornato.";

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            var response = await _http.SendAsync(request, ct);
            // 502/504 vengono dal proxy HTTPS (Caddy sul Synology), non da rdpm-sync: il servizio dietro è spento
            // o si sta riavviando (succede dopo un riavvio del NAS). Non è un errore dell'account: si lavora in locale
            // e si riprova, come con la VPN spenta. (503 invece lo usa anche rdpm-sync, con un codice nel corpo.)
            if (response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
            {
                var status = (int)response.StatusCode;
                response.Dispose();
                throw new SyncUnreachableException(
                    $"Il server di sincronizzazione è spento o si sta riavviando (errore {status}).", serverDown: true);
            }
            return response;
        }
        catch (HttpRequestException ex)
        {
            throw new SyncUnreachableException("Il server di sincronizzazione non è raggiungibile.", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new SyncUnreachableException("Il server di sincronizzazione non risponde.", ex);
        }
    }

    private static async Task<SyncServerException> ErrorAsync(HttpResponseMessage r, CancellationToken ct)
    {
        string code = "error", message = $"Errore del server ({(int)r.StatusCode}).";
        int? retry = null;
        string raw = "";
        try
        {
            raw = await r.Content.ReadAsStringAsync(ct);
            var body = JsonDocument.Parse(raw).RootElement;
            if (body.TryGetProperty("error", out var c) && c.GetString() is { } cs)
                code = cs;
            if (body.TryGetProperty("message", out var m) && m.GetString() is { } ms)
                message = ms;
            if (body.TryGetProperty("retryAfterSeconds", out var ra) && ra.ValueKind == JsonValueKind.Number)
                retry = ra.GetInt32();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            // corpo non JSON: resta il messaggio generico
        }
        if (code == "error" && r.StatusCode == HttpStatusCode.BadRequest)
        {
            code = "bad_request";
            message = BadRequestMessage(raw);
        }
        return new SyncServerException(r.StatusCode, code, message, retry);
    }

    private static HttpRequestMessage Authorized(HttpMethod method, string path, string token)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    public async Task<bool> HealthAsync(CancellationToken ct = default)
    {
        using var r = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "health"), ct);
        return r.IsSuccessStatusCode;
    }

    /// <summary>Crea l'account con la chiave di amministrazione (<c>X-Admin-Key</c>).</summary>
    public async Task CreateAccountAsync(string adminKey, string username, string authSecret, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "v1/admin/accounts")
        {
            Content = JsonContent.Create(new { username, password = authSecret }),
        };
        req.Headers.Add("X-Admin-Key", adminKey);
        using var r = await SendAsync(req, ct);
        if (!r.IsSuccessStatusCode)
            throw await ErrorAsync(r, ct);
    }

    /// <summary>Registra un account dall'app (senza chiave di amministrazione); il codice solo se il server lo chiede.</summary>
    public async Task RegisterAsync(string username, string authSecret, string? registrationCode, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "v1/register")
        {
            Content = JsonContent.Create(new { username, password = authSecret, registrationCode }),
        };
        using var r = await SendAsync(req, ct);
        if (!r.IsSuccessStatusCode)
            throw await ErrorAsync(r, ct);
    }

    /// <summary>Chiede la VPN per questo PC: manda nome e chiave PUBBLICA; stesso PC = stessa risposta.</summary>
    public Task<VpnGrant> RequestVpnDeviceAsync(string token, string pcName, string publicKey, CancellationToken ct = default)
        => RequestVpnDeviceAsync(token, pcName, publicKey, null, ct);

    /// <summary>
    /// Come sopra, con l'indirizzo che il PC ha già (<c>10.66.0.N</c>, riconferma: <see cref="VpnReconfirm"/>). rdpm-sync 1.4.0
    /// lo usa solo se crea una riga nuova (PC tolto per inattività o eliminato dalla plancia) e se è libero: così il PC
    /// riprende di solito il suo indirizzo. Un server più vecchio lo ignora. Null o vuoto: il corpo non ha <c>address</c>.
    /// </summary>
    public async Task<VpnGrant> RequestVpnDeviceAsync(string token, string pcName, string publicKey, string? address, CancellationToken ct = default)
    {
        using var req = Authorized(HttpMethod.Post, "v1/vpn/devices", token);
        req.Content = string.IsNullOrEmpty(address)
            ? JsonContent.Create(new { name = pcName, publicKey })
            : JsonContent.Create(new { name = pcName, publicKey, address });
        using var r = await SendAsync(req, ct);
        if (!r.IsSuccessStatusCode)
            throw await ErrorAsync(r, ct);
        return VpnGrant.Parse(await r.Content.ReadFromJsonAsync<JsonElement>(ct));
    }

    /// <summary>Toglie un PC dall'account (e dal tunnel del server). 404 = già tolto.</summary>
    public async Task RemoveVpnDeviceAsync(string token, string pcName, CancellationToken ct = default)
    {
        using var r = await SendAsync(Authorized(HttpMethod.Delete, "v1/vpn/devices/" + Uri.EscapeDataString(pcName), token), ct);
        if (!r.IsSuccessStatusCode && r.StatusCode != HttpStatusCode.NotFound)
            throw await ErrorAsync(r, ct);
    }

    public async Task<LoginResult> LoginAsync(string username, string authSecret, string deviceName, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "v1/login")
        {
            Content = JsonContent.Create(new { username, password = authSecret, deviceName }),
        };
        using var r = await SendAsync(req, ct);
        if (!r.IsSuccessStatusCode)
            throw await ErrorAsync(r, ct);
        var body = await r.Content.ReadFromJsonAsync<JsonElement>(ct);
        var token = body.GetProperty("token").GetString()
                    ?? throw new SyncServerException(r.StatusCode, "invalid_response", "Risposta del server non valida.");
        var must = body.TryGetProperty("mustChangePassword", out var m) && m.ValueKind == JsonValueKind.True;
        long? generation = body.TryGetProperty("generation", out var g) && g.ValueKind == JsonValueKind.Number ? g.GetInt64() : null;
        return new LoginResult(token, must, generation);
    }

    /// <summary>Cambia la password dell'account. Con un documento sul server serve quello già cifrato con la password nuova
    /// (<paramref name="document"/> e l'ETag letto: <paramref name="documentEtag"/>).</summary>
    public async Task<PasswordChanged> ChangePasswordAsync(string token, string currentSecret, string newSecret,
        byte[]? document, string? documentEtag, CancellationToken ct = default)
    {
        using var req = Authorized(HttpMethod.Post, "v1/account/password", token);
        req.Content = JsonContent.Create(new
        {
            currentSecret,
            newSecret,
            document = document is null ? null : Convert.ToBase64String(document),
            documentEtag,
        });
        using var r = await SendAsync(req, ct);
        if (!r.IsSuccessStatusCode)
            throw await ErrorAsync(r, ct);
        var body = await r.Content.ReadFromJsonAsync<JsonElement>(ct);
        var etag = body.TryGetProperty("etag", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        if (!body.TryGetProperty("generation", out var g) || g.ValueKind != JsonValueKind.Number)
            throw new SyncServerException(r.StatusCode, "invalid_response", "Risposta del server non valida.");
        return new PasswordChanged(etag, g.GetInt64());
    }

    private static long? Generation(HttpResponseMessage r) => NumberHeader(r, "X-Rdpm-Generation");

    private static long? DocumentGeneration(HttpResponseMessage r) => NumberHeader(r, "X-Rdpm-Document-Generation");

    private static long? NumberHeader(HttpResponseMessage r, string name) =>
        r.Headers.TryGetValues(name, out var v)
        && long.TryParse(v.FirstOrDefault(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var g)
            ? g : null;

    /// <summary>Le richieste del documento dicono al server che questo cliente conosce la generazione (dalla 1.23): senza,
    /// dopo un cambio o una reimpostazione della password il server risponde 409 <c>client_too_old</c>.</summary>
    private static void MarkSyncClient(HttpRequestMessage req) => req.Headers.TryAddWithoutValidation("X-Rdpm-Sync", "2");

    public async Task LogoutAsync(string token, CancellationToken ct = default)
    {
        using var r = await SendAsync(Authorized(HttpMethod.Post, "v1/logout", token), ct);
        if (!r.IsSuccessStatusCode && r.StatusCode != HttpStatusCode.Unauthorized)
            throw await ErrorAsync(r, ct);
    }

    public async Task<RemoteDocument> GetDocumentAsync(string token, string? ifNoneMatch, CancellationToken ct = default)
    {
        using var req = Authorized(HttpMethod.Get, "v1/document", token);
        MarkSyncClient(req);
        if (ifNoneMatch is not null)
            req.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        using var r = await SendAsync(req, ct);
        switch (r.StatusCode)
        {
            case HttpStatusCode.NotModified:
                return new RemoteDocument(RemoteDocumentKind.NotModified, null, ifNoneMatch, Generation(r), DocumentGeneration(r));
            case HttpStatusCode.OK:
                return new RemoteDocument(RemoteDocumentKind.Found, await r.Content.ReadAsByteArrayAsync(ct), r.Headers.ETag?.ToString(),
                    Generation(r), DocumentGeneration(r));
            default:
                var error = await ErrorAsync(r, ct);
                if (error.Code == "no_document")
                    return new RemoteDocument(RemoteDocumentKind.Missing, null, null, Generation(r));
                throw error;
        }
    }

    /// <param name="ifMatch">ETag letto per ultimo; null = primo salvataggio (<c>If-None-Match: *</c>).</param>
    public async Task<PutOutcome> PutDocumentAsync(string token, byte[] blob, string? ifMatch, CancellationToken ct = default)
    {
        using var req = Authorized(HttpMethod.Put, "v1/document", token);
        MarkSyncClient(req);
        req.Content = new ByteArrayContent(blob);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        req.Headers.TryAddWithoutValidation(ifMatch is null ? "If-None-Match" : "If-Match", ifMatch ?? "*");
        using var r = await SendAsync(req, ct);
        if (r.StatusCode == HttpStatusCode.Conflict)
            return new PutOutcome(true, null, Generation(r));
        if (!r.IsSuccessStatusCode)
            throw await ErrorAsync(r, ct);
        return new PutOutcome(false, r.Headers.ETag?.ToString(), Generation(r));
    }

    public void Dispose() => _http.Dispose();
}
