using RdpManager.Core;
using RdpManager.Vpn;

namespace RdpManager.Tests;

/// <summary>
/// Una %ProgramData% di prova in cui marshmelloVPN ha già il suo tunnel (migrato.txt), solo per il flusso che chiama: con
/// il servizio finto di marshmelloVPN fa sì che «marshmelloVPN gestisce la VPN». Dentro la cartella delle prove.
/// </summary>
internal static class MarshmelloTunnelForTests
{
    public static IDisposable Migrated()
    {
        var common = Path.Combine(AppPaths.TestRoot!, "ProgramData-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(MarshmelloVpnInstall.DataFolder(common));
        File.WriteAllText(MarshmelloVpnInstall.MigratedFile(common), "esito=riuscita\r\n");
        return MarshmelloVpnInstall.UseCommonAppData(common);
    }
}
