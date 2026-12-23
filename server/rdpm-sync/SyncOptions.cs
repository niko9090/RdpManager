using System.Globalization;
using System.Net;

namespace RdpmSync;

/// <summary>Impostazioni del server, lette dalle variabili d'ambiente (vedi LEGGIMI.md).</summary>
public sealed class SyncOptions
{
    public string DatabasePath { get; set; } = "rdpm-sync.db";

    /// <summary>Chiave per gli endpoint /v1/admin. Vuota = endpoint di amministrazione spenti (resta il comando crea-account).</summary>
    public string AdminKey { get; set; } = "";

    public string ListenAddress { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 8787;

    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromDays(30);
    public int MaxDocumentBytes { get; set; } = 8 * 1024 * 1024;

    /// <summary>Iterazioni PBKDF2-SHA256 con cui il server custodisce il segreto di accesso (già derivato dal cliente).</summary>
    public int ServerHashIterations { get; set; } = 210_000;

    /// <summary>Accessi sbagliati ammessi nella finestra, per la coppia indirizzo+utente.</summary>
    public int MaxFailuresPerIpUser { get; set; } = 5;
    public int MaxFailuresPerIp { get; set; } = 30;
    public int MaxFailuresPerUser { get; set; } = 20;
    public TimeSpan FailureWindow { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Registrazione dell'account senza chiave di amministrazione (<c>POST /v1/register</c>).</summary>
    public bool OpenRegistration { get; set; }

    /// <summary>Se non vuoto, la registrazione richiede questo codice (e resta attiva anche senza <see cref="OpenRegistration"/>).</summary>
    public string RegistrationCode { get; set; } = "";

    /// <summary>Percorso di wg0.conf. Vuoto = funzione VPN spenta. Il server gestisce solo il blocco tra i marcatori rdpm-sync.</summary>
    public string VpnConfigPath { get; set; } = "";
    public string VpnInterface { get; set; } = "wg0";
    public string WgPath { get; set; } = "wg";

    /// <summary>Chiave pubblica del server; se vuota si legge server.pub accanto a wg0.conf.</summary>
    public string VpnServerPublicKey { get; set; } = "";
    /// <summary>Endpoint pubblico del server WireGuard (nome:porta) scritto nei profili; senza, la VPN automatica resta spenta.</summary>
    public string VpnEndpoint { get; set; } = "";
    public string VpnDns { get; set; } = "";
    /// <summary>
    /// Endpoint del server nella sua LAN (IP:porta, per esempio 192.168.1.117:51820), facoltativo: i PC nella stessa LAN lo usano
    /// al posto del nome pubblico, perché il router non fa l'hairpin NAT in UDP. Vuoto = nessun endpoint LAN nei profili.
    /// </summary>
    public string VpnLanEndpoint { get; set; } = "";
    public int MaxDevicesPerAccount { get; set; } = 20;

    /// <summary>
    /// Cartella condivisa col contenitore wireguard (quella del socket di wireguard-go) dove rdpm-sync scrive le regole della
    /// separazione fra account (RDPM_VPN_RUN_DIR; vedi <see cref="VpnIsolationFiles"/>). Con RDPM_VPN_CONF impostata vale
    /// /var/run/wireguard; vuota = nessun file.
    /// </summary>
    public string VpnRunDir { get; set; } = "";
    /// <summary>
    /// Reti di casa del server (RDPM_VPN_HOME_NET: «192.0.2.0/24», più reti separate da virgola): ci arrivano solo gli
    /// account col permesso «rete di casa». Vuota = quelle del MASQUERADE verso la LAN in wg0.conf.
    /// </summary>
    public string VpnHomeNetworks { get; set; } = "";
    /// <summary>
    /// Separazione di rete fra account (RDPM_VPN_ISOLATION, accesa se non vale «0»). Spenta = la catena resta vuota e
    /// tutti i PC si vedono come prima della 1.6: la via d'uscita se qualcosa non va.
    /// </summary>
    public bool VpnIsolation { get; set; } = true;
    /// <summary>
    /// Le schede di rete di rdpm-sync, che sta nella rete del contenitore wireguard: le loro sottoreti IPv4, tranne quella di
    /// <see cref="VpnInterface"/> e lo, si fermano come la rete di casa per gli account senza il permesso (sono la rete dei
    /// contenitori, con il gateway verso la casa). Si aggiungono sempre, anche con RDPM_VPN_HOME_NET. Solo le prove le cambiano.
    /// </summary>
    public Func<IReadOnlyList<VpnServerInterface>> VpnServerInterfaces { get; set; } = RdpmSync.VpnIsolation.LocalInterfaces;

    /// <summary>
    /// Giorni senza contatto dopo cui un PC senza IP fisso si toglie dalla VPN (RDPM_SYNC_VPN_EXPIRY_DAYS, da 0 a 3650;
    /// 0 = mai). Il valore impostato dalla plancia /vpn vale più di questo.
    /// </summary>
    public int VpnExpiryDays { get; set; } = 30;

    /// <summary>
    /// Dove il collegamento via HTTPS (relay WebSocket <c>/v1/vpn/relay</c>) consegna i pacchetti WireGuard: IP:porta del
    /// WireGuard del server (RDPM_VPN_RELAY_TARGET). rdpm-sync condivide la rete del contenitore wireguard, quindi
    /// wireguard-go risponde su 127.0.0.1:51820. Un valore non valido lascia quello predefinito (con un avviso nel registro).
    /// </summary>
    public string VpnRelayTarget { get; set; } = VpnRelay.DefaultTarget;
    /// <summary>Ogni quanto il relay manda al cliente un frame di controllo WebSocket (keep-alive). Variabile solo nelle prove.</summary>
    public TimeSpan VpnRelayPingInterval { get; set; } = TimeSpan.FromSeconds(20);
    /// <summary>Il relay chiude dopo questo tempo senza datagrammi in nessuna delle due direzioni. Variabile solo nelle prove.</summary>
    public TimeSpan VpnRelayIdleTimeout { get; set; } = TimeSpan.FromSeconds(120);
    /// <summary>
    /// All'avvio, con la VPN accesa, il relay controlla che su <see cref="VpnRelayTarget"/> qualcuno ascolti (un byte e
    /// un ICMP «porta chiusa» se no). Spento solo nelle prove che non lo guardano.
    /// </summary>
    public bool VpnRelayStartupCheck { get; set; } = true;

    /// <summary>Nomi utente (separati da virgola) che nella pagina web /vpn possono revocare i dispositivi. Vuoto = nessuno.</summary>
    public string WebAdmins { get; set; } = "";

    /// <summary>Iterazioni con cui il server deriva il segreto dalla password digitata nel modulo web (come farebbe l'app).</summary>
    public int WebKdfIterations { get; set; } = ClientKeys.Iterations;

    /// <summary>Durata dell'accesso dalla pagina web.</summary>
    public TimeSpan WebSessionLifetime { get; set; } = TimeSpan.FromHours(12);

    /// <summary>Cartella dei file in transito fra i PC; vuota = «transfers» accanto al database.</summary>
    public string TransferDirectory { get; set; } = "";
    /// <summary>
    /// I file fra i PC non hanno limite di grandezza: conta solo lo spazio sul disco. Un file si accetta se ci sta lasciando
    /// libero almeno questo (1 GB).
    /// </summary>
    public long FileFreeReserve { get; set; } = 1L << 30;
    /// <summary>Grandezza di un pezzo nei caricamenti a pezzi (8 MiB). Variabile solo nelle prove.</summary>
    public int FilePartSize { get; set; } = 8 * 1024 * 1024;
    /// <summary>Byte liberi nella cartella dei file (null = non si sa); senza, quelli veri del disco. Solo per le prove.</summary>
    public Func<string, long?>? FreeSpaceProbe { get; set; }
    /// <summary>
    /// Da dove arriva la connessione TCP, per decidere se una richiesta passa dalla VPN (<see cref="VpnEndpoints.FromVpn(IPAddress?)"/>).
    /// È sempre l'indirizzo vero della connessione, mai X-Forwarded-For (dietro Caddy si può falsificare); nessuna variabile
    /// d'ambiente lo cambia. Solo le prove lo sostituiscono, per fingere un PC nella VPN.
    /// </summary>
    public Func<HttpContext, IPAddress?> ConnectionAddress { get; set; } = static ctx => ctx.Connection.RemoteIpAddress;
    /// <summary>
    /// RDPM_SYNC_MAX_FILE_MB è impostata: non esiste più (dalla 1.4 resta solo il controllo dello spazio libero), il server
    /// la ignora e lo scrive nel registro all'avvio.
    /// </summary>
    public bool MaxFileMbSet { get; set; }
    /// <summary>Dopo quanto un file non ritirato viene cancellato (RDPM_SYNC_FILE_DAYS).</summary>
    public TimeSpan FileRetention { get; set; } = TimeSpan.FromDays(7);
    /// <summary>File in attesa al massimo per account (RDPM_SYNC_MAX_PENDING_FILES).</summary>
    public int MaxPendingFiles { get; set; } = 50;

    public static SyncOptions FromEnvironment()
    {
        var o = new SyncOptions();
        static string? V(string n) => Environment.GetEnvironmentVariable(n) is { Length: > 0 } s ? s : null;
        o.DatabasePath = V("RDPM_SYNC_DB") ?? o.DatabasePath;
        o.AdminKey = V("RDPM_SYNC_ADMIN_KEY") ?? "";
        o.ListenAddress = V("RDPM_SYNC_LISTEN") ?? o.ListenAddress;
        if (int.TryParse(V("RDPM_SYNC_PORT"), out var port) && port is > 0 and < 65536)
            o.Port = port;
        if (double.TryParse(V("RDPM_SYNC_TOKEN_DAYS"), NumberStyles.Float, CultureInfo.InvariantCulture, out var days) && days > 0)
            o.TokenLifetime = TimeSpan.FromDays(days);
        if (int.TryParse(V("RDPM_SYNC_MAX_DOC_MB"), out var mb) && mb is > 0 and <= 256)
            o.MaxDocumentBytes = mb * 1024 * 1024;
        o.OpenRegistration = V("RDPM_SYNC_OPEN_REGISTRATION") is "1" or "true" or "si";
        o.RegistrationCode = V("RDPM_SYNC_REGISTRATION_CODE") ?? "";
        o.VpnConfigPath = V("RDPM_VPN_CONF") ?? "";
        o.VpnInterface = V("RDPM_VPN_INTERFACE") ?? o.VpnInterface;
        o.WgPath = V("RDPM_VPN_WG") ?? o.WgPath;
        o.VpnServerPublicKey = V("RDPM_VPN_SERVER_PUBLIC_KEY") ?? "";
        o.VpnEndpoint = V("RDPM_VPN_ENDPOINT") ?? o.VpnEndpoint;
        o.VpnDns = V("RDPM_VPN_DNS") ?? "";
        o.VpnLanEndpoint = V("RDPM_VPN_LAN_ENDPOINT") ?? "";
        o.VpnRelayTarget = V("RDPM_VPN_RELAY_TARGET") ?? o.VpnRelayTarget;
        o.VpnRunDir = V("RDPM_VPN_RUN_DIR") ?? (o.VpnConfigPath.Length > 0 ? "/var/run/wireguard" : "");
        o.VpnHomeNetworks = V("RDPM_VPN_HOME_NET") ?? "";
        o.VpnIsolation = V("RDPM_VPN_ISOLATION") is not ("0" or "false" or "no");
        o.WebAdmins = V("RDPM_SYNC_WEB_ADMINS") ?? "";
        if (int.TryParse(V("RDPM_VPN_MAX_DEVICES"), out var md) && md is > 0 and <= 250)
            o.MaxDevicesPerAccount = md;
        if (int.TryParse(V("RDPM_SYNC_VPN_EXPIRY_DAYS"), NumberStyles.None, CultureInfo.InvariantCulture, out var ed)
            && ed is >= 0 and <= VpnEndpoints.MaxExpiryDays)
            o.VpnExpiryDays = ed;
        o.TransferDirectory = V("RDPM_SYNC_FILES_DIR") ?? "";
        o.MaxFileMbSet = V("RDPM_SYNC_MAX_FILE_MB") is not null;
        if (double.TryParse(V("RDPM_SYNC_FILE_DAYS"), NumberStyles.Float, CultureInfo.InvariantCulture, out var fd) && fd > 0)
            o.FileRetention = TimeSpan.FromDays(fd);
        if (int.TryParse(V("RDPM_SYNC_MAX_PENDING_FILES"), out var pf) && pf is > 0 and <= 1000)
            o.MaxPendingFiles = pf;
        return o;
    }
}
