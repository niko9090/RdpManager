using System.Net;
using System.Net.Sockets;

namespace RdpManager.Core;

/// <summary>
/// L'indirizzo del server dentro la VPN (rdpm-sync 1.6.0 e più recenti). L'elenco dei PC il server lo dà solo a chi arriva
/// dal tunnel: l'app lo chiede sempre e solo qui, con lo stesso token dell'account, mai all'indirizzo pubblico. Se qui non
/// risponde nessuno entro <see cref="Timeout"/>, la VPN di questo PC è spenta.
/// </summary>
public static class VpnInsideServer
{
    /// <summary>La porta di rdpm-sync dentro la VPN.</summary>
    public const int Port = 8787;

    /// <summary>L'indirizzo interno solito: il server nella VPN (<see cref="VpnDefaults.ServerAddress"/>) sulla sua porta.</summary>
    public static readonly string DefaultUrl = $"http://{VpnDefaults.ServerAddress}:{Port}/";

    /// <summary>Quanto si aspetta l'indirizzo interno: col tunnel giù non risponde nessuno, e non si aspetta a lungo.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);

    /// <summary>Il messaggio per l'utente quando l'elenco non si può leggere.</summary>
    public const string VpnOffMessage = "L'elenco dei PC si vede solo con la VPN accesa.";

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

/// <summary>
/// L'elenco dei PC non si legge: l'indirizzo interno non risponde (la VPN di questo PC è spenta) o risponde che la richiesta
/// non arriva dalla VPN (<see cref="ServerRefused"/>). Il messaggio è sempre <see cref="VpnInsideServer.VpnOffMessage"/>.
/// </summary>
public sealed class VpnListNeedsVpnException(bool serverRefused, string detail, Exception? inner = null)
    : Exception(VpnInsideServer.VpnOffMessage, inner)
{
    /// <summary>Vero se l'indirizzo interno ha risposto, ma il server non ha riconosciuto la VPN (<c>vpnRequired</c>).</summary>
    public bool ServerRefused { get; } = serverRefused;

    /// <summary>Perché, per il registro (mai dati dell'account).</summary>
    public string Detail { get; } = detail;
}
