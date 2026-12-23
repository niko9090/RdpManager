using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace RdpmSync;

/// <param name="Address">Facoltativo: l'indirizzo che il PC aveva («10.66.0.N» o «10.66.0.N/32»). Vale solo per una riga nuova,
/// se è libero; altrimenti si prende il primo libero.</param>
public sealed record VpnDeviceRequest(string? Name, string? PublicKey, string? Address = null);

public sealed record VpnRenameRequest(string? Name);

public sealed record VpnMoveRequest(string? FromUsername, string? FromSecret);

/// <param name="ExpiresUtc">Quando il PC si toglie dalla rete se non si collega prima; null se non scade (IP fisso, scadenza
/// spenta o peer messo a mano).</param>
public sealed record VpnDeviceView(long Id, string Name, string Address, string Owner, bool FromHandshake, DateTimeOffset? LastContact,
    DateTimeOffset CreatedUtc, string DeviceId = "", long AccountId = 0, bool FixedIp = false, DateTimeOffset? ExpiresUtc = null);

/// <summary>Un giro di manutenzione: handshake letti o no, ultimi contatti aggiornati, PC tolti per inattività.</summary>
public sealed record VpnMaintenanceResult(bool HandshakesRead, int Saved, int Removed);

public enum VpnEditOutcome
{
    Saved, SavedNewAddress, Deleted, NotFound, Forbidden, InvalidName, NameTaken, InvalidAddress, AddressTaken, AddressReserved,
    AccountNotFound, AccountForbidden, WireGuardDown, Disabled,
    /// <summary>L'indirizzo l'ha liberato da poco un altro account (<see cref="VpnEndpoints.AddressCooldown"/>).</summary>
    AddressCooling,
}

/// <summary>Esito di una modifica o eliminazione dalla plancia. <paramref name="Account"/>: l'account di arrivo (per «nome già usato»).</summary>
public sealed record VpnEditResult(VpnEditOutcome Outcome, string Account = "", string Address = "");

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

    private static readonly System.Net.IPNetwork VpnNetwork = System.Net.IPNetwork.Parse(Network);

    /// <summary>
    /// Vero se <paramref name="remote"/> (l'indirizzo della connessione TCP) è l'indirizzo di un PC della VPN, da 10.66.0.2
    /// a 10.66.0.254 come <see cref="NormalizeAddress"/>: rdpm-sync sta nella rete del contenitore wireguard, quindi un PC che
    /// arriva da 10.66.0.1:8787 ha il suo 10.66.0.N vero; chi passa da Caddy arriva da 127.0.0.1 o dalla rete di Docker.
    /// 10.66.0.1 è il server stesso: una connessione da lì non è di un PC. Un IPv4 scritto come IPv6 (::ffff:a.b.c.d) vale
    /// come IPv4. Mai X-Forwarded-For: lo scrive chiunque.
    /// </summary>
    public static bool FromVpn(IPAddress? remote)
    {
        if (remote is null)
            return false;
        if (remote.IsIPv4MappedToIPv6)
            remote = remote.MapToIPv4();
        return VpnNetwork.Contains(remote) && NormalizeAddress(remote.ToString()) is not null;
    }

    /// <summary>La richiesta passa dalla VPN (vedi <see cref="FromVpn(IPAddress?)"/>).</summary>
    public bool FromVpn(HttpContext ctx) => FromVpn(options.ConnectionAddress(ctx));

    /// <summary>Il messaggio di <c>GET /v1/vpn/hosts</c> da fuori (<c>403 vpn_required</c>).</summary>
    public const string HostsOnlyFromVpn = "I nomi dei PC si leggono solo dalla VPN.";

    /// <summary>
    /// I PC per il file hosts del PC con l'indirizzo <paramref name="remote"/> (10.66.0.N, anche scritto come IPv6): i PC
    /// gestiti del suo stesso account, lui compreso, in ordine di nome. Vuoto se l'indirizzo non è di un PC gestito (un peer
    /// messo a mano, un indirizzo libero o fuori dalla VPN). Mai i PC degli altri account né i peer messi a mano.
    /// </summary>
    public IReadOnlyList<(string Name, string Address)> HostsFor(IPAddress? remote)
    {
        if (remote is null)
            return [];
        if (remote.IsIPv4MappedToIPv6)
            remote = remote.MapToIPv4();
        if (NormalizeAddress(remote.ToString()) is not { } address)
            return [];
        var devices = store.ListDevices();
        if (devices.FirstOrDefault(d => d.Id != 0 && d.Address == address) is not { } me)
            return [];
        return devices.Where(d => d.Id != 0 && d.AccountId == me.AccountId)
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d => (d.Name, d.Address))
            .ToList();
    }

    /// <summary>Soglia massima dei giorni senza contatto (dieci anni).</summary>
    public const int MaxExpiryDays = 3650;
    /// <summary>Nome dell'impostazione salvata dalla plancia (vale più di RDPM_SYNC_VPN_EXPIRY_DAYS).</summary>
    public const string ExpiryDaysSetting = "vpn_expiry_days";
    /// <summary>Il primo giro di manutenzione parte 1 minuto dopo l'avvio, poi uno ogni 5 minuti.</summary>
    public static readonly TimeSpan MaintenanceFirstDelay = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaintenanceInterval = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _handshakesUnreadable;

    public bool Enabled => wg is not null && serverPublicKey.Length > 0;

    public static bool ValidName(string? n) => n is { Length: >= 1 and <= MaxNameLength } && NameRegex().IsMatch(n);

    private const int MaxNameLength = 64;

    /// <summary>Il primo nome libero nell'account fra «nome-2», «nome-3»…, accorciando il nome per stare nei 64 caratteri.</summary>
    private string FreeName(long accountId, string name)
    {
        for (int n = 2; ; n++)
        {
            var suffix = "-" + n.ToString(CultureInfo.InvariantCulture);
            var candidate = name[..Math.Min(name.Length, MaxNameLength - suffix.Length)].TrimEnd() + suffix;
            if (store.FindDevice(accountId, candidate) is null)
                return candidate;
        }
    }

    public static bool ValidKey(string? k)
    {
        if (k is not { Length: 44 } || !KeyRegex().IsMatch(k))
            return false;
        try { return Convert.FromBase64String(k).Length == 32; }
        catch (FormatException) { return false; }
    }

    /// <summary>«10.66.0.N» o «10.66.0.N/32» con N da 2 a 254 diventa «10.66.0.N»; qualunque altra cosa null.</summary>
    public static string? NormalizeAddress(string? text)
    {
        var m = AddressRegex().Match(text?.Trim() ?? "");
        return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 2 and <= 254
            ? $"10.66.0.{n}"
            : null;
    }

    /// <summary>Giorni impostati dalla plancia; null se vale la variabile d'ambiente.</summary>
    public int? ExpiryDaysFromWeb =>
        store.GetSetting(ExpiryDaysSetting) is { } s && int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var d)
        && d <= MaxExpiryDays ? d : null;

    /// <summary>Giorni senza contatto dopo cui un PC senza IP fisso si toglie (0 = mai): quelli della plancia, altrimenti la variabile.</summary>
    public int ExpiryDays => ExpiryDaysFromWeb ?? options.VpnExpiryDays;

    /// <summary>Salva i giorni dalla plancia; null torna al valore della variabile d'ambiente.</summary>
    public void SetExpiryDays(int? days)
    {
        if (days is < 0 or > MaxExpiryDays)
            throw new ArgumentOutOfRangeException(nameof(days));
        store.SetSetting(ExpiryDaysSetting, days?.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Quando il PC si toglie se non si collega prima: ultimo contatto (salvato o handshake di adesso, il più recente; senza,
    /// la registrazione) più i giorni. Null se il PC ha l'IP fisso o la scadenza è spenta.
    /// </summary>
    public static DateTimeOffset? ExpiresAt(VpnDevice d, DateTimeOffset? handshake, int days)
    {
        if (d.FixedIp || days <= 0)
            return null;
        var last = d.LastSeenUtc ?? d.CreatedUtc;
        if (handshake is { } h && h > last)
            last = h;
        return last + TimeSpan.FromDays(days);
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

    /// <summary>I peer gestiti come sono nel database, senza quelli in <paramref name="without"/> (che si stanno togliendo).</summary>
    private IReadOnlyCollection<WgPeer> Desired(IReadOnlySet<long>? without = null) =>
        store.ListDevices().Where(d => without is null || !without.Contains(d.Id))
            .Select(d => new WgPeer(d.PublicKey, d.Address + "/32", $"{d.AccountId}-{d.Name}")).ToList();

    /// <summary>
    /// Porta WireGuard ai peer del database (senza <paramref name="without"/>, che si stanno togliendo) e riscrive le regole
    /// della separazione fra account per gli stessi PC. Se WireGuard non risponde, le regole si scrivono per tutti i PC del
    /// database, che restano.
    /// </summary>
    private async Task ApplyPeersAsync(IReadOnlySet<long>? without = null)
    {
        TrackFreedAddresses(without);
        try
        {
            await wg!.ApplyAsync(Desired(without));
        }
        catch
        {
            WriteIsolation(null);
            throw;
        }
        WriteIsolation(without);
    }

    /// <summary>
    /// Un indirizzo liberato da un account (PC eliminato, tolto per inattività, cambio d'indirizzo) non va a un altro account
    /// prima di così: il contenitore wireguard applica le regole nuove qualche secondo dopo (un minuto dopo un errore), e
    /// fino ad allora all'indirizzo valgono i permessi dell'account di prima. Lo stesso account lo riprende subito.
    /// </summary>
    public static readonly TimeSpan AddressCooldown = TimeSpan.FromMinutes(2);

    /// <summary>Gli indirizzi dei PC all'ultimo allineamento, con il loro account; null prima del primo.</summary>
    private Dictionary<string, long>? _owners;
    /// <summary>Gli indirizzi liberati da poco: l'account che li aveva e fino a quando non vanno ad altri.</summary>
    private readonly Dictionary<string, (long Account, DateTimeOffset Until)> _cooling = new(StringComparer.Ordinal);

    /// <summary>
    /// Confronta gli indirizzi di adesso (senza <paramref name="without"/>, che si stanno togliendo) con quelli dell'ultimo
    /// allineamento: quelli spariti cominciano la loro attesa (<see cref="AddressCooldown"/>). Si chiama col cancello tenuto.
    /// </summary>
    private void TrackFreedAddresses(IReadOnlySet<long>? without)
    {
        var now = _time.GetUtcNow();
        var current = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var d in store.ListDevices().Where(d => without is null || !without.Contains(d.Id)))
            current[d.Address] = d.AccountId;
        if (_owners is not null)
            foreach (var (address, account) in _owners)
                if (!current.ContainsKey(address))
                    _cooling[address] = (account, now + AddressCooldown);
        foreach (var address in _cooling.Keys.Where(a => current.ContainsKey(a) || _cooling[a].Until <= now).ToList())
            _cooling.Remove(address);
        _owners = current;
    }

    /// <summary>Gli indirizzi liberati da poco da un account diverso da <paramref name="account"/>: per lui sono occupati.</summary>
    private IEnumerable<string> CoolingFor(long account)
    {
        var now = _time.GetUtcNow();
        return _cooling.Where(c => c.Value.Account != account && c.Value.Until > now).Select(c => c.Key).ToList();
    }

    private readonly VpnIsolationFiles? _isolation =
        wg is not null && options.VpnRunDir.Length > 0 ? new VpnIsolationFiles(options.VpnRunDir) : null;
    private string _lastIsolation = "";
    private int _lastHomeNetworks = -1;
    /// <summary>Le reti scartate perché contengono la rete della VPN, separate da virgola; vuota se nessuna.</summary>
    private string _lastOverlaps = "";
    /// <summary>Quando rdpm-sync ha scritto regole diverse dalle precedenti.</summary>
    private DateTimeOffset _lastWriteUtc = DateTimeOffset.MinValue;

    /// <summary>
    /// Quanto il contenitore wireguard ha per applicare le regole appena scritte (il suo ciclo gira ogni 5 secondi): prima,
    /// «non l'ultima versione» non è un problema da segnalare.
    /// </summary>
    public static readonly TimeSpan IsolationGrace = TimeSpan.FromMinutes(1);

    /// <summary>Scrive le regole della separazione fra account (<see cref="VpnIsolation"/>) nella cartella condivisa.</summary>
    private void WriteIsolation(IReadOnlySet<long>? without)
    {
        if (_isolation is null)
            return;
        try
        {
            var devices = store.ListDevices().Where(d => without is null || !without.Contains(d.Id))
                .Select(d => new VpnIsolationDevice(d.AccountId, d.Address)).ToList();
            var homeCandidates = HomeNetworkCandidates();
            var serverCandidates = VpnIsolation.ServerNetworkCandidates(options.VpnServerInterfaces(), options.VpnInterface);
            var homeNetworks = VpnIsolation.Normalize(homeCandidates);
            // Le reti delle schede di rdpm-sync (rete dei contenitori) si fermano come la rete di casa, sempre.
            var networks = VpnIsolation.Normalize(homeNetworks.Concat(serverCandidates));
            var overlaps = string.Join(", ", VpnIsolation.VpnOverlaps(homeCandidates.Concat(serverCandidates)));
            var rules = VpnIsolation.Build(devices, store.HomeLanAccountIds(), networks, wg!.ManualPeers().Select(p => p.Address),
                options.VpnInterface, options.VpnIsolation,
                options.VpnDns.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            var fingerprint = _isolation.Write(rules);
            if (overlaps.Length > 0 && overlaps != _lastOverlaps)
                log.LogWarning("VPN: la rete {Networks} contiene la rete della VPN ({Vpn}): non si può usare per la separazione, e " +
                               "resta aperta a tutti gli account. Scrivi in RDPM_VPN_HOME_NET le sottoreti vere, senza la rete della VPN",
                    overlaps, Network);
            _lastOverlaps = overlaps;
            if (homeNetworks.Count == 0 && overlaps.Length == 0 && _lastHomeNetworks != 0)
                log.LogWarning("VPN: rete di casa sconosciuta (né RDPM_VPN_HOME_NET né MASQUERADE verso la LAN in wg0.conf): " +
                               "la separazione non ha regole per la LAN");
            _lastHomeNetworks = homeNetworks.Count;
            if (fingerprint != _lastIsolation)
            {
                log.LogInformation("VPN: regole della separazione fra account scritte ({Count} PC, impronta {Fingerprint})",
                    devices.Count, fingerprint[..12]);
                _lastWriteUtc = _time.GetUtcNow();
            }
            _lastIsolation = fingerprint;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            log.LogError(ex, "VPN: regole della separazione fra account non scritte in {Dir}", _isolation.Directory);
        }
    }

    /// <summary>
    /// Le reti di casa come sono scritte: quelle di RDPM_VPN_HOME_NET, altrimenti quelle del MASQUERADE verso la LAN in
    /// wg0.conf.
    /// </summary>
    private IReadOnlyList<string> HomeNetworkCandidates() =>
        options.VpnHomeNetworks.Length > 0 ? VpnIsolation.SplitNetworks(options.VpnHomeNetworks)
        : options.VpnConfigPath.Length > 0 ? VpnIsolation.HomeNetworkCandidatesFromConf(File.ReadAllText(options.VpnConfigPath))
        : [];

    /// <summary>Riscrive le regole della separazione (dopo un cambio del permesso «rete di casa»).</summary>
    public async Task RefreshIsolationAsync()
    {
        if (!Enabled)
            return;
        await _gate.WaitAsync();
        try { WriteIsolation(null); }
        finally { _gate.Release(); }
    }

    /// <summary>Come sta la separazione fra account, per /health: applicata dal contenitore wireguard e aggiornata?</summary>
    public VpnIsolationStatus IsolationStatus()
    {
        if (!Enabled)
            return new(false, false, null, VpnIsolationFiles.NotApplied + ": la VPN automatica è spenta su questo server");
        if (_isolation is null)
            return new(false, false, null, VpnIsolationFiles.NotApplied + ": manca la cartella condivisa col contenitore wireguard (RDPM_VPN_RUN_DIR)");
        var status = _isolation.Status();
        if (!options.VpnIsolation)
            return status with { Text = "separazione spenta (RDPM_VPN_ISOLATION=0): i PC di account diversi si vedono come prima della 1.6" };
        var note = _lastOverlaps.Length > 0
            ? $" (la rete {_lastOverlaps} contiene la rete della VPN: scrivi in RDPM_VPN_HOME_NET le sottoreti vere)"
            : _lastHomeNetworks == 0 ? " (rete di casa sconosciuta: imposta RDPM_VPN_HOME_NET)" : "";
        return status.Applied && note.Length > 0 ? status with { Text = status.Text + note } : status;
    }

    /// <summary>
    /// Il problema della separazione da segnalare (registro a ogni giro di manutenzione, riga rossa per gli amministratori),
    /// o null se va bene: non applicata, non l'ultima versione da più di <see cref="IsolationGrace"/>, o una rete che contiene
    /// quella della VPN. Con la VPN automatica spenta, o la separazione spenta di proposito (RDPM_VPN_ISOLATION=0), null.
    /// </summary>
    public string? IsolationProblem()
    {
        if (!Enabled || !options.VpnIsolation)
            return null;
        var status = IsolationStatus();
        var stale = status.Applied && !status.Current && _time.GetUtcNow() - _lastWriteUtc >= IsolationGrace;
        return !status.Applied || stale || _lastOverlaps.Length > 0 ? status.Text : null;
    }

    /// <summary>Riporta wg0.conf e il tunnel allo stato del database (all'avvio: peer di account eliminati spariscono).</summary>
    public async Task ReconcileAsync()
    {
        if (!Enabled)
            return;
        await _gate.WaitAsync();
        try { await ApplyPeersAsync(); }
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

        // Plancia per l'app, con il token del client. Dalla 1.6 l'elenco solo a chi arriva dalla VPN: da fuori «devices» è
        // vuoto e «vpnRequired» vero. Rete e indirizzo di casa restano per tutti, perché i client li leggono anche col tunnel
        // giù. Sempre dalla 1.6 ogni account vede solo i suoi PC, anche un amministratore (tutti li vede solo nella plancia
        // web, per gestirli); i peer messi a mano in wg0.conf non sono di nessun account e non compaiono.
        app.MapGet("/v1/vpn/overview", async (HttpContext ctx) =>
        {
            if (Gate(ctx, out var t) is { } denied)
                return denied;
            if (!FromVpn(ctx))
                return Results.Json(new
                {
                    network = Network,
                    lanEndpoint = options.VpnLanEndpoint,
                    vpnRequired = true,
                    devices = Array.Empty<object>(),
                });
            var ov = await OverviewAsync();
            var now = _time.GetUtcNow();
            return Results.Json(new
            {
                network = ov.Network,
                // l'indirizzo del server nella sua rete ADESSO: i client già registrati lo rileggono da qui e seguono
                // il server quando cambia macchina (nel profilo l'hanno salvato una volta sola, alla registrazione)
                lanEndpoint = ov.LanEndpoint,
                vpnRequired = false,
                devices = ov.Devices.Where(d => d.Id != 0 && d.AccountId == t.AccountId).Select(d => new
                {
                    name = d.Name,
                    address = d.Address,
                    connected = d.LastContact is { } lc && now - lc <= ConnectedWindow,
                    lastContact = d.LastContact,
                    deviceId = d.DeviceId,
                    owner = d.Owner,
                    fixedIp = d.FixedIp,
                    expiresUtc = d.ExpiresUtc,
                }),
            });
        });

        // Per marshmelloVPN (dalla 1.6): i nomi dei PC per il file hosts, che scrive il suo servizio (SYSTEM). Senza token:
        // chi chiede si riconosce dall'indirizzo vero della connessione nel tunnel (come per l'elenco: mai X-Forwarded-For, e
        // 10.66.0.1 non conta), che WireGuard lega alla chiave del PC. Riceve solo i PC del suo account, sé compreso. Da fuori
        // 403 vpn_required, con «vpnRequired» come l'elenco. Una sola lettura del database: nessun limite di tentativi.
        app.MapGet("/v1/vpn/hosts", (HttpContext ctx) =>
        {
            if (!FromVpn(ctx))
                return Results.Json(new
                {
                    error = "vpn_required",
                    message = HostsOnlyFromVpn,
                    currentEtag = (string?)null,
                    retryAfterSeconds = (int?)null,
                    vpnRequired = true,
                }, statusCode: StatusCodes.Status403Forbidden);
            if (!Enabled)
                return SyncApp.Err(503, "vpn_disabled", "La marshmelloVPN automatica non è attiva su questo server.");
            return Results.Json(new
            {
                hosts = HostsFor(options.ConnectionAddress(ctx)).Select(h => new { name = h.Name, address = h.Address }),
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

                // La chiave di un peer messo a mano in wg0.conf: registrarla la scriverebbe due volte, e il tunnel si rompe.
                bool manualKey;
                try { manualKey = wg!.ManualPeers().Any(m => m.PublicKey == key); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log.LogError(ex, "VPN: wg0.conf non leggibile per {User}/{Name}", t.Username, name);
                    return SyncApp.Err(503, "vpn_unavailable", "Il server WireGuard non risponde: riprova fra poco.");
                }
                if (manualKey)
                {
                    log.LogWarning("VPN: {User}/{Name} ha chiesto di registrare la chiave di un peer messo a mano: rifiutato", t.Username, name);
                    return SyncApp.Err(409, "key_in_use", "Questa chiave è di un PC messo a mano nel server.");
                }

                // Con «address» è una riconferma o un PC che torna: il nome non toglie mai la chiave a un altro PC (i due se
                // la ruberebbero a vicenda a ogni riconferma). Si crea una riga nuova col primo nome libero.
                var returning = !string.IsNullOrWhiteSpace(body?.Address);
                string? taken = null;
                if (returning && store.FindDevice(t.AccountId, name!) is not null)
                {
                    taken = name;
                    name = FreeName(t.AccountId, name!);
                }
                else if (store.FindDevice(t.AccountId, name!) is { } existing)
                {
                    // Stesso nome, chiave nuova, nessun indirizzo (PC reinstallato): stesso indirizzo, chiave sostituita.
                    var old = existing;
                    store.ReplaceDeviceKey(existing.Id, key!);
                    try { await ApplyPeersAsync(); }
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

                HashSet<string> used;
                try { used = store.ListDevices().Select(d => d.Address).Concat(wg!.ReservedAddresses()).ToHashSet(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log.LogError(ex, "VPN: wg0.conf non leggibile per {User}/{Name}", t.Username, name);
                    return SyncApp.Err(503, "vpn_unavailable", "Il server WireGuard non risponde: riprova fra poco.");
                }
                // Gli indirizzi liberati da poco da un altro account aspettano (AddressCooldown).
                used.UnionWith(CoolingFor(t.AccountId));
                // Un PC tolto per inattività che torna chiede l'indirizzo di prima: lo riprende se è ancora libero.
                var ip = NormalizeAddress(body?.Address) is { } wanted && !used.Contains(wanted) ? wanted : NextFree(used);
                if (ip is null)
                    return SyncApp.Err(409, "network_full", "La rete marshmelloVPN è piena.");

                store.InsertDevice(t.AccountId, name!, key!, ip);
                var created = store.FindDevice(t.AccountId, name!)!;
                store.TouchDevice(created.Id);
                try { await ApplyPeersAsync(); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    store.DeleteDevice(created.Id);
                    log.LogError(ex, "VPN: peer non applicato per {User}/{Name}", t.Username, name);
                    try { await ApplyPeersAsync(); } catch (Exception) { /* verrà riallineato all'avvio */ }
                    return SyncApp.Err(503, "vpn_unavailable", "Il server WireGuard non risponde: riprova fra poco.");
                }
                if (taken is not null)
                    log.LogInformation("VPN: aggiunto {User}/{Name} con {Address} ({Taken} è il nome di un altro PC)", t.Username, name, ip, taken);
                else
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
                try { await ApplyPeersAsync(); }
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
                try { await ApplyPeersAsync(); }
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
                try { await ApplyPeersAsync(); }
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
        var days = ExpiryDays;
        var devices = store.ListDevicesWithOwner().Select(x =>
        {
            DateTimeOffset? hs = handshakes.TryGetValue(x.Device.PublicKey, out var h) ? h : null;
            // l'ultimo contatto salvato può venire da un handshake di prima che il tunnel ripartisse: vale il più recente
            bool fromHandshake = hs is { } v && (x.Device.LastSeenUtc is not { } seen || v >= seen);
            var last = fromHandshake ? hs : x.Device.LastSeenUtc;
            return new VpnDeviceView(x.Device.Id, x.Device.Name, x.Device.Address, x.Owner, fromHandshake, last, x.Device.CreatedUtc,
                $"dev-{x.Device.Id}", x.Device.AccountId, x.Device.FixedIp, ExpiresAt(x.Device, hs, days));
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

    /// <summary>
    /// Modifica dalla plancia: nome, indirizzo, IP fisso e (solo amministratori) account. Chi non è amministratore tocca solo i
    /// PC del suo account. Dopo il salvataggio wg0.conf e il tunnel si riallineano; se WireGuard non risponde il database torna
    /// com'era.
    /// </summary>
    public async Task<VpnEditResult> EditDeviceAsync(long deviceId, TokenInfo by, bool admin, string? name, string? address, bool fixedIp,
        string? account)
    {
        if (!Enabled)
            return new(VpnEditOutcome.Disabled);
        name = name?.Trim();
        account = account?.Trim();
        await _gate.WaitAsync();
        try
        {
            if (store.GetDeviceWithOwner(deviceId) is not { } found)
                return new(VpnEditOutcome.NotFound);
            var (d, owner) = found;
            if (!admin && d.AccountId != by.AccountId)
                return new(VpnEditOutcome.Forbidden);
            if (!ValidName(name))
                return new(VpnEditOutcome.InvalidName);
            if (NormalizeAddress(address) is not { } ip)
                return new(VpnEditOutcome.InvalidAddress);

            long target = d.AccountId;
            string targetName = owner;
            if (!string.IsNullOrEmpty(account))
            {
                var to = Store.ValidUsername(account) ? store.FindAccount(account) : null;
                if (!admin && to?.Id != d.AccountId)
                    return new(VpnEditOutcome.AccountForbidden);
                if (to is null)
                    return new(VpnEditOutcome.AccountNotFound);
                (target, targetName) = (to.Id, to.Username);
            }
            // Il confronto non distingue maiuscole (colonna NOCASE): lo stesso PC può cambiarle, un altro PC no.
            if (store.FindDevice(target, name!) is { } other && other.Id != d.Id)
                return new(VpnEditOutcome.NameTaken, targetName);
            if (ip != d.Address)
            {
                if (store.ListDevices().Any(x => x.Address == ip))
                    return new(VpnEditOutcome.AddressTaken, Address: ip);
                if (CoolingFor(target).Contains(ip))
                    return new(VpnEditOutcome.AddressCooling, Address: ip);
                try
                {
                    if (wg!.ReservedAddresses().Contains(ip))
                        return new(VpnEditOutcome.AddressReserved, Address: ip);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log.LogError(ex, "VPN: wg0.conf non leggibile, modifica di {User}/{Name} non fatta", owner, d.Name);
                    return new(VpnEditOutcome.WireGuardDown);
                }
            }
            if (target == d.AccountId && name == d.Name && ip == d.Address && fixedIp == d.FixedIp)
                return new(VpnEditOutcome.Saved);

            if (!store.UpdateDevice(d.Id, target, name!, ip, fixedIp))
                return new(VpnEditOutcome.NotFound);
            // L'IP fisso non tocca wg0.conf; nome e account cambiano l'etichetta, l'indirizzo il peer.
            if (target != d.AccountId || name != d.Name || ip != d.Address)
            {
                try { await ApplyPeersAsync(); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                    store.UpdateDevice(d.Id, d.AccountId, d.Name, d.Address, d.FixedIp);
                    log.LogError(ex, "VPN: modifica di {User}/{Name} annullata, WireGuard non risponde", owner, d.Name);
                    try { await ApplyPeersAsync(); } catch (Exception) { /* verrà riallineato all'avvio */ }
                    return new(VpnEditOutcome.WireGuardDown);
                }
            }
            log.LogInformation("VPN: PC {User}/{Name} ({Address}) modificato da {By}: ora {NewUser}/{NewName} ({NewAddress}), IP fisso {Fixed}",
                owner, d.Name, d.Address, by.Username, targetName, name, ip, fixedIp ? "sì" : "no");
            return new(ip != d.Address ? VpnEditOutcome.SavedNewAddress : VpnEditOutcome.Saved);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Elimina un PC dalla plancia (anche la vecchia «revoca»): l'amministratore ogni PC, gli altri solo i propri. Prima si
    /// toglie da WireGuard, poi dal database: se WireGuard non risponde non cambia niente.
    /// </summary>
    public async Task<VpnEditResult> DeleteDeviceAsync(long deviceId, TokenInfo by, bool admin)
    {
        if (!Enabled)
            return new(VpnEditOutcome.Disabled);
        await _gate.WaitAsync();
        try
        {
            if (store.GetDeviceWithOwner(deviceId) is not { } found)
                return new(VpnEditOutcome.NotFound);
            var (d, owner) = found;
            if (!admin && d.AccountId != by.AccountId)
                return new(VpnEditOutcome.Forbidden);
            try { await ApplyPeersAsync(new HashSet<long> { d.Id }); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                log.LogError(ex, "VPN: {User}/{Name} non eliminato, WireGuard non risponde", owner, d.Name);
                try { await ApplyPeersAsync(); } catch (Exception) { /* verrà riallineato all'avvio */ }
                return new(VpnEditOutcome.WireGuardDown);
            }
            store.DeleteDevice(d.Id);
            log.LogInformation("VPN: PC {User}/{Name} ({Address}) eliminato da {By}", owner, d.Name, d.Address, by.Username);
            return new(VpnEditOutcome.Deleted);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Un giro di manutenzione: salva gli handshake in <c>last_seen_utc</c> (quelli più recenti), poi toglie i PC senza IP fisso
    /// senza contatto da più di <see cref="ExpiryDays"/> giorni. Se gli handshake non si leggono non toglie niente: un guasto
    /// di lettura non deve svuotare l'elenco. I peer messi a mano in wg0.conf non sono nel database e non si toccano.
    /// </summary>
    public async Task<VpnMaintenanceResult> MaintenanceAsync(CancellationToken ct = default)
    {
        if (!Enabled)
            return new(false, 0, 0);
        // A ogni giro, finché la separazione fra account non è applicata e aggiornata: un errore che si vede.
        if (IsolationProblem() is { } problem)
            log.LogError("VPN: la separazione fra account non è a posto: {Problem}", problem);
        // Si legge fuori dal cancello (wg può metterci fino al tempo massimo); le decisioni si prendono dentro.
        var handshakes = await wg!.TryReadHandshakesAsync(ct);
        await _gate.WaitAsync(ct);
        try
        {
            if (handshakes is null)
            {
                if (!_handshakesUnreadable)
                    log.LogWarning("VPN: gli handshake di WireGuard non si leggono: finché non tornano nessun PC viene tolto per inattività");
                _handshakesUnreadable = true;
                return new(false, 0, 0);
            }
            if (_handshakesUnreadable)
                log.LogInformation("VPN: gli handshake di WireGuard si leggono di nuovo");
            _handshakesUnreadable = false;

            var now = _time.GetUtcNow();
            // un orologio sbagliato non deve rimandare la scadenza nel futuro
            var saved = store.SaveHandshakes(handshakes.ToDictionary(h => h.Key, h => h.Value > now ? now : h.Value));
            var days = ExpiryDays;
            if (days == 0)
                return new(true, saved, 0);
            var expired = store.ListDevicesWithOwner()
                .Where(x => !x.Device.FixedIp && now - (x.Device.LastSeenUtc ?? x.Device.CreatedUtc) > TimeSpan.FromDays(days))
                .ToList();
            if (expired.Count == 0)
                return new(true, saved, 0);

            // Prima WireGuard, poi il database: se WireGuard non risponde i PC restano e si riprova al giro dopo.
            try { await ApplyPeersAsync(expired.Select(x => x.Device.Id).ToHashSet()); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                log.LogError(ex, "VPN: {Count} PC senza contatto non tolti, WireGuard non risponde: si riprova al prossimo giro", expired.Count);
                try { await ApplyPeersAsync(); } catch (Exception) { /* verrà riallineato al prossimo giro o all'avvio */ }
                return new(true, saved, 0);
            }
            foreach (var (d, owner) in expired)
            {
                store.DeleteDevice(d.Id);
                log.LogInformation("VPN: tolto {User}/{Name} ({Address}): nessun contatto dal {Date}", owner, d.Name, d.Address,
                    VpnWeb.Format(d.LastSeenUtc ?? d.CreatedUtc));
            }
            return new(true, saved, expired.Count);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Il lavoro in sottofondo: un giro <see cref="MaintenanceFirstDelay"/> dopo l'avvio, poi ogni <see cref="MaintenanceInterval"/>,
    /// finché <paramref name="stop"/> non si spegne. Un giro andato male si scrive nel registro e non ferma i successivi.
    /// </summary>
    public async Task RunMaintenanceAsync(CancellationToken stop)
    {
        try
        {
            await Task.Delay(MaintenanceFirstDelay, _time, stop);
            using var timer = new PeriodicTimer(MaintenanceInterval, _time);
            do
            {
                try { await MaintenanceAsync(stop); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // qualunque guasto (database, WireGuard, un annullamento non nostro): si scrive e si riprova al giro dopo
                    log.LogError(ex, "VPN: giro dei PC senza contatto non riuscito");
                }
            }
            while (await timer.WaitForNextTickAsync(stop));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // il server si spegne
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
            try { await ApplyPeersAsync(); }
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

    [GeneratedRegex(@"^10\.66\.0\.(\d{1,3})(?:/32)?$")]
    private static partial Regex AddressRegex();
}
