using RdpManager.Core;

namespace RdpManager.Tests;

/// <summary>
/// Questo PC nella VPN si riconosce dal suo indirizzo, non dal nome di Windows: può essere registrato con un altro nome
/// (marshmelloVPN) o rinominato dalla plancia. Serve per i file e per mostrarlo «in linea · sei qui».
/// </summary>
public sealed class VpnThisDeviceTests
{
    private static readonly VpnDashboardDevice[] Devices =
    [
        new("LAPTOP-PROVA001", "10.66.0.2/32", false, null, Owner: "giovanni"),
        new("pc", "10.66.0.9/32", true, null, Owner: "giovanni"),
        new("PC-FISSO", "10.66.0.3", true, null, Owner: "giovanni"),
    ];

    [Fact]
    public void Il_nome_di_questo_PC_e_quello_del_PC_col_suo_indirizzo()
    {
        Assert.Equal("pc", VpnThisDevice.Find(Devices, ["192.168.1.20", "10.66.0.9"]));
        Assert.Equal("PC-FISSO", VpnThisDevice.Find(Devices, ["10.66.0.3"]));
        Assert.Null(VpnThisDevice.Find(Devices, ["192.168.1.20"])); // VPN spenta: resta il nome di Windows
        Assert.Null(VpnThisDevice.Find(Devices, []));
    }

    [Fact]
    public void Gli_indirizzi_di_questo_PC_sono_IPv4_senza_loopback()
    {
        var local = VpnThisDevice.LocalAddresses();
        Assert.DoesNotContain("127.0.0.1", local);
        Assert.All(local, a => Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.IPAddress.Parse(a).AddressFamily));
    }

    [Theory]
    [InlineData("marshmelloVPN", "WireGuard Tunnel", null, true)]          // marshmelloVPN 3.0
    [InlineData("RdpManagerVPN", "WireGuard Tunnel", null, true)]          // marshmelloVPN 2.x
    [InlineData("RdpManager", "WireGuard Tunnel", null, true)]             // il tunnel integrato (e l'interfaccia su Linux)
    [InlineData("rdpmanagervpn 2", "WireGuard Tunnel #2", null, true)]     // Windows numera un nome già preso
    [InlineData("wg0", "wg0", "wireguard", true)]                          // Linux: un'interfaccia WireGuard
    [InlineData("Ethernet 2", "Realtek USB GbE Family Controller", null, false)]
    [InlineData("wg-azienda", "WireGuard Tunnel", null, false)]            // un'altra VPN WireGuard su Windows
    [InlineData("wg0", "wg0", null, false)]                                // Linux: nome da WireGuard, ma non lo è
    [InlineData("tun0", "tun0", "tun", false)]
    [InlineData("RdpManagerVPN-vecchia", "WireGuard Tunnel", null, false)]
    [InlineData("marshmelloVPN 2a", "WireGuard Tunnel", null, false)]
    public void Conta_solo_la_scheda_della_VPN_nostra(string name, string description, string? devType, bool expected)
    {
        var nic = new LocalNic(name, description, devType, ["10.66.0.5"]);

        Assert.Equal(expected, VpnThisDevice.IsVpnAdapter(nic));
        Assert.Equal(expected ? ["10.66.0.5"] : [], VpnThisDevice.VpnAddresses([nic, new("Ethernet", "Intel(R) Ethernet", null, ["192.0.2.33"])]));
    }

    [Theory]
    [InlineData("INTERFACE=wg0\nIFINDEX=7\nDEVTYPE=wireguard\n", "wireguard")]
    [InlineData("DEVTYPE=wlan\r\nINTERFACE=wlp2s0\r\n", "wlan")]
    [InlineData("INTERFACE=eth0\nIFINDEX=2\n", null)]
    public void Il_tipo_della_scheda_su_Linux_si_legge_da_uevent(string uevent, string? expected)
    {
        Assert.Equal(expected, VpnThisDevice.DevTypeFromUevent(uevent));
    }

    [Fact]
    public void Nella_plancia_questo_PC_e_in_linea_e_per_primo()
    {
        var view = VpnDashboardModel.FromDevices(Devices.Select(d => d with { Connected = false }).ToList(), DateTimeOffset.UtcNow);
        var marked = VpnDashboardModel.MarkThisPc(view, ["10.66.0.9"]);

        var first = marked.Rows[0];
        Assert.True(first.IsThisPc);
        Assert.Equal("pc", first.Device);
        Assert.True(first.Connected);
        Assert.Equal("In linea · sei qui", first.StateText);
        Assert.Single(marked.Rows, r => r.IsThisPc);
        Assert.Equal("1 di 3 PC in linea", VpnDashboardModel.Summary(marked));
        // senza indirizzi o senza corrispondenze non cambia niente
        Assert.Same(view, VpnDashboardModel.MarkThisPc(view, []));
        Assert.Same(view, VpnDashboardModel.MarkThisPc(view, ["192.168.1.20"]));
    }
}
