using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace RdpManager.Vpn;

/// <summary>
/// Windows, VPN integrata: il giro del controllo della VPN (ogni 60 s, finestra principale). Prima la riconferma del profilo,
/// poi il ricollegamento del tunnel, ognuno col suo blocco di errori. La riconferma non dipende dal tunnel e serve proprio
/// quando il tunnel non porta niente (un PC tolto dal server per inattività non ha più handshake): un errore del
/// ricollegamento, anche a ogni giro, non la deve fermare, e nemmeno il contrario.
/// </summary>
internal static class VpnWatchRound
{
    /// <param name="reconfirm">La riconferma (si occupa lei dei suoi errori; qui solo quelli che le sfuggono).</param>
    /// <param name="reconnect">Il ricollegamento del tunnel.</param>
    /// <param name="log">Le righe per il registro.</param>
    public static async Task RunAsync(Func<Task> reconfirm, Func<Task> reconnect, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(reconfirm);
        ArgumentNullException.ThrowIfNull(reconnect);
        ArgumentNullException.ThrowIfNull(log);
        try
        {
            await reconfirm();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (Expected(ex))
        {
            log("VPN: riconferma del profilo non riuscita: " + ex.Message);
        }

        try
        {
            await reconnect();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (Expected(ex))
        {
            log("Controllo periodico della VPN non riuscito: " + ex.Message);
        }
    }

    /// <summary>Gli errori che finiscono nel registro: anche quelli di Windows (servizio, driver) e della chiave cifrata.</summary>
    private static bool Expected(Exception ex)
        => ex is VpnException or ExternalException or ArgumentException or InvalidOperationException or IOException
            or UnauthorizedAccessException or FormatException or CryptographicException;
}
