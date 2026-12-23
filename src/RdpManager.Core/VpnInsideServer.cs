using System.Net;
using System.Net.Sockets;

namespace RdpManager.Core;

/// <summary>
/// L'indirizzo del server dentro la VPN (rdpm-sync 1.6.0 e più recenti). L'elenco dei PC il server lo dà solo a chi arriva
/// dal tunnel: l'app lo chiede sempre e solo qui, con lo stesso token dell'account, mai all'indirizzo pubblico. Prima di
/// chiamarlo si guarda dal vivo se una scheda della VPN nostra (<see cref="VpnThisDevice.IsVpnAdapter"/>: marshmelloVPN, il
/// tunnel integrato, su Linux un'interfaccia WireGuard) ha un indirizzo nella VPN (<see cref="LocalVpnAddress"/>): se no
/// il tunnel è giù e non parte niente, perché in chiaro, fuori dal tunnel, il token andrebbe a chiunque risponda su
/// 10.66.0.1. Con la scheda, la connessione parte da quell'indirizzo e senza proxy (<see cref="CreateHandler"/>).
/// </summary>
public static class VpnInsideServer
{
    /// <summary>La porta di rdpm-sync dentro la VPN.</summary>
    public const int Port = 8787;

    /// <summary>L'indirizzo interno solito: il server nella VPN (<see cref="VpnDefaults.ServerAddress"/>) sulla sua porta.</summary>
    public static readonly string DefaultUrl = $"http://{VpnDefaults.ServerAddress}:{Port}/";

    /// <summary>Quanto si aspetta l'indirizzo interno: col tunnel giù non risponde nessuno, e non si aspetta a lungo.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);

    /// <summary>Il messaggio per l'utente quando nessuna scheda di questo PC è nella VPN (<see cref="VpnListProblem.NoVpn"/>).</summary>
    public const string VpnOffMessage = "L'elenco dei PC si vede solo con la VPN accesa.";

    /// <summary>La VPN c'è, ma l'indirizzo interno non risponde (<see cref="VpnListProblem.NoAnswer"/>).</summary>
    public const string NoAnswerMessage = "Il server non risponde dentro la VPN: riprova fra poco.";

    /// <summary>L'indirizzo interno risponde, ma non riconosce la VPN o rifiuta il token (<see cref="VpnListProblem.Refused"/>).</summary>
    public const string RefusedMessage = "Il server non riconosce la VPN di questo PC: riprova fra poco.";

    /// <summary>Il primo IPv4 della rete della VPN (10.66.0.0/24) fra gli indirizzi di questo PC; null se nessuno (tunnel giù).</summary>
    public static IPAddress? LocalVpnAddress(IEnumerable<string> localAddresses)
    {
        foreach (var text in localAddresses)
            if (IPAddress.TryParse(text, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork && VpnNetwork.Contains(ip))
                return ip;
        return null;
    }

    /// <summary>
    /// L'indirizzo da cui partire verso la VPN, cercato adesso fra quelli di <paramref name="localAddresses"/>. Senza una scheda
    /// nella VPN lancia <see cref="IOException"/>: nessun socket, nessun pacchetto.
    /// </summary>
    public static IPAddress BindAddress(Func<IEnumerable<string>> localAddresses) =>
        LocalVpnAddress(localAddresses())
        ?? throw new IOException("Nessuna scheda di questo PC è nella VPN: la connessione verso la VPN non parte.");

    /// <summary>
    /// Il gestore per l'indirizzo interno: niente proxy (il token non passa da un proxy, che comunque nella VPN non arriva) e
    /// il socket legato a <paramref name="local"/>, l'indirizzo di questo PC nella VPN. Se il tunnel è caduto quell'indirizzo
    /// non c'è più e la connessione non parte.
    /// </summary>
    public static SocketsHttpHandler CreateHandler(IPAddress local) => Bound(() => local);

    /// <summary>
    /// Per i client che parlano col server (sincronizzazione, file, plancia): se <paramref name="baseUrl"/> è un indirizzo della
    /// VPN (10.66.0.N), un gestore senza proxy che lega ogni connessione all'indirizzo di questo PC nella VPN, cercato a ogni
    /// connessione (<see cref="BindAddress"/>); altrimenti null, cioè il gestore solito.
    /// </summary>
    public static SocketsHttpHandler? HandlerFor(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || !IPAddress.TryParse(uri.Host, out var ip)
            || ip.AddressFamily != AddressFamily.InterNetwork || !VpnNetwork.Contains(ip))
            return null;
        return Bound(() => BindAddress(VpnThisDevice.VpnAddresses));
    }

    private static SocketsHttpHandler Bound(Func<IPAddress> local) => new()
    {
        UseProxy = false,
        ConnectCallback = async (context, ct) =>
        {
            var from = local();
            var socket = new Socket(from.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                socket.Bind(new IPEndPoint(from, 0));
                await socket.ConnectAsync(context.DnsEndPoint, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    private static readonly IPNetwork VpnNetwork = IPNetwork.Parse(VpnDefaults.Network);

    /// <summary>
    /// Sceglie l'indirizzo interno: quello del file di configurazione del client (<c>urlInterno</c>), se è un indirizzo
    /// valido; altrimenti quello dell'account se è già dentro la VPN (10.66.0.N) o su questo PC (non c'è tunnel da
    /// attraversare); altrimenti <see cref="DefaultUrl"/>. Sempre normalizzato, con la barra finale.
    /// </summary>
    public static string Choose(string? configured, string? accountUrl)
    {
        if (Normalize(configured) is { } fromFile)
            return fromFile;
        if (Normalize(accountUrl) is { } account && InsideOrLocal(new Uri(account).Host))
            return account;
        return DefaultUrl;
    }

    private static string? Normalize(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;
        try
        {
            return SyncHttp.NormalizeUrl(url);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool InsideOrLocal(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!IPAddress.TryParse(host.Trim('[', ']'), out var ip))
            return false;
        if (IPAddress.IsLoopback(ip))
            return true;
        return ip.AddressFamily == AddressFamily.InterNetwork && VpnNetwork.Contains(ip);
    }
}

/// <summary>Perché l'elenco dei PC non si legge.</summary>
public enum VpnListProblem
{
    /// <summary>Nessuna scheda di questo PC nella VPN: il tunnel è giù e non è partita nessuna richiesta.</summary>
    NoVpn,

    /// <summary>La scheda c'è, ma l'indirizzo interno non risponde (server che si riavvia, collegamento lento).</summary>
    NoAnswer,

    /// <summary>L'indirizzo interno risponde ma non riconosce la VPN (<c>vpnRequired</c>) o rifiuta il token (401).</summary>
    Refused,
}

/// <summary>
/// L'elenco dei PC non si legge (<see cref="Problem"/>): il messaggio per l'utente dipende dal perché (con la VPN spenta
/// <see cref="VpnInsideServer.VpnOffMessage"/>).
/// </summary>
public sealed class VpnListNeedsVpnException(VpnListProblem problem, string detail, Exception? inner = null)
    : Exception(MessageOf(problem), inner)
{
    public VpnListProblem Problem { get; } = problem;

    /// <summary>Vero se l'indirizzo interno ha risposto, ma il server non ha riconosciuto la VPN o il token.</summary>
    public bool ServerRefused => Problem == VpnListProblem.Refused;

    private static string MessageOf(VpnListProblem problem) => problem switch
    {
        VpnListProblem.NoAnswer => VpnInsideServer.NoAnswerMessage,
        VpnListProblem.Refused => VpnInsideServer.RefusedMessage,
        _ => VpnInsideServer.VpnOffMessage,
    };

    /// <summary>Perché, per il registro (mai dati dell'account).</summary>
    public string Detail { get; } = detail;
}
