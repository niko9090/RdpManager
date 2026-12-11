using System.Net;
using System.Net.Sockets;

namespace RdpManager.Core;

/// <summary>
/// L'indirizzo del server nella sua rete (IP:porta) come lo pubblica adesso in <c>GET v1/vpn/overview</c>
/// (<c>lanEndpoint</c>, rdpm-sync 1.3.1 o più recente). Vale più del <see cref="VpnProfile.LanEndpoint"/> ricevuto alla
/// registrazione: se il server trasloca su un'altra macchina della stessa rete, i PC già registrati lo seguono da soli,
/// senza registrarsi di nuovo e senza toccare chiavi e indirizzo VPN.
/// Un valore sbagliato qui non fa danni: WireGuard riconosce il server dalla chiave.
/// </summary>
public static class VpnServerLan
{
    /// <summary>L'indirizzo ripulito (<c>192.168.1.10:51820</c>), o vuoto se non è un IPv4 con la porta.</summary>
    public static string Normalize(string? text)
    {
        if (!WireGuardConfig.TryParseEndpoint(text, out var host, out var port) || !IPAddress.TryParse(host, out var ip)
            || ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any)
            || ip.ToString() != host) // solo la forma con i quattro numeri (non «192.168.1», che .NET leggerebbe come 192.168.0.1)
            return "";
        return ip + ":" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Porta nel profilo salvato l'indirizzo che il server pubblica adesso. Restituisce il profilo aggiornato (già salvato)
    /// solo se l'indirizzo è cambiato; null se non c'è niente da fare: il server non lo pubblica (o non è valido), è già
    /// quello, il profilo non è completo, o il file non si riesce a scrivere (si riprova alla prossima lettura dell'elenco).
    /// Si rilegge il file appena prima di scrivere: cambia solo <see cref="VpnProfile.LanEndpoint"/>.
    /// </summary>
    public static VpnProfile? Follow(string? published, string? profilePath = null)
    {
        var lan = Normalize(published);
        if (lan.Length == 0)
            return null;
        try
        {
            var profile = VpnProfile.Load(profilePath);
            if (VpnProvisioning.NeedsProvisioning(profile) || profile.LanEndpoint == lan)
                return null;
            profile.LanEndpoint = lan;
            profile.LanEndpointAsked = true;
            profile.Save(profilePath);
            return profile;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or System.Security.SecurityException)
        {
            return null;
        }
    }
}
