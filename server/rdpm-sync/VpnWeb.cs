using System.Globalization;
using System.Net;
using System.Text;

namespace RdpmSync;

/// <summary>
/// Plancia web della VPN (HTML servito dal server). Si entra solo con un account esistente: il modulo di accesso deriva
/// il segreto dalla password come farebbe l'app e usa gli stessi limiti di tentativi del login API; l'accesso vale come
/// cookie HttpOnly. Senza accesso ogni pagina rimanda a /vpn/accesso. Ogni utente modifica ed elimina i PC del proprio
/// account; gli utenti in RDPM_SYNC_WEB_ADMINS ogni PC, e in più cambiano l'account dei PC, i giorni della scadenza e
/// reimpostano le password. Dalla 1.5 le app aprono la stessa sessione senza password: POST /v1/web/link dà un codice
/// monouso (vedi <see cref="WebLinks"/>) e GET /vpn/entra lo scambia con il cookie. Dalla 1.6 ogni rotta /vpn risponde
/// solo a chi arriva dalla VPN (<see cref="VpnEndpoints.FromVpn(HttpContext)"/>); da fuori 403 con una pagina che lo dice.
/// </summary>
public sealed class VpnWeb(SyncOptions options, Store store, VpnEndpoints vpn, TimeProvider time, ILogger log,
    Func<HttpContext, string> clientIp)
{
    private const string Cookie = "rdpm_web";
    private const string Back = "<p><a href=\"/vpn\">Indietro</a></p>";
    private const string InvalidRequest = "<p class=err>Richiesta non valida: ricarica la pagina e riprova.</p>" + Back;
    private static readonly TimeSpan ConnectedWindow = VpnEndpoints.ConnectedWindow;

    private readonly HashSet<string> _admins = options.WebAdmins
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(ClientKeys.NormalizeUser).ToHashSet();

    private bool IsAdmin(TokenInfo t) => _admins.Contains(ClientKeys.NormalizeUser(t.Username));

    private (TokenInfo? Info, string Token) Session(HttpContext ctx)
    {
        var token = ctx.Request.Cookies[Cookie] ?? "";
        return token.Length is 0 or > 200 ? (null, "") : (store.ValidateToken(token), token);
    }

    private static string Csrf(string token) => Store.HashToken("csrf|" + token);

    private const string LinkExpired = "Il collegamento è scaduto: accedi con utente e password, oppure riaprilo dall'app";

    /// <summary>La pagina per chi apre la plancia da fuori dalla VPN.</summary>
    public const string OnlyFromVpn = "La plancia si apre solo da un PC o da un telefono con la VPN accesa.";

    /// <summary>
    /// Vero per le richieste della plancia web: il percorso comincia con /vpn (maiuscole o minuscole, come le rotte) o la
    /// rotta scelta è una delle sue. Le chiamate dell'app (/v1/...) non c'entrano.
    /// </summary>
    private static bool IsWebPath(HttpContext ctx) =>
        ctx.Request.Path.StartsWithSegments("/vpn", StringComparison.OrdinalIgnoreCase)
        || ctx.GetEndpoint() is Microsoft.AspNetCore.Routing.RouteEndpoint { RoutePattern.RawText: { } pattern }
           && (pattern.Equals("/vpn", StringComparison.OrdinalIgnoreCase) || pattern.StartsWith("/vpn/", StringComparison.OrdinalIgnoreCase));

    /// <summary>Codici per aprire la plancia dall'app: solo in memoria, quindi un riavvio li annulla tutti.</summary>
    private readonly WebLinks _links = new(time);

    /// <summary>La sessione web, uguale per l'accesso con la password e per il collegamento dall'app.</summary>
    private void StartSession(HttpContext ctx, long accountId)
    {
        var (token, expires) = store.IssueToken(accountId, options.WebSessionLifetime, "web");
        ctx.Response.Cookies.Append(Cookie, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = ctx.Request.IsHttps || ctx.Request.Headers["X-Forwarded-Proto"].ToString() == "https",
            Expires = expires,
            Path = "/",
        });
    }

    /// <summary>Il nome del PC che chiede il collegamento, solo per il registro: corto e senza caratteri di controllo.</summary>
    private static string DeviceOf(HttpContext ctx)
    {
        var name = ctx.Request.Headers[VpnEndpoints.DeviceHeader].ToString().Trim();
        name = new string(name.Take(64).Select(ch => char.IsControl(ch) ? '?' : ch).ToArray());
        return name.Length > 0 ? name : "(senza nome)";
    }

    /// <param name="failuresByIp">Il limitatore dei tentativi di accesso per IP: ci contano anche i codici sbagliati.</param>
    public void Map(WebApplication app, Func<HttpContext, string, string, (Account? Account, IResult? Error)> checkCredentials,
        Func<HttpContext, TokenInfo?> authenticate, Func<HttpContext, IResult> unauthorized, FailureLimiter failuresByIp)
    {
        // Prima di ogni rotta /vpn (dopo la scelta della rotta, che WebApplication fa all'inizio): da fuori dalla VPN niente
        // modulo, niente elenco, niente modifiche, e non conta come tentativo sbagliato. Un codice dell'app non si consuma.
        app.Use(async (ctx, next) =>
        {
            if (IsWebPath(ctx) && !vpn.FromVpn(ctx))
            {
                await Page(ctx, "VPN", "<p class=err>" + H(OnlyFromVpn) + "</p>", 403).ExecuteAsync(ctx);
                return;
            }
            await next(ctx);
        });

        // Dall'app: un codice monouso per aprire la plancia con l'accesso già fatto. Il percorso è relativo perché
        // dietro Caddy il server non sa il proprio nome pubblico: l'app ci mette davanti l'indirizzo che usa già.
        app.MapPost("/v1/web/link", (HttpContext ctx) =>
        {
            if (authenticate(ctx) is not { } t)
                return unauthorized(ctx);
            var code = _links.Create(t.AccountId, t.Username, DeviceOf(ctx));
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { path = "/vpn/entra?c=" + code, expiresInSeconds = (int)WebLinks.Lifetime.TotalSeconds });
        });

        // Il browser apre il collegamento. Niente 302 verso /vpn: il cookie è SameSite=Strict e la pagina arriva da fuori
        // (dall'app); una paginetta che va a /vpn da sola fa partire la navigazione dallo stesso sito, e il cookie viaggia.
        app.MapGet("/vpn/entra", (HttpContext ctx) =>
        {
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            var ip = clientIp(ctx);
            if (failuresByIp.Blocked(ip) is not null)
            {
                log.LogWarning("Plancia web dall'app bloccata per troppi tentativi da {Ip}", ip);
                return Page(ctx, "Accesso", LoginForm("Troppi tentativi sbagliati: riprova più tardi."), 429);
            }
            var owner = _links.Use(ctx.Request.Query["c"].ToString());
            // L'account dev'essere ancora quello: eliminato (o rifatto con lo stesso nome) il codice non vale più.
            var account = owner is null ? null : store.FindAccount(owner.Username);
            if (owner is null || account is null || account.Id != owner.AccountId || account.Disabled)
            {
                failuresByIp.Fail(ip);
                log.LogWarning("Collegamento alla plancia web sbagliato, scaduto o già usato da {Ip}", ip);
                return Page(ctx, "Accesso", LoginForm(LinkExpired), 400);
            }

            StartSession(ctx, account.Id);
            log.LogInformation("Plancia web aperta dall'app: utente {User}, dispositivo {Device}, da {Ip}",
                account.Username, owner.Device, ip);
            return Page(ctx, "Accesso", "<p>Apro la plancia…</p><p><a href=\"/vpn\">Apri la plancia</a></p>",
                head: "<meta http-equiv=\"refresh\" content=\"0;url=/vpn\">");
        });

        app.MapGet("/vpn/accesso", (HttpContext ctx) =>
            Session(ctx).Info is not null ? Results.Redirect("/vpn") : Page(ctx, "Accesso", LoginForm(null)));

        app.MapPost("/vpn/accesso", async (HttpContext ctx) =>
        {
            if (!ctx.Request.HasFormContentType)
                return Page(ctx, "Accesso", LoginForm("Richiesta non valida."), 400);
            var form = await ctx.Request.ReadFormAsync();
            string user = form["utente"].ToString().Trim(), password = form["password"].ToString();
            if (user.Length == 0 || password.Length == 0 || user.Length > 64 || password.Length > 256)
                return Page(ctx, "Accesso", LoginForm("Inserisci utente e password."), 400);

            var secret = ClientKeys.AuthSecret(user, password, options.WebKdfIterations);
            var (account, error) = checkCredentials(ctx, user, secret);
            if (account is null)
            {
                var blocked = error is SyncApp.RetryResult;
                var changed = error is Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<ErrorBody> { Value.Error: "password_changed" };
                return Page(ctx, "Accesso", LoginForm(blocked ? "Troppi tentativi sbagliati: riprova più tardi."
                    : changed ? "La password dell'account è cambiata: accedi con quella nuova" : "Utente o password sbagliati."),
                    blocked ? 429 : 401);
            }

            StartSession(ctx, account.Id);
            return Results.Redirect("/vpn");
        });

        app.MapPost("/vpn/esci", async (HttpContext ctx) =>
        {
            var (info, token) = Session(ctx);
            if (info is not null && await FormOk(ctx, token))
                store.RevokeToken(info.TokenId);
            ctx.Response.Cookies.Delete(Cookie, new CookieOptions { Path = "/" });
            return Results.Redirect("/vpn/accesso");
        });

        app.MapGet("/vpn", async (HttpContext ctx) =>
        {
            var (info, token) = Session(ctx);
            if (info is null)
                return Results.Redirect("/vpn/accesso");
            return Page(ctx, "VPN", await Dashboard(info, token, ctx.Request.Query["esito"].ToString()));
        });

        // Eliminazione di un PC: il proprietario o un amministratore. «/vpn/revoca» è la rotta di prima e fa la stessa cosa.
        foreach (var path in new[] { "/vpn/pc/elimina", "/vpn/revoca" })
            app.MapPost(path, async (HttpContext ctx) =>
            {
                var (info, token) = Session(ctx);
                if (info is null)
                    return Results.Redirect("/vpn/accesso");
                if (!await FormOk(ctx, token))
                    return Page(ctx, "VPN", InvalidRequest, 400);
                var form = await ctx.Request.ReadFormAsync();
                var result = TryId(form["id"], out var id)
                    ? await vpn.DeleteDeviceAsync(id, info, IsAdmin(info))
                    : new VpnEditResult(VpnEditOutcome.NotFound);
                return result.Outcome == VpnEditOutcome.Deleted
                    ? Results.Redirect("/vpn?esito=eliminato")
                    : await ProblemAsync(ctx, info, token, result);
            });

        // Modifica di un PC: nome, indirizzo, IP fisso; l'account solo gli amministratori.
        app.MapPost("/vpn/pc/modifica", async (HttpContext ctx) =>
        {
            var (info, token) = Session(ctx);
            if (info is null)
                return Results.Redirect("/vpn/accesso");
            if (!await FormOk(ctx, token))
                return Page(ctx, "VPN", InvalidRequest, 400);
            var form = await ctx.Request.ReadFormAsync();
            var result = TryId(form["id"], out var id)
                ? await vpn.EditDeviceAsync(id, info, IsAdmin(info), form["nome"].ToString(), form["indirizzo"].ToString(),
                    form["ipfisso"].ToString().Length > 0, form["account"].ToString())
                : new VpnEditResult(VpnEditOutcome.NotFound);
            return result.Outcome switch
            {
                VpnEditOutcome.Saved => Results.Redirect("/vpn?esito=modificato"),
                VpnEditOutcome.SavedNewAddress => Results.Redirect("/vpn?esito=indirizzo"),
                _ => await ProblemAsync(ctx, info, token, result),
            };
        });

        // Giorni senza contatto dopo cui un PC si toglie (solo amministratori): valgono più di RDPM_SYNC_VPN_EXPIRY_DAYS.
        app.MapPost("/vpn/impostazioni", async (HttpContext ctx) =>
        {
            var (info, token) = Session(ctx);
            if (info is null)
                return Results.Redirect("/vpn/accesso");
            if (!IsAdmin(info))
                return Page(ctx, "VPN", "<p class=err>Solo gli amministratori possono cambiare le impostazioni.</p>" + Back, 403);
            if (!await FormOk(ctx, token))
                return Page(ctx, "VPN", InvalidRequest, 400);
            var text = (await ctx.Request.ReadFormAsync())["giorni"].ToString().Trim();
            int? days = null;
            if (text.Length > 0)
            {
                if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var d) || d > VpnEndpoints.MaxExpiryDays)
                    return Page(ctx, "VPN", await Dashboard(info, token, "",
                        $"Giorni non validi: scrivi un numero da 0 a {VpnEndpoints.MaxExpiryDays} (0 = mai), oppure lascia vuoto per il valore del server."), 400);
                days = d;
            }
            vpn.SetExpiryDays(days);
            if (days is { } set)
                log.LogInformation("VPN: scadenza dei PC impostata a {Days} giorni da {Admin}", set, info.Username);
            else
                log.LogInformation("VPN: scadenza dei PC tornata al valore del server ({Days} giorni) da {Admin}", options.VpnExpiryDays, info.Username);
            return Results.Redirect("/vpn?esito=impostazioni");
        });

        // Permesso «rete di casa» di un account (solo amministratori): i suoi PC raggiungono la LAN del server.
        app.MapPost("/vpn/account/retecasa", async (HttpContext ctx) =>
        {
            var (info, token) = Session(ctx);
            if (info is null)
                return Results.Redirect("/vpn/accesso");
            if (!IsAdmin(info))
                return Page(ctx, "VPN", "<p class=err>Solo gli amministratori possono cambiare la rete di casa di un account.</p>" + Back, 403);
            if (!await FormOk(ctx, token))
                return Page(ctx, "VPN", InvalidRequest, 400);
            var form = await ctx.Request.ReadFormAsync();
            var user = form["utente"].ToString().Trim();
            var value = form["valore"].ToString();
            if (value is not ("0" or "1"))
                return Page(ctx, "VPN", InvalidRequest, 400);
            if (!Store.ValidUsername(user) || !store.SetHomeLan(user, value == "1"))
                return Page(ctx, "VPN", "<p class=err>Account non trovato.</p>" + Back, 404);
            await vpn.RefreshIsolationAsync();
            log.LogInformation("VPN: rete di casa {State} per {User} da {Admin}", value == "1" ? "data" : "tolta", user, info.Username);
            return Results.Redirect("/vpn?esito=retecasa");
        });

        app.MapPost("/vpn/account/reimposta", async (HttpContext ctx) =>
        {
            var (info, token) = Session(ctx);
            if (info is null)
                return Results.Redirect("/vpn/accesso");
            if (!IsAdmin(info))
                return Page(ctx, "VPN", "<p class=err>Solo gli amministratori possono reimpostare una password.</p>" + Back, 403);
            if (!await FormOk(ctx, token))
                return Page(ctx, "VPN", InvalidRequest, 400);
            var user = (await ctx.Request.ReadFormAsync())["utente"].ToString().Trim();
            if (ClientKeys.NormalizeUser(user) == ClientKeys.NormalizeUser(info.Username))
                return Page(ctx, "VPN", "<p class=err>Non puoi reimpostare la password del tuo account da qui: usa «Cambia password» in RdpManager o in marshmelloVPN.</p>" + Back, 400);
            var account = Store.ValidUsername(user) ? store.FindAccount(user) : null;
            if (account is null)
                return Page(ctx, "VPN", "<p class=err>Account non trovato.</p>" + Back, 404);

            var temp = TemporaryPassword.New();
            var secret = ClientKeys.AuthSecret(account.Username, temp, options.WebKdfIterations);
            if (!store.ResetPassword(account.Id, secret, options.ServerHashIterations, out _))
                return Page(ctx, "VPN", "<p class=err>Account non trovato.</p>" + Back, 404);
            log.LogInformation("Password reimpostata: utente {User} da {Admin} ({Ip})", account.Username, info.Username, clientIp(ctx));
            return Page(ctx, "VPN", "<p>Password provvisoria di <b>" + H(account.Username) + "</b>:</p><p class=temp>" + H(temp) + "</p>" +
                "<p>Comunicala a voce: al primo accesso il programma chiede di sceglierne una nuova. Non la vedrai più.</p>" + Back);
        });
    }

    private static bool TryId(string? text, out long id) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id);

    private static async Task<bool> FormOk(HttpContext ctx, string token)
    {
        if (!ctx.Request.HasFormContentType)
            return false;
        var form = await ctx.Request.ReadFormAsync();
        return form["csrf"].ToString() == Csrf(token);
    }

    /// <summary>Per chi non è amministratore: un indirizzo che non si può avere, senza dire chi lo usa.</summary>
    private const string AddressUnavailable = "Indirizzo non disponibile: scegline un altro.";

    /// <summary>
    /// Un errore di modifica o eliminazione: si torna alla plancia con il messaggio in cima. Chi non è amministratore non
    /// scopre niente dei PC degli altri account: un PC di un altro account è «non trovato» come uno che non c'è, e un
    /// indirizzo occupato è solo «non disponibile».
    /// </summary>
    private async Task<IResult> ProblemAsync(HttpContext ctx, TokenInfo info, string token, VpnEditResult r)
    {
        var admin = IsAdmin(info);
        var (status, message) = r.Outcome switch
        {
            VpnEditOutcome.NotFound or VpnEditOutcome.Forbidden => (404, "PC non trovato."),
            VpnEditOutcome.InvalidName => (400, "Nome non valido: da 1 a 64 caratteri fra lettere, cifre, spazio e . _ -"),
            VpnEditOutcome.NameTaken => (409, ClientKeys.NormalizeUser(r.Account) == ClientKeys.NormalizeUser(info.Username)
                ? "C'è già un PC con questo nome nel tuo account."
                : $"C'è già un PC con questo nome nell'account {r.Account}."),
            VpnEditOutcome.InvalidAddress => (400, "Indirizzo non valido: scrivi 10.66.0.N con N da 2 a 254."),
            VpnEditOutcome.AddressTaken => (409, admin ? $"L'indirizzo {r.Address} è già usato da un altro PC." : AddressUnavailable),
            VpnEditOutcome.AddressReserved => (409, admin ? $"L'indirizzo {r.Address} è già usato da un peer messo a mano in wg0.conf." : AddressUnavailable),
            VpnEditOutcome.AddressCooling => (409, admin
                ? $"L'indirizzo {r.Address} l'ha liberato da poco un altro account: si può riassegnare fra {VpnEndpoints.AddressCooldown.TotalMinutes:0} minuti."
                : AddressUnavailable),
            VpnEditOutcome.AccountNotFound => (404, "Account non trovato."),
            VpnEditOutcome.AccountForbidden => (403, "Solo gli amministratori possono cambiare l'account di un PC."),
            VpnEditOutcome.WireGuardDown => (503, "WireGuard non risponde: non è cambiato niente. Riprova fra poco."),
            VpnEditOutcome.Disabled => (503, "La marshmelloVPN automatica non è attiva su questo server."),
            _ => (500, "Errore inatteso."),
        };
        return Page(ctx, "VPN", await Dashboard(info, token, "", message), status);
    }

    private async Task<string> Dashboard(TokenInfo info, string token, string esito, string? error = null)
    {
        var admin = IsAdmin(info);
        var sb = new StringBuilder();
        var csrf = Csrf(token);
        sb.Append("<div class=top><span>Utente: <b>").Append(H(info.Username)).Append("</b></span>")
          .Append("<form method=post action=\"/vpn/esci\"><input type=hidden name=csrf value=\"").Append(csrf)
          .Append("\"><button class=lnk>Esci</button></form></div>");
        if (error is not null)
            sb.Append("<p class=err>").Append(H(error)).Append("</p>");
        else
            sb.Append(esito switch
            {
                "eliminato" or "revocato" =>
                    "<p class=ok>PC eliminato. Se il PC è ancora acceso e collegato all'account, si registrerà di nuovo da solo.</p>",
                "nontrovato" => "<p class=err>PC non trovato.</p>",
                "modificato" => "<p class=ok>Modifiche salvate.</p>",
                "indirizzo" => "<p class=ok>Modifiche salvate. Il PC prende l'indirizzo nuovo alla prossima riconferma (entro 15 minuti) " +
                               "o al riavvio della VPN.</p>",
                "impostazioni" => "<p class=ok>Impostazione salvata.</p>",
                "retecasa" => "<p class=ok>Rete di casa salvata: vale entro pochi secondi (le connessioni già aperte restano finché non si chiudono).</p>",
                _ => "",
            });
        // Solo per gli amministratori: la separazione fra account non è applicata, è vecchia o ha una rete sbagliata.
        if (admin && vpn.IsolationProblem() is { } problem)
            sb.Append("<p class=err>Separazione fra account da controllare: ").Append(H(problem)).Append("</p>");

        var ov = await vpn.OverviewAsync();
        sb.Append("<h2>Server marshmelloVPN</h2><dl>")
          .Append("<dt>Rete</dt><dd>").Append(H(ov.Network)).Append("</dd>")
          .Append("<dt>Indirizzo pubblico (endpoint)</dt><dd>").Append(H(ov.Endpoint.Length > 0 ? ov.Endpoint : "non impostato")).Append("</dd>");
        if (ov.Dns.Length > 0)
            sb.Append("<dt>DNS</dt><dd>").Append(H(ov.Dns)).Append("</dd>");
        sb.Append("<dt>Registrazione automatica</dt><dd>").Append(ov.Enabled ? "attiva" : "non attiva").Append("</dd></dl>");

        // Dalla 1.6 chi non è amministratore vede solo i PC del suo account (niente peer messi a mano): gli altri account
        // non si vedono fra loro. Gli amministratori vedono tutto, per gestirlo.
        var shown = admin ? ov.Devices : ov.Devices.Where(d => d.Id != 0 && d.AccountId == info.AccountId).ToList();
        var days = vpn.ExpiryDays;
        sb.Append("<h2>Dispositivi (").Append(shown.Count).Append(")</h2>")
          .Append("<p class=muted>").Append(days == 0
              ? "Nessun PC viene tolto dalla rete per inattività."
              : $"I PC senza contatto da {days} giorni si tolgono dalla rete da soli, tranne quelli con IP fisso.").Append("</p>");
        if (shown.Count == 0)
            sb.Append("<p>Nessun dispositivo registrato.</p>");
        var accounts = admin ? store.ListAccounts() : [];
        var now = time.GetUtcNow();
        foreach (var d in shown)
        {
            bool connected = d.LastContact is { } lc && now - lc <= ConnectedWindow;
            bool managed = d.Id != 0; // i peer messi a mano in wg0.conf non hanno una riga nel database
            sb.Append("<div class=card><div class=row><b>").Append(H(d.Name)).Append("</b><span class=\"")
              .Append(connected ? "on" : "off").Append("\">").Append(connected ? "Connesso" : "Non connesso").Append("</span></div>")
              .Append("<div>IP marshmelloVPN: ").Append(H(d.Address));
            if (d.FixedIp)
                sb.Append(" <span class=tag>IP fisso</span>");
            sb.Append("</div>");
            if (admin)
                sb.Append("<div>Account: ").Append(managed ? H(d.Owner) : "(peer messo a mano nel server)").Append("</div>");
            sb.Append("<div>Ultimo contatto: ").Append(d.LastContact is { } l ? H(Format(l)) + (d.FromHandshake ? " (handshake)" : " (registrazione)") : "mai")
              .Append("</div>");
            if (!managed)
                sb.Append("<div class=muted>Peer messo a mano in wg0.conf: si modifica solo lì.</div>");
            else if (d.ExpiresUtc is { } expires)
                sb.Append("<div class=muted>Si toglie dalla rete il ").Append(H(Format(expires))).Append(" se non si collega prima.</div>");
            if (managed && (admin || d.AccountId == info.AccountId))
                AppendEditForms(sb, d, csrf, accounts);
            sb.Append("</div>");
        }

        if (!admin)
        {
            sb.Append("<p class=muted>Puoi modificare ed eliminare i PC del tuo account.</p>");
            return sb.ToString();
        }

        var fromWeb = vpn.ExpiryDaysFromWeb;
        sb.Append("<h2>Impostazioni</h2><form method=post action=\"/vpn/impostazioni\"><input type=hidden name=csrf value=\"").Append(csrf)
          .Append("\"><label>Togli i PC senza contatto da N giorni (0 = mai)<input name=giorni type=number min=0 max=")
          .Append(VpnEndpoints.MaxExpiryDays).Append(" value=\"").Append(days).Append("\"></label><p class=muted>")
          .Append(fromWeb is null
              ? $"Ora vale il valore del server (RDPM_SYNC_VPN_EXPIRY_DAYS): {options.VpnExpiryDays}. Un numero salvato qui vale di più."
              : $"Impostato dalla plancia. Lascia vuoto e salva per tornare al valore del server ({options.VpnExpiryDays}).")
          .Append("</p><button>Salva</button></form>");

        // Rete di casa (dalla 1.6): i PC dell'account raggiungono la LAN del server. Fra account diversi i PC non si vedono mai.
        var homeLan = store.HomeLanUsers().ToHashSet(StringComparer.OrdinalIgnoreCase);
        sb.Append("<h2>Account (").Append(accounts.Count).Append(")</h2><table><tr><th>Utente<th>Creato<th>Documento<th>Rete di casa<th></tr>");
        foreach (var a in accounts)
        {
            var on = homeLan.Contains(a.Username);
            sb.Append("<tr><td>").Append(H(a.Username)).Append("<td>").Append(H(Format(a.Created))).Append("<td>")
              .Append(a.HasDocument ? "sì" : "no").Append("<td>").Append(on ? "sì " : "no ")
              .Append("<form method=post action=\"/vpn/account/retecasa\" style=\"display:inline\"><input type=hidden name=csrf value=\"").Append(csrf)
              .Append("\"><input type=hidden name=utente value=\"").Append(H(a.Username)).Append("\"><input type=hidden name=valore value=\"")
              .Append(on ? "0" : "1").Append("\"><button class=lnk>").Append(on ? "Togli" : "Dai").Append("</button></form><td>");
            if (ClientKeys.NormalizeUser(a.Username) != ClientKeys.NormalizeUser(info.Username))
                sb.Append("<form method=post action=\"/vpn/account/reimposta\" onsubmit=\"return confirm('Reimpostare la password di ")
                  .Append(H(a.Username)).Append("?')\"><input type=hidden name=csrf value=\"").Append(csrf)
                  .Append("\"><input type=hidden name=utente value=\"").Append(H(a.Username)).Append("\"><button class=del>Reimposta password</button></form>");
            sb.Append("</tr>");
        }
        sb.Append("</table><p class=muted>Rete di casa: i PC dell'account raggiungono anche la rete locale del server. I PC di " +
                  "account diversi non si vedono mai fra loro.</p>");
        return sb.ToString();
    }

    /// <summary>«Modifica» (chiusa in un &lt;details&gt;) ed «Elimina» per un PC che chi guarda può toccare.</summary>
    private static void AppendEditForms(StringBuilder sb, VpnDeviceView d, string csrf,
        IReadOnlyList<(string Username, DateTimeOffset Created, bool Disabled, bool HasDocument)> accounts)
    {
        sb.Append("<details><summary>Modifica</summary><form method=post action=\"/vpn/pc/modifica\" class=edit>")
          .Append("<input type=hidden name=csrf value=\"").Append(csrf).Append("\"><input type=hidden name=id value=\"").Append(d.Id).Append("\">")
          .Append("<label>Nome<input name=nome value=\"").Append(H(d.Name)).Append("\" maxlength=64 required></label>")
          .Append("<label>Indirizzo (10.66.0.N, N da 2 a 254)<input name=indirizzo value=\"").Append(H(d.Address)).Append("\" required></label>")
          .Append("<label class=check><input type=checkbox name=ipfisso value=1").Append(d.FixedIp ? " checked" : "")
          .Append(">IP fisso: non togliere mai questo PC</label>");
        if (accounts.Count > 0) // solo per gli amministratori
        {
            sb.Append("<label>Account proprietario<select name=account>");
            foreach (var a in accounts)
                sb.Append(a.Username == d.Owner ? "<option selected>" : "<option>").Append(H(a.Username)).Append("</option>");
            sb.Append("</select></label>");
        }
        sb.Append("<button>Salva</button></form></details>")
          .Append("<form method=post action=\"/vpn/pc/elimina\" onsubmit=\"return confirm('Eliminare questo PC? ")
          .Append("Se il PC è ancora acceso e collegato all\\'account, si registrerà di nuovo da solo.')\">")
          .Append("<input type=hidden name=csrf value=\"").Append(csrf).Append("\"><input type=hidden name=id value=\"").Append(d.Id)
          .Append("\"><button class=del>Elimina</button></form>");
    }

    /// <summary>Data e ora come in Italia (UTC se il server non conosce il fuso orario).</summary>
    internal static string Format(DateTimeOffset t)
    {
        TimeZoneInfo? tz = null;
        try { tz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Rome"); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        return tz is null
            ? t.UtcDateTime.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture) + " UTC"
            : TimeZoneInfo.ConvertTime(t, tz).ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>La pagina è in HTTP: protetta solo dal tunnel. Da un preferito, con la VPN spenta, la password andrebbe in chiaro.</summary>
    public const string OnlyFromApp = "Apri la plancia solo dall'app, col pulsante «Amministrazione». Questa pagina non è cifrata: " +
                                      "scrivi la password solo con la VPN accesa.";

    private static string LoginForm(string? error) =>
        "<p class=warn>" + H(OnlyFromApp) + "</p>" +
        (error is null ? "" : "<p class=err>" + H(error) + "</p>") +
        "<form method=post action=\"/vpn/accesso\"><label>Utente<input name=utente autocomplete=username autocapitalize=none required></label>" +
        "<label>Password<input name=password type=password autocomplete=current-password required></label>" +
        "<button>Entra</button></form>";

    private static string H(string s) => WebUtility.HtmlEncode(s);

    /// <param name="head">Elementi in più nell'intestazione della pagina (la paginetta di /vpn/entra ci mette il refresh).</param>
    private static IResult Page(HttpContext ctx, string title, string body, int status = 200, string head = "")
    {
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        ctx.Response.Headers["X-Frame-Options"] = "DENY";
        ctx.Response.Headers["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; form-action 'self'; frame-ancestors 'none'";
        var html = "<!doctype html><html lang=it><head><meta charset=utf-8><meta name=viewport content=\"width=device-width,initial-scale=1\">" +
            "<meta name=robots content=noindex>" + head + "<title>" + H(title == "VPN" ? "marshmelloVPN" : "marshmelloVPN · " + title) + " · RdpManager</title><style>" + Css + "</style></head><body><main><h1>" +
            H(title == "VPN" ? "Plancia marshmelloVPN" : "Plancia marshmelloVPN · " + title) + "</h1>" + body + "</main></body></html>";
        return Results.Content(html, "text/html; charset=utf-8", Encoding.UTF8, status);
    }

    private const string Css =
        "body{font-family:system-ui,sans-serif;margin:0;background:#f4f5f7;color:#1c1e21}main{max-width:640px;margin:0 auto;padding:16px}" +
        "h1{font-size:1.4rem}h2{font-size:1.1rem;margin-top:1.5rem}.card,form label,dl{background:#fff;border-radius:8px;padding:12px;margin:8px 0;display:block;box-shadow:0 1px 2px #0002}" +
        ".row{display:flex;justify-content:space-between;gap:8px}.on{color:#0a7d33;font-weight:600}.off{color:#a33}dt{color:#667;font-size:.85rem}dd{margin:0 0 8px}" +
        "input,select{display:block;width:100%;box-sizing:border-box;padding:10px;margin-top:4px;font-size:1rem}button{padding:10px 16px;font-size:1rem;border:0;border-radius:6px;background:#1a73e8;color:#fff}" +
        ".del{background:#c62828;margin-top:8px}.lnk{background:none;color:#1a73e8;padding:0}.top{display:flex;justify-content:space-between;align-items:center}" +
        "table{width:100%;border-collapse:collapse;background:#fff}td,th{padding:6px;text-align:left}.temp{font-size:1.8rem;font-family:monospace;letter-spacing:.05em;background:#fff;padding:12px;border-radius:8px}.err{color:#a00}.warn{color:#8a5a00}.ok{color:#0a7d33}.muted{color:#667;font-size:.9rem}" +
        ".tag{background:#e8f0fe;color:#1a56b8;border-radius:4px;padding:1px 6px;font-size:.85rem;margin-left:4px}" +
        "details{margin-top:8px}summary{cursor:pointer;color:#1a73e8}.edit label{box-shadow:none;padding:6px 0;margin:4px 0}" +
        ".check{display:flex;align-items:center;gap:8px}.check input{width:auto;margin:0}";
}
