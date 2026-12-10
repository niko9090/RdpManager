using System.Text.RegularExpressions;

namespace RdpmSync;

public sealed record VpnDeviceRequest(string? Name, string? PublicKey);

public sealed record VpnRenameRequest(string? Name);

public sealed record VpnMoveRequest(string? FromUsername, string? FromSecret);

public sealed record VpnDeviceView(long Id, string Name, string Address, string Owner, bool FromHandshake, DateTimeOffset? LastContact,
    DateTimeOffset CreatedUtc, string DeviceId = "");

public sealed record VpnOverview(bool Enabled, string Network, string Endpoint, string Dns,
    IReadOnlyList<VpnDeviceView> Devices, string LanEndpoint = "");

/// <summary>
/// Dispositivi VPN dell'account: un utente autenticato registra un suo PC (nome + chiave pubblica generata sul PC, la
/// privata non arriva mai qui) e riceve i dati per il profilo WireGuard. Il server assegna il primo 10.66.0.N libero,
/// salva il peer, lo scrive in wg0.conf e lo applica al tunnel in esecuzione.
/// </summary>
public sealed partial class VpnEndpoints(SyncOptions options, Store store, IWireGuardPeers? wg, string serverPublicKey, ILogger log,
    TimeProvider? time = null)
{
    /// <summary>Un PC è «collegato» se l'ultimo contatto è più recente di così (stessa regola della pagina web /vpn).</summary>
    public static readonly TimeSpan ConnectedWindow = TimeSpan.FromMinutes(3);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public const string Network = "10.66.0.0/24";
    public const int Keepalive = 25;

    private readonly SemaphoreSlim _gate = new(1, 1);

    public bool Enabled => wg is not null && serverPublicKey.Length > 0;

    public static bool ValidName(string? n) => n is { Length: >= 1 and <= 64 } && NameRegex().IsMatch(n);

    public static bool ValidKey(string? k)
    {
        if (k is not { Length: 44 } || !KeyRegex().IsMatch(k))
            return false;
        try { return Convert.FromBase64String(k).Length == 32; }
        catch (FormatException) { return false; }
    }

    /// <summary>Primo 10.66.0.N libero da .2 a .254 (il .1 è il server); null se la rete è piena.</summary>
    public static string? NextFree(IEnumerable<string> used)
    {
        var taken = used.ToHashSet();
        for (int n = 2; n <= 254; n++)
            if (!taken.Contains($"10.66.0.{n}"))
                return $"10.66.0.{n}";
        return null;
    }

    private object Profile(VpnDevice d) => new
    {
        name = d.Name,
        address = d.Address + "/32",
        serverPublicKey,
        endpoint = options.VpnEndpoint,
        lanEndpoint = options.VpnLanEndpoint,
        allowedIPs = Network,
        dns = options.VpnDns,
        persistentKeepalive = Keepalive,
    };

    private IReadOnlyCollection<WgPeer> Desired() =>
        store.ListDevices().Select(d => new WgPeer(d.PublicKey, d.Address + "/32", $"{d.AccountId}-{d.Name}")).ToList();

    /// <summary>Riporta wg0.conf e il tunnel allo stato del database (all'avvio: peer di account eliminati spariscono).</summary>
    public async Task ReconcileAsync()
    {
        if (!Enabled)
            return;
        await _gate.WaitAsync();
        try { await wg!.ApplyAsync(Desired()); }
        finally { _gate.Release(); }
    }

    public void Map(WebApplication app, Func<HttpContext, TokenInfo?> authenticate, Func<HttpContext, IResult> unauthorized,
        Func<HttpContext, string, string, (Account? Account, IResult? Error)> checkCredentials)
    {
        IResult? Gate(HttpContext ctx, out TokenInfo t)
        {
            t = null!;
            if (authenticate(ctx) is not { } info)
                return unauthorized(ctx);
            t = info;
            if (!Enabled)
                return SyncApp.Err(503, "vpn_disabled", "La marshmelloVPN automatica non è attiva su questo server.");
            return null;
        }

        MapFiles(app, (HttpContext ctx, out TokenInfo t) => Gate(ctx, out t));

        app.MapGet("/v1/vpn/devices", (HttpContext ctx) =>
            Gate(ctx, out var t) ?? Results.Json(store.ListDevices(t.AccountId).Select(d => new
            {
                name = d.Name, address = d.Address + "/32", publicKey = d.PublicKey, createdUtc = d.CreatedUtc,
            })));

        // Plancia per l'app: gli stessi dati della pagina web /vpn (tutti i PC della VPN), con il token del client.
        app.MapGet("/v1/vpn/overview", async (HttpContext ctx) =>
        {
            if (Gate(ctx, out _) is { } denied)
                return denied;
            var ov = await OverviewAsync();
            var now = _time.GetUtcNow();
            return Results.Json(new
            {
                network = ov.Network,
                // l'indirizzo del server nella sua rete ADESSO: i client già registrati lo rileggono da qui e seguono
                // il server quando cambia macchina (nel profilo l'hanno salvato una volta sola, alla registrazione)
                lanEndpoint = ov.LanEndpoint,
                devices = ov.Devices.Select(d => new
                {
                    name = d.Name,
                    address = d.Address,
                    connected = d.LastContact is { } lc && now - lc <= ConnectedWindow,
                    lastContact = d.LastContact,
                    deviceId = d.DeviceId,
                    owner = d.Owner,
                }),
            });
        });

        app.MapPost("/v1/vpn/devices", async (HttpContext ctx, VpnDeviceRequest? body) =>
        {
            if (Gate(ctx, out var t) is { } denied)
                return denied;
            var name = body?.Name?.Trim();
            if (!ValidName(name))
                return SyncApp.Err(400, "invalid_name", "Nome del PC: da 1 a 64 caratteri tra lettere, cifre, spazio e . _ -");
            var key = body?.PublicKey?.Trim();
            if (!ValidKey(key))
                return SyncApp.Err(400, "invalid_public_key", "Chiave pubblica WireGuard non valida (base64 di 32 byte).");

            await _gate.WaitAsync();
            try
            {
                // Stessa chiave già registrata: se è di questo account è lo stesso PC (idempotente), altrimenti è di altri.
                if (store.FindDeviceByKey(key!) is { } byKey)
                {
                    if (byKey.AccountId != t.AccountId)
                        return SyncApp.Err(409, "key_in_use", "Questa chiave pubblica è già registrata.");
                    store.TouchDevice(byKey.Id);
                    return Results.Json(Profile(byKey));
                }

                if (store.FindDevice(t.AccountId, name!) is { } existing)
                {
                    // Stesso nome, chiave nuova (PC reinstallato): stesso indirizzo, chiave sostituita.
                    var old = existing;
                    store.ReplaceDeviceKey(existing.Id, key!);
                    try { await wg!.ApplyAsync(Desired()); }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                    {
                        store.ReplaceDeviceKey(existing.Id, old.PublicKey);
                        log.LogError(ex, "VPN: chiave non sostituita per {User}/{Name}", t.Username, name);
                        return SyncApp.Err(503, "vpn_unavailable", "Il server WireGuard non risponde: riprova fra poco.");
                    }
                    store.TouchDevice(existing.Id);
                    log.LogInformation("VPN: chiave sostituita per {User}/{Name} ({Address})", t.Username, name, existing.Address);
                    return Results.Json(Profile(existing with { PublicKey = key! }));
                }

                if (store.ListDevices(t.AccountId).Count >= options.MaxDevicesPerAccount)
                    return SyncApp.Err(409, "too_many_devices", $"Hai già {options.MaxDevicesPerAccount} PC in marshmelloVPN: togline uno.");

                IEnumerable<string> used;
                try { used = store.ListDevices().Select(d => d.Address).Concat(wg!.ReservedAddresses()).ToList(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log.LogError(ex, "VPN: wg0.conf non leggibile per {User}/{Name}", t.Username, name);
                    return SyncApp.Err(503, "vpn_unavailable", "Il server WireGuard non risponde: riprova fra poco.");
                }
                if (NextFree(used) is not { } ip)
                    return SyncApp.Err(409, "network_full", "La rete marshmelloVPN è piena.");

                store.InsertDevice(t.AccountId, name!, key!, ip);
                var created = store.FindDevice(t.AccountId, name!)!;
                store.TouchDevice(created.Id);
                try { await wg.ApplyAsync(Desired()); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    store.DeleteDevice(created.Id);
                    log.LogError(ex, "VPN: peer non applicato per {User}/{Name}", t.Username, name);
                    try { await wg.ApplyAsync(Desired()); } catch (Exception) { /* verrà riallineato all'avvio */ }
                    return SyncApp.Err(503, "vpn_unavailable", "Il server WireGuard non risponde: riprova fra poco.");
                }
                log.LogInformation("VPN: aggiunto {User}/{Name} con {Address}", t.Username, name, ip);
                return Results.Json(Profile(created), statusCode: 201);
            }
            finally
            {
                _gate.Release();
            }
        });

        app.MapDelete("/v1/vpn/devices/{name}", async (HttpContext ctx, string name) =>
        {
            if (Gate(ctx, out var t) is { } denied)
                return denied;
            await _gate.WaitAsync();
            try
            {
                // Si cerca solo tra i dispositivi di chi chiama: quelli degli altri sono «inesistenti».
                if (store.FindDevice(t.AccountId, name) is not { } d)
                    return SyncApp.Err(404, "not_found", "Nessun PC con questo nome nel tuo account.");
                store.DeleteDevice(d.Id);
                try { await wg!.ApplyAsync(Desired()); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    log.LogError(ex, "VPN: peer {User}/{Name} tolto dal database ma non dal tunnel", t.Username, name);
                }
                log.LogInformation("VPN: tolto {User}/{Name}", t.Username, name);
                return Results.NoContent();
            }
            finally
            {
                _gate.Release();
            }
        });

        // Rinomina un PC dell'account: chiave e indirizzo restano, cambiano il nome nell'elenco, i file in attesa
        // destinati a lui e l'etichetta «# PC: …» in wg0.conf.
        app.MapPost("/v1/vpn/devices/{name}/rename", async (HttpContext ctx, string name, VpnRenameRequest? body) =>
        {
            if (Gate(ctx, out var t) is { } denied)
                return denied;
            var newName = body?.Name?.Trim();
            if (!ValidName(newName))
                return SyncApp.Err(400, "invalid_name", "Nome del PC: da 1 a 64 caratteri tra lettere, cifre, spazio e . _ -");

            await _gate.WaitAsync();
            try
            {
                // Si cerca solo tra i dispositivi di chi chiama: quelli degli altri sono «inesistenti».
                if (store.FindDevice(t.AccountId, name) is not { } d)
                    return SyncApp.Err(404, "not_found", "Nessun PC con questo nome nel tuo account.");
                // Il confronto non distingue maiuscole (colonna NOCASE): lo stesso PC può cambiarle, un altro no.
                if (store.FindDevice(t.AccountId, newName!) is { } other && other.Id != d.Id)
                    return SyncApp.Err(409, "name_taken", "C'è già un PC con questo nome nel tuo account.");
                if (d.Name == newName)
                    return Results.Json(new { name = d.Name, address = d.Address + "/32" });

                store.RenameDevice(d.Id, newName!);
                // L'etichetta in wg0.conf è solo un commento: se non si riscrive ora, il rinomina vale lo stesso
                // (si riallinea alla prossima modifica o all'avvio). Chiave e indirizzo non cambiano: nessun riavvio del tunnel.
                try { await wg!.ApplyAsync(Desired()); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    log.LogError(ex, "VPN: {User}/{Name} rinominato nel database ma non in wg0.conf", t.Username, newName);
                }
                log.LogInformation("VPN: rinominato {User}/{Vecchio} → {Nuovo}", t.Username, d.Name, newName);
                return Results.Json(new { name = newName, address = d.Address + "/32" });
            }
            finally
            {
                _gate.Release();
            }
        });

        // Sposta un PC da un altro account (di cui si danno le credenziali) a quello di chi chiama: chiave e indirizzo
        // restano, quindi il tunnel WireGuard non cambia. Serve al cambio utente di marshmelloVPN.
        app.MapPost("/v1/vpn/devices/{name}/sposta", async (HttpContext ctx, string name, VpnMoveRequest? body) =>
        {
            if (Gate(ctx, out var t) is { } denied)
                return denied;
            if (body?.FromUsername is not { Length: > 0 } fromUser || body.FromSecret is not { Length: >= 16 and <= 256 } fromSecret)
                return SyncApp.Err(400, "invalid_request", "Servono fromUsername e fromSecret (segreto derivato dal cliente).");
            if (ClientKeys.NormalizeUser(fromUser) == ClientKeys.NormalizeUser(t.Username))
                return SyncApp.Err(400, "same_account", "Il PC è già in questo account.");
            var (from, error) = checkCredentials(ctx, fromUser, fromSecret);
            if (error is not null)
                return error;

            await _gate.WaitAsync();
            try
            {
                if (store.FindDevice(from!.Id, name) is not { } d)
                    return SyncApp.Err(404, "not_found", "Nessun PC con questo nome nell'altro account.");
                if (store.FindDevice(t.AccountId, d.Name) is not null)
                    return SyncApp.Err(409, "name_taken", "C'è già un PC con questo nome nel tuo account.");
                if (!store.MoveDevice(d.Id, t.AccountId))
                    return SyncApp.Err(409, "name_taken", "C'è già un PC con questo nome nel tuo account.");
                // L'etichetta «# PC: …» in wg0.conf porta l'id dell'account: si riallinea (chiave e indirizzo non cambiano).
                try { await wg!.ApplyAsync(Desired()); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    log.LogError(ex, "VPN: {Name} spostato nel database ma non in wg0.conf", d.Name);
                }
                log.LogInformation("Dispositivo spostato: {Name} da {From} a {To} da {Ip}", d.Name, from.Username, t.Username,
                    SyncApp.ClientIp(ctx.Connection.RemoteIpAddress, ctx.Request.Headers["X-Forwarded-For"].ToString()));
                return Results.Json(new { name = d.Name, address = d.Address + "/32" });
            }
            finally
            {
                _gate.Release();
            }
        });
    }

    /// <summary>Dati per la plancia web: nessuna chiave privata esiste qui; la pubblica non viene esposta.</summary>
    public async Task<VpnOverview> OverviewAsync()
    {
        var handshakes = wg is null ? new Dictionary<string, DateTimeOffset>() : await wg.HandshakesAsync();
        var devices = store.ListDevicesWithOwner().Select(x =>
        {
            DateTimeOffset? hs = handshakes.TryGetValue(x.Device.PublicKey, out var h) ? h : null;
            var last = hs ?? x.Device.LastSeenUtc;
            return new VpnDeviceView(x.Device.Id, x.Device.Name, x.Device.Address, x.Owner, hs is not null, last, x.Device.CreatedUtc,
                $"dev-{x.Device.Id}");
        }).ToList();

        // Peer messi a mano in wg0.conf: non hanno account né registrazione, ma sono PC della rete e hanno un handshake.
        IReadOnlyList<WgManualPeer> manual = [];
        try { manual = wg?.ManualPeers() ?? []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "VPN: wg0.conf non leggibile, i peer a mano non compaiono nell'elenco");
        }
        var known = devices.Select(d => d.Address).ToHashSet();
        foreach (var m in manual.Where(m => known.Add(m.Address)))
        {
            DateTimeOffset? hs = handshakes.TryGetValue(m.PublicKey, out var h) ? h : null;
            var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(m.PublicKey)))[..16].ToLowerInvariant();
            devices.Add(new VpnDeviceView(0, m.Name, m.Address, "", hs is not null, hs, default, $"wg-{id}"));
        }
        return new VpnOverview(Enabled, Network, options.VpnEndpoint, options.VpnDns, devices, options.VpnLanEndpoint);
    }

    /// <summary>Revoca un dispositivo qualunque (azione da amministratore). False se non esiste.</summary>
    public async Task<bool> RevokeAsync(long deviceId, string by)
    {
        if (!Enabled)
            return false;
        await _gate.WaitAsync();
        try
        {
            if (store.GetDevice(deviceId) is not { } d)
                return false;
            store.DeleteDevice(d.Id);
            try { await wg!.ApplyAsync(Desired()); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                log.LogError(ex, "VPN: peer {Name} tolto dal database ma non dal tunnel", d.Name);
            }
            log.LogInformation("VPN: dispositivo {Name} ({Address}) revocato da {Admin}", d.Name, d.Address, by);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Toglie i peer di un account in via di eliminazione (prima che il database li cancelli a cascata).</summary>
    public async Task ForgetAccountAsync(string username)
    {
        if (!Enabled || store.FindAccount(username) is not { } a)
            return;
        await _gate.WaitAsync();
        try
        {
            foreach (var d in store.ListDevices(a.Id))
                store.DeleteDevice(d.Id);
            try { await wg!.ApplyAsync(Desired()); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                log.LogError(ex, "VPN: peer di {User} non tolti dal tunnel", username);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9._ -]+$")]
    private static partial Regex NameRegex();

    [GeneratedRegex(@"^[A-Za-z0-9+/]{43}=$")]
    private static partial Regex KeyRegex();
}
