using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using RdpManager.Core;

namespace RdpManager.Platform.Linux;

/// <summary>
/// La rete locale come la vede la VPN per riconoscere un cambio di rete: gli IPv4 delle schede che hanno un gateway e i
/// loro gateway. Il tunnel, il loopback e le schede senza gateway (bridge di Docker, macchine virtuali) non contano.
/// </summary>
public sealed record LinuxLocalNetwork(IReadOnlyList<IPAddress> Addresses, IReadOnlyList<IPAddress> Gateways)
{
    public static readonly LinuxLocalNetwork None = new([], []);

    public bool IsEmpty => Addresses.Count == 0 && Gateways.Count == 0;

    /// <summary>C'è almeno un gateway IPv4: senza, il PC non ha rete (Wi-Fi spento, appena svegliato) e il tunnel non può rispondere.</summary>
    public bool HasIpv4Gateway => Gateways.Any(g => g.AddressFamily == AddressFamily.InterNetwork);

    /// <summary>Stessi indirizzi e stessi gateway, in qualunque ordine (il confronto del record guarda solo le liste, non il contenuto).</summary>
    public bool SameAs(LinuxLocalNetwork other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Addresses.ToHashSet().SetEquals(other.Addresses) && Gateways.ToHashSet().SetEquals(other.Gateways);
    }

    /// <summary>
    /// Vero se <paramref name="now"/> è un'altra rete rispetto a <paramref name="before"/>: nessun IPv4 e nessun gateway in
    /// comune. Una scheda in più o in meno (cavo e Wi-Fi insieme, hotspot) non conta: WireGuard cambia strada da solo. Senza
    /// rete non c'è niente da cui ripartire.
    /// </summary>
    public static bool IsChange(LinuxLocalNetwork before, LinuxLocalNetwork now)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(now);
        return !now.IsEmpty && !now.Addresses.Intersect(before.Addresses).Any() && !now.Gateways.Intersect(before.Gateways).Any();
    }

    /// <summary>La rete di adesso; <see cref="None"/> se il sistema non la dice.</summary>
    public static LinuxLocalNetwork Current()
    {
        try
        {
            var addresses = new List<IPAddress>();
            var gateways = new List<IPAddress>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                // Su Linux molte schede (Wi-Fi compreso) dicono «Unknown» invece di «Up».
                if (nic.OperationalStatus is not (OperationalStatus.Up or OperationalStatus.Unknown)
                    || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback || nic.Name == VpnDefaults.TunnelName)
                    continue;
                var properties = nic.GetIPProperties();
                var gws = properties.GatewayAddresses.Select(g => g.Address)
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any)).ToList();
                if (gws.Count == 0)
                    continue;
                gateways.AddRange(gws);
                addresses.AddRange(properties.UnicastAddresses.Select(u => u.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork));
            }
            return new LinuxLocalNetwork(addresses, gateways);
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or IOException)
        {
            return None;
        }
    }
}
