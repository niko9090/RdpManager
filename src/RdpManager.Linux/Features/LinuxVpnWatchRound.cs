using System.ComponentModel;
using RdpManager.Core;
using RdpManager.Platform.Linux;

namespace RdpManager.Linux.Features;

/// <summary>
/// Un giro del controllo della VPN (il timer della finestra principale, ogni 5 o 60 s): prima la riconferma del profilo, poi
/// il supervisore del tunnel e il recupero della chiave, ognuno col suo blocco di errori. La riconferma non dipende dal
/// tunnel e serve proprio quando il tunnel non porta niente: un PC tolto dal server per inattività non ha più handshake, né
/// in UDP, né nella LAN, né via HTTPS. Un supervisore che fallisce a ogni giro non la deve fermare.
/// </summary>
/// <param name="auto">Il supervisore del tunnel.</param>
/// <param name="tunnel">Il tunnel, letto a ogni giro (per riaccenderlo dopo una riconferma con un indirizzo nuovo).</param>
/// <param name="reconfirm">La riconferma; null = nessuna.</param>
/// <param name="recovery">Il recupero della chiave; null = nessuno.</param>
/// <param name="notice">Gli avvisi per l'utente.</param>
/// <param name="log">Le righe per il registro.</param>
internal sealed class LinuxVpnWatchRound(LinuxVpnAutoConnector auto, Func<LinuxWireGuard> tunnel, VpnReconfirm? reconfirm,
    LinuxVpnKeyRecovery? recovery, Action<string> notice, Action<string> log)
{
    /// <summary>Un giro. Restituisce fra quanto rifarlo: quello che chiede il supervisore, 5 s dopo una riaccensione.</summary>
    public async Task<TimeSpan> RunAsync(CancellationToken ct = default)
    {
        var reapplied = false;
        if (reconfirm is not null)
        {
            try
            {
                if (await reconfirm.TickAsync(ct) is { TunnelChanged: true } moved)
                {
                    reapplied = true; // il tunnel riparte col profilo nuovo: il supervisore lo guarda fra 5 s
                    if (await VpnViewModel.ApplyReconfirmAsync(moved, tunnel(), ct) is { Length: > 0 } changed)
                        notice(changed);
                }
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested)
                    return auto.NextCheck;
            }
            catch (Exception ex) when (Expected(ex))
            {
                log("VPN: riconferma del profilo non riuscita: " + ex.Message);
            }
        }

        try
        {
            if (await auto.TickAsync(ct) is { Length: > 0 } line)
                notice(line);
            if (recovery is not null && await recovery.TickAsync(ct) is { Length: > 0 } recovered)
                log(recovered);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (Expected(ex))
        {
            log("VPN automatica non riuscita: " + ex.Message);
        }
        return reapplied ? LinuxVpnAutoConnector.FastCheck : auto.NextCheck;
    }

    /// <summary>Gli errori che finiscono nel registro (per esempio un endpoint IPv6 senza parentesi: UriFormatException).</summary>
    private static bool Expected(Exception ex)
        => ex is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException or Win32Exception
            or FormatException;
}
