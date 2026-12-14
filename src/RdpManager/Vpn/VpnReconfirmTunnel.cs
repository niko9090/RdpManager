using RdpManager.Core;

namespace RdpManager.Vpn;

/// <summary>
/// Windows, VPN integrata: dopo una riconferma con un indirizzo nuovo (<see cref="VpnReconfirm"/>) il tunnel acceso si spegne e
/// si riaccende col profilo salvato, come quando il server cambia indirizzo nella sua rete (la configurazione nuova passa
/// dalla cartella d'ingresso del servizio, senza UAC). Spento resta spento: il profilo nuovo vale dalla prossima accensione.
/// Dove è installato marshmelloVPN la riconferma non si fa proprio: la fa lui (marshmelloVPN 2.8.0).
/// </summary>
public static class VpnReconfirmTunnel
{
    /// <summary>Restituisce la riga per l'utente ("" = niente da dire).</summary>
    /// <exception cref="VpnException">Il tunnel non si è riacceso.</exception>
    /// <exception cref="ArgumentException">Il profilo salvato non è una configurazione valida.</exception>
    /// <exception cref="InvalidOperationException">La chiave privata non si decifra.</exception>
    public static string Apply(VpnReconfirmResult result, IWireGuardTunnel tunnel)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(tunnel);
        if (!result.TunnelChanged || result.Profile is not { } profile)
            return "";
        if (tunnel.Stato is not (TunnelState.Acceso or TunnelState.InAvvio))
            return "";
        var config = profile.ToConfig();
        tunnel.Spegni();
        tunnel.Accendi(config);
        return "VPN aggiornata: il server ha dato a questo PC l'indirizzo " + result.PcAddress + ".";
    }
}
