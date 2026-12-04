using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace RdpManager.Core;

/// <summary>
/// Chi è questo PC nell'elenco della VPN: il PC con uno degli indirizzi di questo PC. Il nome di Windows non basta: il PC
/// può essere registrato con un altro nome (per esempio da marshmelloVPN) o essere stato rinominato dalla plancia, e allora
/// i file andrebbero (o sarebbero cercati) a nome di un altro PC.
/// </summary>
public static class VpnThisDevice
{
    /// <summary>Il nome del PC dell'elenco con uno degli indirizzi dati (l'indirizzo può avere «/32»); null se nessuno.</summary>
    public static string? Find(IEnumerable<VpnDashboardDevice> devices, IReadOnlyCollection<string> localAddresses)
    {
        if (localAddresses.Count == 0)
            return null;
        foreach (var d in devices)
        {
            var address = d.Address.Split('/')[0].Trim();
            if (address.Length > 0 && localAddresses.Contains(address, StringComparer.OrdinalIgnoreCase) && d.Name.Length > 0)
                return d.Name;
        }
        return null;
    }

    /// <summary>Tutti gli IPv4 delle schede accese, compresa quella della VPN (che non ha gateway).</summary>
    public static IReadOnlyCollection<string> LocalAddresses()
    {
        var list = new List<string>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                        list.Add(ua.Address.ToString());
            }
        }
        catch (NetworkInformationException)
        {
        }
        return list;
    }
}
