using RdpManager.Core;

namespace RdpManager.Vpn;

/// <summary>
/// Cosa fare della VPN quando RdpManager esce davvero. La VPN integrata (servizio «RdpManagerVpn») si spegne; se è
/// installata marshmelloVPN col suo programma (servizio «marshmelloVPN», o «RdpManagerVpnClient» nelle 2.x, dal suo installer) non si tocca: la gestisce lei.
/// </summary>
public sealed class VpnExitHandler(IWireGuardTunnel tunnel, IVpnServiceControl control, Action<string>? log = null)
{
    /// <summary>Nome del servizio (dalla 3.0.0) che registra l'installer di marshmelloVPN (repository marshmelloVPN, contratto §3).</summary>
    public const string ClientServiceName = MarshmelloVpnInstall.ServiceName;

    /// <summary>Vero se marshmelloVPN è installata col suo programma (nel dubbio sì: la VPN non si spegne).</summary>
    public bool MarshmelloVpnInstalled() => MarshmelloVpnInstall.ManagesTunnel(control, log);

    /// <summary>
    /// Vero se chiudere adesso RdpManager spegnerebbe la VPN integrata (accesa, e marshmelloVPN non installata): allora
    /// l'aggiornamento automatico aspetta. Nel dubbio (stato illeggibile) vero.
    /// </summary>
    public bool WouldStopVpn()
    {
        try
        {
            return tunnel.Stato is not (TunnelState.Spento or TunnelState.InArresto)
                   && ClosePolicy.ShouldStopVpnOnExit(MarshmelloVpnInstalled(), windowsEnding: false);
        }
        catch (Exception ex) when (ex is VpnException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            log?.Invoke("Stato della VPN integrata non letto: " + ex.Message);
            return true;
        }
    }

    /// <summary>Alla chiusura vera: spegne la VPN integrata se serve. Restituisce vero se l'ha spenta.</summary>
    public bool OnExit(bool windowsEnding)
    {
        if (!ClosePolicy.ShouldStopVpnOnExit(MarshmelloVpnInstalled(), windowsEnding))
            return false;
        try
        {
            if (tunnel.Stato is TunnelState.Spento or TunnelState.InArresto)
                return false;
            tunnel.Spegni();
            log?.Invoke("VPN integrata spenta all'uscita");
            return true;
        }
        catch (Exception ex) when (ex is VpnException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            log?.Invoke("Non riesco a spegnere la VPN all'uscita: " + ex.Message);
            return false;
        }
    }
}
