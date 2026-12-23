using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace RdpManager.Core;

/// <summary>Un PC della VPN come lo vede la plancia: gli stessi dati della pagina web <c>/vpn</c> del server.</summary>
/// <param name="DeviceId">Id stabile del dispositivo dato dal server (null con un server vecchio).</param>
/// <param name="Owner">Account proprietario (null con un server vecchio o per un peer messo a mano).</param>
public sealed record VpnDashboardDevice(string Name, string Address, bool Connected, DateTimeOffset? LastContact,
    string? DeviceId = null, string? Owner = null);

/// <summary>La risposta di <c>GET v1/vpn/overview</c>: i PC e l'indirizzo del server nella sua rete, se il server lo pubblica.</summary>
/// <param name="LanEndpoint">IP:porta del server nella sua LAN adesso (vuoto con un server che non lo pubblica).</param>
/// <param name="VpnRequired">
/// Il server (1.6.0 e più recenti) non ha visto arrivare la richiesta dalla VPN: <see cref="Devices"/> è vuoto anche se i PC
/// ci sono. Falso con un server di prima, che non lo dice.
/// </param>
public sealed record VpnDashboardOverview(IReadOnlyList<VpnDashboardDevice> Devices, string LanEndpoint = "", bool VpnRequired = false);

/// <summary>Risposta del server a «Rinomina…»: il nome nuovo e l'indirizzo VPN del PC (che non cambia), senza «/32».</summary>
public sealed record VpnDeviceRenamed(string Name, string Address);

/// <summary>
/// Plancia VPN: legge l'elenco dei PC da <c>GET v1/vpn/overview</c> di rdpm-sync con il token dell'account.
/// Nessuna interfaccia qui: la usano sia Windows sia Linux.
/// </summary>
public sealed class VpnDashboardClient : IDisposable
{
    private readonly HttpClient _http;

    public VpnDashboardClient(string baseUrl, HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        // un indirizzo della VPN si chiama solo dalla VPN, senza proxy (VpnInsideServer.HandlerFor)
        _http = handler is not null ? new HttpClient(handler, disposeHandler: false)
            : VpnInsideServer.HandlerFor(SyncHttp.NormalizeUrl(baseUrl)) is { } inside ? new HttpClient(inside, disposeHandler: true)
            : new HttpClient();
        _http.BaseAddress = new Uri(SyncHttp.NormalizeUrl(baseUrl));
        _http.Timeout = timeout ?? TimeSpan.FromSeconds(15);
    }

    /// <exception cref="SyncServerException">401 (<c>unauthorized</c>), 503 <c>vpn_disabled</c> o altro errore del server.</exception>
    /// <exception cref="SyncUnreachableException">Il server non risponde.</exception>
    public async Task<IReadOnlyList<VpnDashboardDevice>> GetDevicesAsync(string token, CancellationToken ct = default)
        => (await GetOverviewAsync(token, ct)).Devices;

    /// <summary>L'elenco dei PC con, in più, l'indirizzo del server nella sua rete (<see cref="VpnServerLan"/>). Stessi errori di <see cref="GetDevicesAsync"/>.</summary>
    public async Task<VpnDashboardOverview> GetOverviewAsync(string token, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "v1/vpn/overview");
        var (status, body) = await SendAsync(req, token, ct);
        return Parse(body, status);
    }

    /// <summary>
    /// I PC di questo account (<c>GET v1/vpn/devices</c>): nome e indirizzo nella VPN, senza «/32». Il server lo dà anche a
    /// chi non arriva dalla VPN, quindi serve col tunnel giù (per esempio a sapere come si chiama questo PC). Gli altri
    /// campi non si leggono: qui non si sa chi è in linea.
    /// </summary>
    /// <exception cref="SyncServerException">401, 503 <c>vpn_disabled</c> o altro errore del server.</exception>
    /// <exception cref="SyncUnreachableException">Il server non risponde.</exception>
    public async Task<IReadOnlyList<VpnDashboardDevice>> GetAccountDevicesAsync(string token, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "v1/vpn/devices");
        var (status, body) = await SendAsync(req, token, ct);
        try
        {
            var list = new List<VpnDashboardDevice>();
            foreach (var d in JsonDocument.Parse(body).RootElement.EnumerateArray())
                if (OptionalString(d, "name") is { } name)
                    list.Add(new VpnDashboardDevice(name.Trim(), VpnDashboardModel.StripMask(OptionalString(d, "address") ?? ""), false, null));
            return list;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new SyncServerException(status, "invalid_response", "Risposta del server non valida.");
        }
    }

    /// <summary>
    /// Rinomina un PC del proprio account (<c>POST v1/vpn/devices/{nome}/rename</c>): chiave e indirizzo restano, il nome
    /// nuovo lo vedono tutti (plancia, cartella marshmelloVPN degli altri PC, marshmelloVPN).
    /// </summary>
    /// <exception cref="SyncServerException">400 <c>invalid_name</c>, 404 <c>not_found</c> (non è un PC dell'account),
    /// 409 <c>name_taken</c>, 401 <c>unauthorized</c> o altro errore del server.</exception>
    /// <exception cref="SyncUnreachableException">Il server non risponde.</exception>
    public async Task<VpnDeviceRenamed> RenameDeviceAsync(string token, string name, string newName, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "v1/vpn/devices/" + Uri.EscapeDataString((name ?? "").Trim()) + "/rename")
        {
            Content = JsonContent.Create(new { name = (newName ?? "").Trim() }),
        };
        var (status, body) = await SendAsync(req, token, ct);
        try
        {
            var root = JsonDocument.Parse(body).RootElement;
            var renamed = root.GetProperty("name").GetString();
            if (string.IsNullOrWhiteSpace(renamed))
                throw new SyncServerException(status, "invalid_response", "Risposta del server non valida.");
            return new VpnDeviceRenamed(renamed.Trim(), VpnDashboardModel.StripMask(OptionalString(root, "address") ?? ""));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new SyncServerException(status, "invalid_response", "Risposta del server non valida.");
        }
    }

    /// <summary>
    /// «Amministrazione»: un codice monouso per aprire la plancia web con l'accesso già fatto (<c>POST v1/web/link</c>, dal
    /// server 1.5.0). Il percorso è relativo al server e comincia sempre con «/»: altrimenti la risposta non vale.
    /// </summary>
    /// <param name="deviceName">Nome di questo PC, solo per il registro del server (<c>X-Device-Name</c>).</param>
    /// <exception cref="SyncServerException">404 o 405 da un server più vecchio, 401 <c>unauthorized</c> o altro errore.</exception>
    /// <exception cref="SyncUnreachableException">Il server non risponde.</exception>
    public async Task<VpnWebLink> CreateWebLinkAsync(string token, string? deviceName, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "v1/web/link");
        if (!string.IsNullOrWhiteSpace(deviceName))
            req.Headers.TryAddWithoutValidation("X-Device-Name", deviceName.Trim());
        var (status, body) = await SendAsync(req, token, ct);
        try
        {
            var root = JsonDocument.Parse(body).RootElement;
            var path = root.GetProperty("path").GetString() ?? "";
            // Solo un percorso dello stesso server: «/…», senza spazi né caratteri di controllo.
            if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) || path.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch) || ch == '\\'))
                throw new SyncServerException(status, "invalid_response", "Risposta del server non valida.");
            var seconds = root.TryGetProperty("expiresInSeconds", out var e) && e.TryGetInt32(out var s) ? s : 60;
            return new VpnWebLink(path, seconds);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new SyncServerException(status, "invalid_response", "Risposta del server non valida.");
        }
    }

    /// <summary>Manda la richiesta col token: restituisce stato e corpo di una risposta buona, altrimenti lancia l'errore.</summary>
    private async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpRequestMessage req, string token, CancellationToken ct)
    {
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var r = await _http.SendAsync(req, ct);
            if (r.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout)
                throw new SyncUnreachableException(
                    $"Il server di sincronizzazione è spento o si sta riavviando (errore {(int)r.StatusCode}).", serverDown: true);
            var body = await r.Content.ReadAsStringAsync(ct);
            if (!r.IsSuccessStatusCode)
                throw Error(r.StatusCode, body);
            return (r.StatusCode, body);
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

    internal static SyncServerException Error(HttpStatusCode status, string raw)
    {
        string code = status == HttpStatusCode.Unauthorized ? "unauthorized" : "error";
        string message = status == HttpStatusCode.Unauthorized ? "Accesso scaduto o rifiutato." : $"Errore del server ({(int)status}).";
        try
        {
            var body = JsonDocument.Parse(raw).RootElement;
            if (body.TryGetProperty("error", out var c) && c.GetString() is { } cs)
                code = cs;
            if (body.TryGetProperty("message", out var m) && m.GetString() is { } ms)
                message = ms;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // corpo non JSON: restano i valori generici
        }
        return new SyncServerException(status, code, message);
    }

    private static VpnDashboardOverview Parse(string raw, HttpStatusCode status)
    {
        try
        {
            var root = JsonDocument.Parse(raw).RootElement;
            var list = new List<VpnDashboardDevice>();
            foreach (var d in root.GetProperty("devices").EnumerateArray())
            {
                DateTimeOffset? last = d.TryGetProperty("lastContact", out var lc) && lc.ValueKind == JsonValueKind.String
                    && lc.TryGetDateTimeOffset(out var t) ? t : null;
                list.Add(new VpnDashboardDevice(
                    d.GetProperty("name").GetString() ?? "",
                    d.GetProperty("address").GetString() ?? "",
                    d.TryGetProperty("connected", out var c) && c.ValueKind == JsonValueKind.True,
                    last,
                    OptionalString(d, "deviceId"),
                    OptionalString(d, "owner")));
            }
            return new VpnDashboardOverview(list, VpnServerLan.Normalize(OptionalString(root, "lanEndpoint")),
                root.TryGetProperty("vpnRequired", out var vr) && vr.ValueKind == JsonValueKind.True);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new SyncServerException(status, "invalid_response", "Risposta del server non valida.");
        }
    }

    private static string? OptionalString(JsonElement d, string name) =>
        d.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    public void Dispose() => _http.Dispose();
}

/// <summary>
/// <see cref="VpnOff"/>: nessuna scheda di questo PC nella VPN, l'elenco si vede solo con la VPN accesa
/// (<see cref="VpnListProblem.NoVpn"/>). Con la VPN su e l'indirizzo interno che non risponde: <see cref="Unreachable"/>.
/// </summary>
public enum VpnDashboardStatus { NotSignedIn, Ok, Empty, Unauthorized, Unreachable, Disabled, Error, VpnOff }

/// <summary>Una riga della plancia, già in testo italiano.</summary>
/// <param name="Name">Nome mostrato: quello scelto dall'utente (il nome della connessione nella cartella marshmelloVPN, <see cref="VpnFolder.CustomNames"/>) o quello del PC.</param>
/// <param name="DeviceName">Nome del PC registrato nella VPN (serve per inviargli file).</param>
/// <param name="Key">Chiave del nome personalizzato (<see cref="VpnDashboardModel.NameKey"/>).</param>
/// <param name="IsThisPc">È il PC da cui si guarda la plancia (<see cref="VpnDashboardModel.MarkThisPc"/>).</param>
public sealed record VpnDashboardRow(string Name, string Address, bool Connected, string StateText, string LastContactText,
    string DeviceName = "", string Key = "", string? Owner = null, bool IsThisPc = false)
{
    /// <summary>Nome del PC da usare per la VPN: quello registrato (o il nome mostrato, per righe vecchie).</summary>
    public string Device => DeviceName.Length > 0 ? DeviceName : Name;

    /// <summary>L'utente ha dato a questo PC un nome suo.</summary>
    public bool IsRenamed => DeviceName.Length > 0 && !string.Equals(Name, DeviceName, StringComparison.Ordinal);
}

/// <summary>Cosa mostra la finestra: stato, messaggio (vuoto se tutto bene) e righe.</summary>
public sealed record VpnDashboardView(VpnDashboardStatus Status, string Message, IReadOnlyList<VpnDashboardRow> Rows)
{
    /// <summary>Si può aprire il desktop remoto solo da una riga con un IP.</summary>
    public static bool CanOpen(VpnDashboardRow row) => row.Address.Length > 0;
}

/// <summary>Decide cosa mostra la plancia VPN a partire dall'esito della lettura (nessuna interfaccia: si prova da sola).</summary>
public static class VpnDashboardModel
{
    public const int RefreshSeconds = 30;

    public static VpnDashboardView NotSignedIn() => new(VpnDashboardStatus.NotSignedIn,
        "Per vedere i PC di marshmelloVPN serve l'accesso all'account: apri «Account e sincronizzazione» dal menu Strumenti.", []);

    /// <summary>Chiave del nome personalizzato di un PC: il suo nome nella VPN (come la cartella marshmelloVPN).</summary>
    public static string NameKey(string deviceName) => "nome:" + (deviceName ?? "").Trim().ToLowerInvariant();

    public static string NameKey(VpnDashboardDevice d) => NameKey(d.Name);

    /// <summary>La stessa plancia con i nomi scelti aggiornati (dopo «Rinomina…»), riordinata.</summary>
    public static VpnDashboardView WithNames(VpnDashboardView view, IReadOnlyDictionary<string, string> names) =>
        view with
        {
            Rows = view.Rows
                .Select(r => r.Key.Length == 0 ? r : r with { Name = names.TryGetValue(r.Key, out var n) && n.Trim().Length > 0 ? n.Trim() : r.DeviceName })
                .OrderByDescending(r => r.Connected).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
        };

    /// <param name="names">Nomi scelti dall'utente (chiave <see cref="NameKey"/> → nome); null = i nomi dei PC.</param>
    public static VpnDashboardView FromDevices(IEnumerable<VpnDashboardDevice> devices, DateTimeOffset now,
        IReadOnlyDictionary<string, string>? names = null)
    {
        var rows = devices
            .Select(d =>
            {
                var key = NameKey(d);
                var shown = names is not null && names.TryGetValue(key, out var custom) && custom.Trim().Length > 0 ? custom.Trim() : d.Name;
                return new VpnDashboardRow(shown, StripMask(d.Address), d.Connected,
                    d.Connected ? "In linea" : "Non in linea", LastContactText(d.LastContact, now), d.Name, key, d.Owner);
            })
            .OrderByDescending(r => r.Connected)
            .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        return rows.Count == 0
            ? new VpnDashboardView(VpnDashboardStatus.Empty, "Nessun PC registrato in marshmelloVPN.", rows)
            : new VpnDashboardView(VpnDashboardStatus.Ok, "", rows);
    }

    /// <summary>Riepilogo in cima alla plancia: «6 di 9 PC in linea».</summary>
    /// <summary>
    /// Il PC da cui si guarda la plancia (quello con uno degli indirizzi di questo PC): in linea («sei qui») perché, se ha
    /// l'indirizzo della VPN, la sua VPN è accesa anche se il server non l'ha ancora sentito; prima nell'elenco.
    /// </summary>
    public static VpnDashboardView MarkThisPc(VpnDashboardView view, IReadOnlyCollection<string> localAddresses)
    {
        if (localAddresses.Count == 0 || view.Rows.Count == 0)
            return view;
        bool found = false;
        var rows = view.Rows.Select(r =>
        {
            if (found || !localAddresses.Contains(r.Address.Split('/')[0].Trim(), StringComparer.OrdinalIgnoreCase))
                return r;
            found = true;
            return r with { IsThisPc = true, Connected = true, StateText = "In linea · sei qui", LastContactText = "adesso" };
        }).OrderByDescending(r => r.IsThisPc).ToList();
        return found ? view with { Rows = rows } : view;
    }

    public static string Summary(VpnDashboardView view)
    {
        if (view.Rows.Count == 0)
            return "";
        int online = view.Rows.Count(r => r.Connected);
        return $"{online} di {view.Rows.Count} PC in linea";
    }

    /// <summary>Filtro della casella di ricerca: nome mostrato, nome del PC, IP o proprietario.</summary>
    public static bool Matches(VpnDashboardRow row, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;
        var q = query.Trim();
        return row.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)
               || row.DeviceName.Contains(q, StringComparison.CurrentCultureIgnoreCase)
               || row.Address.Contains(q, StringComparison.OrdinalIgnoreCase)
               || (row.Owner?.Contains(q, StringComparison.CurrentCultureIgnoreCase) ?? false);
    }

    // --- «Rinomina…» sul server, per i PC del proprio account ---

    /// <summary>Vero se il PC è dell'account <paramref name="username"/> (stesso nome senza maiuscole né spazi ai lati).</summary>
    public static bool IsOwner(string? owner, string? username) =>
        !string.IsNullOrWhiteSpace(owner) && !string.IsNullOrWhiteSpace(username)
        && SyncCrypto.NormalizeUser(owner) == SyncCrypto.NormalizeUser(username);

    /// <summary>
    /// La plancia dopo che il server ha rinominato il PC <paramref name="oldName"/> in <paramref name="newName"/>, senza
    /// aspettare la rilettura: cambiano nome del PC e chiave del nome scelto; il nome mostrato diventa quello nuovo se era
    /// quello del PC (i nomi scelti si riapplicano con <see cref="WithNames"/>).
    /// </summary>
    public static VpnDashboardView WithRenamedDevice(VpnDashboardView view, string oldName, string newName)
    {
        var renamed = (newName ?? "").Trim();
        if (renamed.Length == 0)
            return view;
        var oldKey = NameKey(oldName);
        return view with
        {
            Rows = view.Rows.Select(r => r.Key != oldKey
                ? r
                : r with { DeviceName = renamed, Key = NameKey(renamed), Name = r.IsRenamed ? r.Name : renamed }).ToList(),
        };
    }

    /// <summary>Lunghezza massima del nome di un PC nella VPN (la stessa del server).</summary>
    public const int MaxDeviceNameLength = 64;

    /// <summary>
    /// Perché il nome non va bene per un PC della VPN (le stesse regole del server: da 1 a 64 caratteri fra lettere senza
    /// accenti, cifre, spazio, «.», «_» e «-»); null se va bene. Il nome si considera senza spazi ai lati.
    /// </summary>
    public static string? DeviceNameProblem(string? name)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0)
            return "Scrivi il nome nuovo del PC.";
        if (n.Length > MaxDeviceNameLength)
            return $"Il nome è troppo lungo: al massimo {MaxDeviceNameLength} caratteri (ora sono {n.Length}).";
        if (!n.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is ' ' or '.' or '_' or '-'))
            return "Il nome può contenere solo lettere senza accenti, cifre, spazi e i segni . _ -";
        return null;
    }

    /// <summary>Il messaggio per l'utente quando il server non ha rinominato il PC.</summary>
    public static string RenameError(Exception ex, string newName) => ex switch
    {
        SyncServerException { Code: "invalid_name" } =>
            "Il server non accetta questo nome: usa da 1 a 64 caratteri fra lettere senza accenti, cifre, spazi e i segni . _ -",
        SyncServerException { Code: "name_taken" } =>
            $"Nel tuo account c'è già un PC che si chiama «{newName.Trim()}»: scegli un altro nome.",
        SyncServerException { Code: "not_found" } =>
            "Questo PC non è fra quelli del tuo account (o è appena stato rinominato o tolto da un altro PC): puoi rinominare "
            + "solo i tuoi PC. Aggiorna l'elenco e riprova.",
        SyncServerException { Status: HttpStatusCode.NotFound } =>
            "Il server non sa ancora rinominare i PC: va aggiornato. Intanto il nome resta quello di prima.",
        SyncServerException { Status: HttpStatusCode.Unauthorized } =>
            "L'accesso all'account non è più valido: rifai l'accesso da «Account e sincronizzazione».",
        SyncServerException { Code: "vpn_disabled" } => "La VPN automatica non è attiva su questo server.",
        SyncServerException s => "Il server ha risposto con un errore: " + s.Message,
        SyncUnreachableException { ServerDown: true } => "Il server di sincronizzazione è spento o si sta riavviando. Riprova tra poco.",
        SyncUnreachableException => "Il server non risponde. Controlla la connessione (e la VPN) e riprova.",
        InvalidOperationException => "Per rinominare un PC serve l'accesso all'account: apri «Account e sincronizzazione» dal menu Strumenti.",
        _ => "Non riesco a rinominare il PC: " + ex.Message,
    };

    public static VpnDashboardView FromError(Exception ex) => ex switch
    {
        VpnListNeedsVpnException { Problem: VpnListProblem.NoVpn } => Fail(VpnDashboardStatus.VpnOff, VpnInsideServer.VpnOffMessage),
        VpnListNeedsVpnException { Problem: VpnListProblem.NoAnswer } => Fail(VpnDashboardStatus.Unreachable, VpnInsideServer.NoAnswerMessage),
        VpnListNeedsVpnException v => Fail(VpnDashboardStatus.Error, v.Message),
        SyncUnreachableException { ServerDown: true } => Fail(VpnDashboardStatus.Unreachable,
            "Il server di sincronizzazione è spento o si sta riavviando. Riprova tra poco."),
        SyncUnreachableException => Fail(VpnDashboardStatus.Unreachable,
            "Il server non risponde. Controlla la connessione (e la VPN) e premi Aggiorna."),
        SyncServerException { Status: HttpStatusCode.Unauthorized } => Fail(VpnDashboardStatus.Unauthorized,
            "L'accesso all'account non è più valido: rifai l'accesso da «Account e sincronizzazione»."),
        SyncServerException { Code: "vpn_disabled" } => Fail(VpnDashboardStatus.Disabled,
            "La VPN automatica non è attiva su questo server."),
        SyncServerException s => Fail(VpnDashboardStatus.Error, "Il server ha risposto con un errore: " + s.Message),
        _ => Fail(VpnDashboardStatus.Error, "Non riesco a leggere i PC di marshmelloVPN: " + ex.Message),
    };

    private static VpnDashboardView Fail(VpnDashboardStatus status, string message) => new(status, message, []);

    internal static string StripMask(string address)
    {
        var slash = address.IndexOf('/');
        return (slash < 0 ? address : address[..slash]).Trim();
    }

    public static string LastContactText(DateTimeOffset? last, DateTimeOffset now)
    {
        if (last is not { } t)
            return "mai";
        var age = now - t;
        if (age < TimeSpan.FromMinutes(1))
            return "adesso";
        if (age < TimeSpan.FromHours(1))
            return $"{(int)age.TotalMinutes} min fa";
        if (age < TimeSpan.FromHours(24))
            return $"{(int)age.TotalHours} h fa";
        return t.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
    }
}
