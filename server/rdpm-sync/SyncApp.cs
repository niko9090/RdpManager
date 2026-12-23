using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace RdpmSync;

public sealed record ErrorBody(string Error, string Message, string? CurrentEtag = null, int? RetryAfterSeconds = null);

public sealed record PasswordChangeRequest(string? CurrentSecret, string? NewSecret, string? Document = null, string? DocumentEtag = null);

public sealed record CredentialsRequest(string? Username, string? Password, string? DeviceName, string? RegistrationCode = null);

/// <summary>Costruisce l'applicazione web (minimal API). Contratto: docs/sync-server-api.md.</summary>
public static class SyncApp
{
    public const string Version = "1.6.0";
    private const int MinSecretLength = 16, MaxSecretLength = 256;

    /// <summary>
    /// ASPNETCORE_FORWARDEDHEADERS_ENABLED vale «true» (come la legge ASP.NET): l'indirizzo della connessione diventa quello di
    /// X-Forwarded-For, chiunque lo mandi, e <see cref="VpnEndpoints.FromVpn(HttpContext)"/> non vale più niente.
    /// </summary>
    public static bool ForwardedHeadersOn(string? value) => string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// La richiesta arriva dal server stesso: da loopback e senza le intestazioni che aggiunge un proxy (Caddy, che può stare
    /// anche lui su loopback, mette sempre X-Forwarded-For). Per esempio <c>curl http://127.0.0.1:8787/health</c> nel contenitore.
    /// </summary>
    private static bool FromServerItself(HttpContext ctx, SyncOptions options)
    {
        if (options.ConnectionAddress(ctx) is not { } remote)
            return false;
        if (remote.IsIPv4MappedToIPv6)
            remote = remote.MapToIPv4();
        var h = ctx.Request.Headers;
        return IPAddress.IsLoopback(remote) && !h.ContainsKey("X-Forwarded-For") && !h.ContainsKey("Forwarded")
               && !h.ContainsKey("X-Forwarded-Host") && !h.ContainsKey("X-Forwarded-Proto") && !h.ContainsKey("X-Real-IP");
    }

    public static WebApplication Build(SyncOptions options, TimeProvider? time = null, string? url = null,
        IWireGuardPeers? wireGuard = null, Action<ILoggingBuilder>? configureLogging = null)
    {
        time ??= TimeProvider.System;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls(url ?? $"http://{options.ListenAddress}:{options.Port}");
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            // Limite per tutti i corpi: il documento, che nel cambio password arriva in base64 (un terzo in più), più un
            // margine per gli altri campi. I file fra i PC lo cambiano per conto loro (vedi VpnFiles).
            k.Limits.MaxRequestBodySize = (long)options.MaxDocumentBytes * 4 / 3 + 16 * 1024;
        });
        // Log senza dati sensibili: niente log delle richieste (contengono l'intestazione Authorization nei dettagli).
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        configureLogging?.Invoke(builder.Logging);

        var store = new Store(options.DatabasePath, time);
        var byIpUser = new FailureLimiter(time, options.MaxFailuresPerIpUser, options.FailureWindow);
        var byIp = new FailureLimiter(time, options.MaxFailuresPerIp, options.FailureWindow);
        var byUser = new FailureLimiter(time, options.MaxFailuresPerUser, options.FailureWindow);
        var byIpAdmin = new FailureLimiter(time, 10, options.FailureWindow);
        var byIpRegister = new FailureLimiter(time, 10, options.FailureWindow);
        // Hash finto: un utente inesistente costa lo stesso tempo di uno esistente.
        var (dummyHash, dummySalt) = PasswordHasher.Hash("dummy", options.ServerHashIterations);

        var app = builder.Build();
        var log = app.Logger;
        if (ForwardedHeadersOn(builder.Configuration["FORWARDEDHEADERS_ENABLED"]))
            log.LogWarning("ASPNETCORE_FORWARDEDHEADERS_ENABLED è accesa: ASP.NET prende l'indirizzo del client da X-Forwarded-For, " +
                "che chiunque può scrivere, e una richiesta da Internet può fingersi un PC della VPN (elenco dei PC, plancia web). " +
                "Toglila dalle variabili del contenitore.");
        if (options.MaxFileMbSet)
            log.LogWarning("RDPM_SYNC_MAX_FILE_MB non esiste più e viene ignorata: i file fra i PC non hanno limite di " +
                "grandezza, conta solo lo spazio libero sul disco.");

        // VPN automatica: attiva solo se c'è wg0.conf (o un'implementazione fornita, nelle prove) e la chiave pubblica del server.
        if (wireGuard is null && options.VpnConfigPath.Length > 0)
            wireGuard = new WgCliPeers(options.VpnConfigPath, options.VpnInterface, options.WgPath);
        var serverKey = options.VpnServerPublicKey;
        if (serverKey.Length == 0 && options.VpnConfigPath.Length > 0)
        {
            var pubFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(options.VpnConfigPath))!, "server.pub");
            if (File.Exists(pubFile))
                serverKey = File.ReadAllText(pubFile).Trim();
        }
        var vpn = new VpnEndpoints(options, store, wireGuard, serverKey, log, time);
        if (vpn.Enabled)
        {
            app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(async () =>
            {
                try { await vpn.ReconcileAsync(); }
                catch (Exception ex) { log.LogError(ex, "VPN: allineamento iniziale di wg0.conf non riuscito"); }
            }));
            // In sottofondo: 1 minuto dopo l'avvio e poi ogni 5 salva gli handshake e toglie i PC senza contatto da troppo.
            // Si chiama subito (non con Task.Run): il primo timer nasce prima che l'avvio finisca. Si ferma con il server.
            app.Lifetime.ApplicationStarted.Register(() => _ = vpn.RunMaintenanceAsync(app.Lifetime.ApplicationStopping));
        }

        // relay: il server ha il collegamento della VPN via HTTPS (/v1/vpn/relay), per le prove e per vederlo a colpo d'occhio.
        // «isolation» (dalla 1.6): la separazione di rete fra account è applicata dal contenitore wireguard? Sempre 200. Da
        // fuori solo sì o no; il testo (con gli errori di iptables) e l'ora solo dalla VPN o dal server stesso.
        app.MapGet("/health", (HttpContext ctx) =>
        {
            var i = vpn.IsolationStatus();
            object isolation = vpn.FromVpn(ctx) || FromServerItself(ctx, options)
                ? new { applied = i.Applied, current = i.Current, appliedUtc = i.AppliedUtc, text = i.Text }
                : new { applied = i.Applied, current = i.Current };
            return Results.Json(new { status = "ok", version = Version, relay = true, isolation });
        });

        // ---------- VPN via HTTPS (relay WebSocket verso WireGuard, senza account: vedi VpnRelay) ----------
        new VpnRelay(options, () => vpn.Enabled, log).Map(app);

        // ---------- amministrazione ----------
        IResult? AdminCheck(HttpContext ctx)
        {
            if (options.AdminKey.Length == 0)
                return Err(503, "admin_disabled", "Gli endpoint di amministrazione sono spenti (manca RDPM_SYNC_ADMIN_KEY).");
            var ip = Ip(ctx);
            if (byIpAdmin.Blocked(ip) is { } wait)
                return TooMany(wait);
            var given = ctx.Request.Headers["X-Admin-Key"].ToString();
            if (!SecretEquals(given, options.AdminKey))
            {
                byIpAdmin.Fail(ip);
                log.LogWarning("Chiave di amministrazione sbagliata da {Ip}", ip);
                return Err(401, "unauthorized", "Chiave di amministrazione mancante o sbagliata.");
            }
            byIpAdmin.Reset(ip);
            return null;
        }

        app.MapPost("/v1/admin/accounts", (HttpContext ctx, CredentialsRequest? body) =>
        {
            if (AdminCheck(ctx) is { } denied)
                return denied;
            if (!Store.ValidUsername(body?.Username))
                return Err(400, "invalid_username", "Nome utente: da 3 a 64 caratteri tra lettere, cifre e . _ - @");
            if (!ValidSecret(body?.Password))
                return Err(400, "invalid_password", "Il segreto di accesso deve essere derivato dal cliente (vedi contratto).");
            if (!store.CreateAccount(body!.Username!, body.Password!, options.ServerHashIterations))
                return Err(409, "account_exists", "Esiste già un account con questo nome.");
            log.LogInformation("Account creato: {User}", body.Username);
            return Results.Json(new { username = body.Username }, statusCode: 201);
        });

        app.MapGet("/v1/admin/accounts", (HttpContext ctx) =>
            AdminCheck(ctx) ?? Results.Json(store.ListAccounts().Select(a => new
            {
                username = a.Username, createdUtc = a.Created, disabled = a.Disabled, hasDocument = a.HasDocument,
            })));

        app.MapDelete("/v1/admin/accounts/{username}", async (HttpContext ctx, string username) =>
        {
            if (AdminCheck(ctx) is { } denied)
                return denied;
            await vpn.ForgetAccountAsync(username);
            if (!store.DeleteAccount(username))
                return Err(404, "not_found", "Account inesistente.");
            log.LogInformation("Account eliminato: {User}", username);
            return Results.NoContent();
        });

        // ---------- registrazione dall'app ----------
        app.MapPost("/v1/register", (HttpContext ctx, CredentialsRequest? body) =>
        {
            if (!options.OpenRegistration && options.RegistrationCode.Length == 0)
                return Err(403, "registration_disabled", "La registrazione dall'app non è attiva su questo server.");
            var ip = Ip(ctx);
            if (byIpRegister.Blocked(ip) is { } wait)
                return TooMany(wait);
            byIpRegister.Fail(ip); // ogni tentativo conta: limita la creazione in massa di account
            if (options.RegistrationCode.Length > 0 && !SecretEquals(body?.RegistrationCode ?? "", options.RegistrationCode))
                return Err(403, "invalid_registration_code", "Codice di registrazione mancante o sbagliato.");
            if (!Store.ValidUsername(body?.Username))
                return Err(400, "invalid_username", "Nome utente: da 3 a 64 caratteri tra lettere, cifre e . _ - @");
            if (!ValidSecret(body?.Password))
                return Err(400, "invalid_password", "Il segreto di accesso deve essere derivato dal cliente (vedi contratto).");
            if (!store.CreateAccount(body!.Username!, body.Password!, options.ServerHashIterations))
                return Err(409, "account_exists", "Esiste già un account con questo nome.");
            log.LogInformation("Account registrato dall'app: {User} da {Ip}", body.Username, ip);
            return Results.Json(new { username = body.Username }, statusCode: 201);
        });

        // ---------- accesso ----------
        // Verifica credenziali con i limiti di tentativi: condivisa tra /v1/login e il login della pagina web.
        (Account? Account, IResult? Error) CheckCredentials(HttpContext ctx, string username, string secret)
        {
            var ip = Ip(ctx);
            var user = ClientKeys.NormalizeUser(username);
            string kIpUser = ip + "|" + user;
            foreach (var (limiter, key) in new[] { (byIpUser, kIpUser), (byIp, ip), (byUser, user) })
                if (limiter.Blocked(key) is { } wait)
                {
                    log.LogWarning("Accesso bloccato per troppi tentativi: utente {User} da {Ip}", user, ip);
                    return (null, TooMany(wait));
                }

            var account = Store.ValidUsername(username) ? store.FindAccount(username) : null;
            bool ok = false;
            if (account is null)
                PasswordHasher.Verify(secret, dummyHash, dummySalt, options.ServerHashIterations);
            else
                ok = PasswordHasher.Verify(secret, account.Hash, account.Salt, account.Iterations) && !account.Disabled;
            if (!ok && account is { Disabled: false, PrevHash: not null, PrevSalt: not null, PrevIterations: { } prevIterations }
                && PasswordHasher.Verify(secret, account.PrevHash, account.PrevSalt, prevIterations))
            {
                // Un PC rimasto con la password vecchia riprova di continuo: dirlo, senza contarlo come tentativo sbagliato
                // (altrimenti bloccherebbe l'account a chi ha la password nuova).
                log.LogInformation("Accesso con la password vecchia: utente {User} da {Ip}", user, ip);
                return (null, Err(401, "password_changed", "La password dell'account è cambiata: accedi con quella nuova"));
            }
            if (!ok)
            {
                byIpUser.Fail(kIpUser);
                byIp.Fail(ip);
                byUser.Fail(user);
                log.LogWarning("Accesso fallito: utente {User} da {Ip}", user, ip);
                return (null, Err(401, "invalid_credentials", "Utente o password sbagliati."));
            }

            byIpUser.Reset(kIpUser);
            log.LogInformation("Accesso riuscito: utente {User} da {Ip}", user, ip);
            return (account, null);
        }

        app.MapPost("/v1/login", (HttpContext ctx, CredentialsRequest? body) =>
        {
            if (body?.Username is not { Length: > 0 } || !ValidSecret(body.Password))
                return Err(400, "invalid_request", "Servono username e password (segreto derivato dal cliente).");
            var (account, error) = CheckCredentials(ctx, body.Username, body.Password!);
            if (error is not null)
                return error;
            var label = body.DeviceName is { Length: > 0 } d ? d[..Math.Min(d.Length, 64)] : null;
            var (token, expires) = store.IssueToken(account!.Id, options.TokenLifetime, label);
            return Results.Json(new { token, tokenType = "Bearer", expiresUtc = expires, username = account.Username,
                mustChangePassword = account.MustChangePassword, generation = account.Generation });
        });

        new VpnWeb(options, store, vpn, time, log, Ip).Map(app, CheckCredentials, Authenticate, Unauthorized, byIp);

        TokenInfo? Authenticate(HttpContext ctx)
        {
            var header = ctx.Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return null;
            var token = header[7..].Trim();
            return token.Length is 0 or > 200 ? null : store.ValidateToken(token);
        }

        IResult Unauthorized(HttpContext ctx)
        {
            ctx.Response.Headers.WWWAuthenticate = "Bearer";
            return Err(401, "unauthorized", "Token mancante, scaduto o revocato: rifai il login.");
        }

        // Generazione attuale dell'account (sale a ogni cambio o reimpostazione della password): nell'intestazione e restituita.
        long SetGeneration(HttpContext ctx, TokenInfo t)
        {
            var generation = store.FindAccount(t.Username)?.Generation ?? 1;
            ctx.Response.Headers["X-Rdpm-Generation"] = generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return generation;
        }

        // RdpManager 1.22 e precedenti non conoscono la generazione: dopo un cambio o una reimpostazione della password
        // unirebbero col loro stato vecchio un documento rifatto da un altro PC e cancellerebbero connessioni. Dalla
        // generazione 2 il documento lo legge e lo scrive solo chi manda «X-Rdpm-Sync: 2»; alla generazione 1 tutto come prima.
        static bool NewSyncClient(HttpContext ctx) =>
            int.TryParse(ctx.Request.Headers["X-Rdpm-Sync"].ToString().Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var v) && v >= 2;

        static IResult ClientTooOld() => Err(409, "client_too_old",
            "Questa versione di RdpManager è troppo vecchia per questo account: aggiornala (serve la 1.23 o più nuova).");

        static void SetDocumentGeneration(HttpContext ctx, long generation) =>
            ctx.Response.Headers["X-Rdpm-Document-Generation"] = generation.ToString(System.Globalization.CultureInfo.InvariantCulture);

        app.MapGet("/v1/session", (HttpContext ctx) =>
            Authenticate(ctx) is { } t
                ? Results.Json(new { username = t.Username, expiresUtc = t.ExpiresUtc })
                : Unauthorized(ctx));

        app.MapPost("/v1/logout", (HttpContext ctx) =>
        {
            if (Authenticate(ctx) is not { } t)
                return Unauthorized(ctx);
            store.RevokeToken(t.TokenId);
            return Results.NoContent();
        });

        app.MapPost("/v1/logout-all", (HttpContext ctx) =>
        {
            if (Authenticate(ctx) is not { } t)
                return Unauthorized(ctx);
            var n = store.RevokeAllTokens(t.AccountId);
            log.LogInformation("Token revocati: {Count} per {User}", n, t.Username);
            return Results.Json(new { revoked = n });
        });

        vpn.Map(app, Authenticate, Unauthorized, CheckCredentials);

        // ---------- cambio password ----------
        app.MapPost("/v1/account/password", (HttpContext ctx, PasswordChangeRequest? body) =>
        {
            if (Authenticate(ctx) is not { } t)
                return Unauthorized(ctx);
            if (!ValidSecret(body?.CurrentSecret) || !ValidSecret(body?.NewSecret))
                return Err(400, "invalid_request", "Servono currentSecret e newSecret (segreti derivati dal cliente).");

            byte[]? document = null;
            if (body!.Document is { } b64)
            {
                try { document = Convert.FromBase64String(b64); }
                catch (FormatException) { return Err(400, "invalid_document", "Il documento non è base64 valido."); }
                if (document.Length > options.MaxDocumentBytes)
                    return Err(413, "too_large", $"Il documento supera {options.MaxDocumentBytes} byte.");
                if (document.Length < 1 + 12 + 16)
                    return Err(400, "invalid_document", "Documento vuoto o troppo corto: dev'essere il blob cifrato dal cliente.");
            }
            long? expected = null;
            if (body.DocumentEtag is { } e)
            {
                if (!TryParseEtag(e, out var v))
                    return Err(400, "invalid_etag", "documentEtag non valido: usa l'ETag ricevuto dal server.");
                expected = v;
            }

            var (account, error) = CheckCredentials(ctx, t.Username, body.CurrentSecret!);
            if (error is not null)
                return error;
            if (PasswordHasher.Verify(body.NewSecret!, account!.Hash, account.Salt, account.Iterations)
                || (account.PrevHash is not null && account.PrevSalt is not null && account.PrevIterations is { } pi
                    && PasswordHasher.Verify(body.NewSecret!, account.PrevHash, account.PrevSalt, pi)))
                return Err(400, "same_password", "Scegli una password diversa da quelle usate finora");

            var result = store.ChangePassword(t.AccountId, body.NewSecret!, options.ServerHashIterations, document, expected,
                t.TokenId, out var generation, out var documentVersion);
            if (result == PasswordChangeResult.DocumentRequired)
                return Err(409, "document_required", "Questo account ha un documento: serve quello cifrato con la password nuova.");
            if (result == PasswordChangeResult.Conflict)
            {
                var current = store.GetDocument(t.AccountId);
                string? currentEtag = current is null ? null : Etag(current.Version);
                if (currentEtag is not null)
                    ctx.Response.Headers.ETag = currentEtag;
                SetGeneration(ctx, t);
                return Results.Json(new ErrorBody("conflict", "Il documento è cambiato: leggilo, uniscilo e riprova.", currentEtag), statusCode: 409);
            }
            ctx.Response.Headers["X-Rdpm-Generation"] = generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
            log.LogInformation("Password cambiata: utente {User} da {Ip}", t.Username, Ip(ctx));
            return Results.Json(new { etag = documentVersion is { } dv ? Etag(dv) : null, generation });
        });

        // ---------- documento ----------
        app.MapGet("/v1/document", (HttpContext ctx) =>
        {
            if (Authenticate(ctx) is not { } t)
                return Unauthorized(ctx);
            if (SetGeneration(ctx, t) > 1 && !NewSyncClient(ctx))
                return ClientTooOld();
            if (store.GetDocument(t.AccountId) is not { } doc)
                return Err(404, "no_document", "Questo account non ha ancora un documento.");
            var etag = Etag(doc.Version);
            ctx.Response.Headers.ETag = etag;
            // Generazione con cui il documento è stato scritto: più bassa di quella dell'account = cifrato con una password di prima.
            SetDocumentGeneration(ctx, doc.Generation);
            ctx.Response.Headers["Last-Modified"] = doc.UpdatedUtc.ToString("R");
            if (ctx.Request.Headers.IfNoneMatch.ToString().Trim() == etag)
                return Results.StatusCode(304);
            return Results.Bytes(doc.Blob, "application/octet-stream");
        });

        app.MapPut("/v1/document", async (HttpContext ctx) =>
        {
            if (Authenticate(ctx) is not { } t)
                return Unauthorized(ctx);
            if (SetGeneration(ctx, t) > 1 && !NewSyncClient(ctx))
                return ClientTooOld();

            var ifMatch = ctx.Request.Headers.IfMatch.ToString().Trim();
            var ifNoneMatch = ctx.Request.Headers.IfNoneMatch.ToString().Trim();
            long expected;
            if (ifNoneMatch == "*" && ifMatch.Length == 0)
                expected = 0;
            else if (ifMatch.Length > 0 && ifNoneMatch.Length == 0)
            {
                if (!TryParseEtag(ifMatch, out expected))
                    return Err(400, "invalid_etag", "If-Match non valido: usa l'ETag ricevuto dal server.");
            }
            else if (ifMatch.Length == 0 && ifNoneMatch.Length == 0)
                return Err(428, "precondition_required", "Serve If-Match con l'ETag letto (o If-None-Match: * per il primo salvataggio).");
            else
                return Err(400, "invalid_etag", "Usa solo If-Match oppure solo If-None-Match: *.");

            if (ctx.Request.ContentLength is { } len && len > options.MaxDocumentBytes)
                return Err(413, "too_large", $"Il documento supera {options.MaxDocumentBytes} byte.");
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await ctx.Request.Body.ReadAsync(buffer)) > 0)
            {
                ms.Write(buffer, 0, read);
                if (ms.Length > options.MaxDocumentBytes)
                    return Err(413, "too_large", $"Il documento supera {options.MaxDocumentBytes} byte.");
            }
            // Un blob valido ha almeno versione + nonce + tag.
            if (ms.Length < 1 + 12 + 16)
                return Err(400, "invalid_document", "Documento vuoto o troppo corto: dev'essere il blob cifrato dal cliente.");

            if (store.PutDocument(t.AccountId, expected, ms.ToArray(), out var version, out var documentGeneration) == PutResult.Conflict)
            {
                var current = store.GetDocument(t.AccountId);
                string? currentEtag = current is null ? null : Etag(current.Version);
                if (currentEtag is not null)
                    ctx.Response.Headers.ETag = currentEtag;
                return Results.Json(new ErrorBody("conflict", "Il documento è cambiato: leggilo, uniscilo e riprova.", currentEtag), statusCode: 409);
            }
            ctx.Response.Headers.ETag = Etag(version);
            SetDocumentGeneration(ctx, documentGeneration);
            return Results.Json(new { etag = Etag(version), version }, statusCode: expected == 0 ? 201 : 200);
        });

        return app;
    }

    public static string Etag(long version) => $"\"v{version}\"";

    public static bool TryParseEtag(string text, out long version)
    {
        version = 0;
        var s = text.Trim();
        return s.Length > 3 && s[0] == '"' && s[^1] == '"' && s[1] == 'v'
               && long.TryParse(s[2..^1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out version)
               && version > 0;
    }

    private static bool ValidSecret(string? s) => s is { Length: >= MinSecretLength and <= MaxSecretLength };

    private static string Ip(HttpContext ctx) =>
        ClientIp(ctx.Connection.RemoteIpAddress, ctx.Request.Headers["X-Forwarded-For"].ToString());

    /// <summary>
    /// Indirizzo del cliente per i limiti di tentativi. Sul NAS il server sta dietro Caddy: la connessione arriva sempre
    /// dal gateway Docker, quindi senza questo tutti i clienti sarebbero «lo stesso indirizzo». Si usa l'ULTIMO valore di
    /// X-Forwarded-For (lo aggiunge il proxy; il primo lo scrive il cliente) e solo se la connessione viene da loopback o
    /// dalla rete Docker (172.16.0.0/12). Da qualunque altro indirizzo (es. un PC in VPN, 10.66.0.x) conta la connessione.
    /// </summary>
    public static string ClientIp(IPAddress? remote, string? forwardedFor)
    {
        if (remote is null)
            return "?";
        if (remote.IsIPv4MappedToIPv6)
            remote = remote.MapToIPv4();
        if (!IsTrustedProxy(remote) || string.IsNullOrWhiteSpace(forwardedFor))
            return remote.ToString();
        var last = forwardedFor.Split(',')[^1].Trim();
        return IPAddress.TryParse(last, out var client) ? client.ToString() : remote.ToString();
    }

    private static bool IsTrustedProxy(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip))
            return true;
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;
        var b = ip.GetAddressBytes();
        return b[0] == 172 && b[1] >= 16 && b[1] <= 31;
    }

    private static bool SecretEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(a)), SHA256.HashData(Encoding.UTF8.GetBytes(b)));

    internal static IResult Err(int status, string code, string message) =>
        Results.Json(new ErrorBody(code, message), statusCode: status);

    private static IResult TooMany(TimeSpan wait)
    {
        int seconds = (int)Math.Ceiling(wait.TotalSeconds);
        return new RetryResult(seconds);
    }

    internal sealed class RetryResult(int seconds) : IResult
    {
        public async Task ExecuteAsync(HttpContext ctx)
        {
            ctx.Response.StatusCode = 429;
            ctx.Response.Headers.RetryAfter = seconds.ToString();
            await ctx.Response.WriteAsJsonAsync(new ErrorBody("too_many_attempts",
                "Troppi tentativi sbagliati: riprova più tardi.", RetryAfterSeconds: seconds));
        }
    }
}
