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

    /// <summary>Tutti gli IPv4 delle schede accese (<see cref="Nics"/>), compresa quella della VPN.</summary>
    public static IReadOnlyCollection<string> LocalAddresses() => Nics().SelectMany(n => n.IPv4).ToList();

    /// <summary>
    /// Gli IPv4 delle sole schede della VPN nostra (<see cref="IsVpnAdapter"/>), adesso. Un indirizzo 10.66.0.N su un'altra
    /// scheda (una LAN aziendale, un albergo, un'altra VPN con la stessa rete) non conta: lì 10.66.0.1 è un altro, e il
    /// token dell'account non ci deve arrivare.
    /// </summary>
    public static IReadOnlyCollection<string> VpnAddresses() => VpnAddresses(Nics());

    /// <summary>Gli IPv4 delle schede di <paramref name="nics"/> che sono della VPN nostra (<see cref="IsVpnAdapter"/>).</summary>
    public static IReadOnlyCollection<string> VpnAddresses(IEnumerable<LocalNic> nics) =>
        nics.Where(IsVpnAdapter).SelectMany(n => n.IPv4).ToList();

    /// <summary>
    /// I nomi delle schede della VPN nostra: marshmelloVPN dalla 3.0, marshmelloVPN 2.x (RdpManagerVPN) e il tunnel
    /// integrato di RdpManager (<see cref="VpnDefaults.TunnelName"/>, che su Linux è anche il nome dell'interfaccia).
    /// </summary>
    public static IReadOnlyList<string> VpnAdapterNames { get; } = ["marshmelloVPN", "RdpManagerVPN", VpnDefaults.TunnelName];

    /// <summary>
    /// Vero se la scheda è della VPN nostra: si chiama come una di <see cref="VpnAdapterNames"/> (senza maiuscole, anche col
    /// numero che Windows aggiunge quando il nome è già preso, «RdpManagerVPN 2»), oppure su Linux è un'interfaccia
    /// WireGuard (DEVTYPE=wireguard). Una scheda qualunque con un indirizzo 10.66.0.N no.
    /// </summary>
    public static bool IsVpnAdapter(LocalNic nic) =>
        string.Equals(nic.LinuxDevType, "wireguard", StringComparison.OrdinalIgnoreCase)
        || VpnAdapterNames.Any(n => string.Equals(nic.Name, n, StringComparison.OrdinalIgnoreCase) || IsNumberedCopy(nic.Name, n));

    private static bool IsNumberedCopy(string name, string baseName) =>
        name.Length > baseName.Length + 1 && name.StartsWith(baseName + " ", StringComparison.OrdinalIgnoreCase)
        && name[(baseName.Length + 1)..].All(char.IsAsciiDigit);

    /// <summary>
    /// Le schede accese con i loro IPv4, senza loopback. Su Linux la scheda di WireGuard non ha uno stato del collegamento
    /// (operstate «unknown»): conta come accesa finché esiste, e quando la VPN si spegne la scheda sparisce.
    /// </summary>
    public static IReadOnlyList<LocalNic> Nics()
    {
        var list = new List<LocalNic>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus is not (OperationalStatus.Up or OperationalStatus.Unknown)
                    || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                var addresses = new List<string>();
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                        addresses.Add(ua.Address.ToString());
                if (addresses.Count > 0)
                    list.Add(new LocalNic(nic.Name, nic.Description, OperatingSystem.IsLinux() ? LinuxDevType(nic.Name) : null, addresses));
            }
        }
        catch (NetworkInformationException)
        {
        }
        return list;
    }

    /// <summary>Il tipo del dispositivo dalla riga DEVTYPE= di /sys/class/net/&lt;scheda&gt;/uevent; null se non c'è.</summary>
    public static string? DevTypeFromUevent(string uevent)
    {
        foreach (var line in uevent.Split('\n'))
            if (line.StartsWith("DEVTYPE=", StringComparison.Ordinal))
                return line["DEVTYPE=".Length..].Trim();
        return null;
    }

    private static string? LinuxDevType(string name)
    {
        if (name.Length == 0 || name.Contains('/') || name is "." or "..")
            return null;
        try
        {
            var path = "/sys/class/net/" + name + "/uevent";
            return File.Exists(path) ? DevTypeFromUevent(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>
/// Una scheda di rete accesa di questo PC: nome (su Linux quello dell'interfaccia), descrizione, tipo del dispositivo su
/// Linux (DEVTYPE, «wireguard» per WireGuard; null altrove) e i suoi IPv4.
/// </summary>
public sealed record LocalNic(string Name, string Description, string? LinuxDevType, IReadOnlyList<string> IPv4);
