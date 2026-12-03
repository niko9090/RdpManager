using RdpManager.Core;

namespace RdpManager.Tests;

/// <summary>
/// Il nome del prodotto VPN che l'utente vede è «marshmelloVPN» (tutto minuscolo tranne «VPN»). Gli identificatori
/// (servizi, chiavi, percorsi, AppId) restano quelli di prima: cambiarli romperebbe aggiornamenti e installazioni.
/// </summary>
public class MarshmelloVpnNameTests
{
    private const string Name = "marshmelloVPN";

    [Fact]
    public void Lo_stato_della_ricerca_reti_usa_il_nome_nuovo()
    {
        var off = new AdapterCard("RdpManager", "WireGuard Tunnel", NetworkKind.WireGuard, false, null, 0);
        var headline = NetworkOverview.Build([], [off]).Headline;
        Assert.StartsWith(Name + " NON COLLEGATA", headline);
        Assert.Equal(Name, NetworkOverview.VpnLabel);
        // il nome dell'interfaccia WireGuard non cambia
        Assert.Contains("«RdpManager»", headline);
    }

    [Fact]
    public void Menu_e_finestre_di_Windows_si_chiamano_marshmelloVPN()
    {
        var menu = File.ReadAllText(RepoFile("src/RdpManager/UI/MainForm.cs"));
        Assert.Contains("\"&Plancia\"", menu);
        Assert.Contains("Text = \"marshmelloVPN (WireGuard)\";", File.ReadAllText(RepoFile("src/RdpManager/UI/VpnForm.cs")));
        Assert.Contains("\"Plancia marshmelloVPN\"", File.ReadAllText(RepoFile("src/RdpManager/UI/VpnDashboardForm.cs")));
    }

    [Fact]
    public void L_installer_mostra_il_nome_nuovo()
    {
        var main = File.ReadAllText(RepoFile("installer/RdpManager.iss"));
        Assert.Contains("Gestore marshmelloVPN", main);
        // il client marshmelloVPN ha il suo repository: qui non c'è più il suo installer
        Assert.False(File.Exists(RepoFile("installer/RdpManagerVpn.iss")));
    }

    private static string RepoFile(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "installer", "RdpManager.iss")))
            dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("repository non trovato"), relative);
    }
}
