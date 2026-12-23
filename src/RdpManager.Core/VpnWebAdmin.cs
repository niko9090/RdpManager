using System.Net;

namespace RdpManager.Core;

/// <summary>Apre un indirizzo nel browser del sistema (Windows: la shell; Linux: xdg-open). Falso se non è stato possibile.</summary>
public interface IUrlOpener
{
    bool OpenUrl(string url);
}

/// <summary>La risposta di <c>POST /v1/web/link</c>: il percorso da aprire (relativo al server) e quanto vale.</summary>
public sealed record VpnWebLink(string Path, int ExpiresInSeconds);

public enum VpnWebAdminOutcome
{
    /// <summary>La plancia web è aperta nel browser, con l'accesso già fatto.</summary>
    Opened,

    /// <summary>Server più vecchio della 1.5.0: aperta la pagina di accesso della plancia web.</summary>
    OldServer,

    /// <summary>Niente browser: il messaggio dice perché.</summary>
    Failed,
}

/// <summary>Com'è andata «Amministrazione»: il messaggio è per l'utente (mai con l'indirizzo, che contiene il codice).</summary>
public sealed record VpnWebAdminResult(VpnWebAdminOutcome Outcome, string Message)
{
    public bool IsError => Outcome == VpnWebAdminOutcome.Failed;
}

/// <summary>
/// «Amministrazione» nella Plancia (Windows e Linux): apre nel browser la plancia web del server (<c>/vpn</c>) con
/// l'accesso già fatto, con l'account dell'app. L'app chiede un codice monouso (<c>POST /v1/web/link</c>) e apre
/// «indirizzo del server + percorso». Le interfacce mostrano solo il pulsante e il messaggio: la logica è qui.
/// </summary>
public static class VpnWebAdmin
{
    public const string ButtonText = "Amministrazione";
    public const string SignedInHint = "Apre nel browser la plancia web del server, con l'accesso già fatto";
    public const string SignedOutHint = "Accedi all'account per aprire l'amministrazione";
    /// <summary>Il suggerimento del pulsante spento perché la VPN è spenta: la plancia web si apre solo dalla VPN.</summary>
    public const string VpnOffHint = "Si apre solo con la VPN accesa";
    /// <summary>«Amministrazione» premuto senza una scheda di questo PC nella VPN: non si apre niente.</summary>
    public const string VpnOffMessage = "La plancia web si apre solo con la VPN accesa.";
    public const string OpenedMessage = "Plancia web aperta nel browser.";
    public const string OldServerMessage = "Il server è vecchio: accedi con utente e password";
    public const string UnreachableMessage = "Non riesco a raggiungere il server: riprova fra poco";
    public const string NoBrowserMessage = "Non riesco ad aprire il browser: riprova, oppure apri a mano la plancia web del server.";
    public const string AuthMessage = "L'accesso all'account non è più valido: rifai l'accesso da «Account e sincronizzazione».";

    /// <summary>Il suggerimento del pulsante: senza account spiega perché è spento.</summary>
    public static string Hint(bool signedIn) => signedIn ? SignedInHint : SignedOutHint;

    /// <summary>
    /// Il suggerimento del pulsante nella Plancia: senza account o senza VPN (<paramref name="vpnUp"/>, guardata dal vivo)
    /// dice perché è spento.
    /// </summary>
    public static string Hint(bool signedIn, bool vpnUp) => !signedIn ? SignedOutHint : !vpnUp ? VpnOffHint : SignedInHint;

    /// <summary>
    /// Il pulsante si usa con l'account e con una scheda di questo PC nella VPN, guardata dal vivo
    /// (<see cref="SyncService.VpnUp"/>), non dall'ultimo elenco: il tunnel può essere caduto dopo. La pagina si apre
    /// sull'indirizzo interno del server, in HTTP: fuori dal tunnel password e cookie andrebbero in chiaro.
    /// </summary>
    public static bool CanOpen(bool signedIn, bool vpnUp) => signedIn && vpnUp;

    /// <summary>Indirizzo del server dell'account (normalizzato, senza barra finale) più il percorso, che comincia con «/».</summary>
    public static string PageUrl(string serverUrl, string path) => SyncHttp.NormalizeUrl(serverUrl).TrimEnd('/') + path;

    /// <param name="serverUrl">Indirizzo del server dell'account; null o vuoto = nessun account.</param>
    /// <param name="vpnUp">Una scheda di questo PC è nella VPN, adesso: senza, non si chiede il codice e non si apre niente.</param>
    /// <param name="link">Chiede il codice al server (con il rinnovo del token su 401) e dà l'indirizzo completo da aprire.</param>
    /// <param name="log">Una riga per volta, mai con l'indirizzo o il codice.</param>
    public static async Task<VpnWebAdminResult> OpenAsync(string? serverUrl, Func<bool> vpnUp, Func<CancellationToken, Task<string>> link,
        IUrlOpener opener, Action<string> log, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
            return Fail(log, "Amministrazione: nessun account", SignedOutHint);
        if (!vpnUp())
            return Fail(log, "Amministrazione: nessuna scheda di questo PC nella VPN, la plancia web non si apre", VpnOffMessage);

        string url;
        try
        {
            url = await link(ct);
        }
        catch (SyncServerException ex) when (ex.Status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            // Server più vecchio della 1.5.0: la pagina di accesso della plancia web, con utente e password.
            if (!opener.OpenUrl(PageUrl(serverUrl, "/vpn")))
                return Fail(log, "Amministrazione: server senza collegamento diretto, il browser non si è aperto", NoBrowserMessage);
            log("Amministrazione: il server è più vecchio della 1.5.0, aperta la pagina di accesso della plancia web");
            return new VpnWebAdminResult(VpnWebAdminOutcome.OldServer, OldServerMessage);
        }
        catch (SyncUnreachableException)
        {
            return Fail(log, "Amministrazione: il server non risponde", UnreachableMessage);
        }
        catch (SyncServerException ex) when ((int)ex.Status >= 500)
        {
            return Fail(log, $"Amministrazione: errore del server ({(int)ex.Status})", UnreachableMessage);
        }
        catch (SyncServerException ex) when (ex.Status == HttpStatusCode.Unauthorized)
        {
            // Password salvata non più valida (cambiata o rifiutata): il suo messaggio dice cosa fare.
            return Fail(log, "Amministrazione: accesso all'account rifiutato",
                ex.Code is "password_changed" or "invalid_credentials" ? ex.Message : AuthMessage);
        }
        catch (SyncServerException ex)
        {
            return Fail(log, $"Amministrazione: il server ha risposto {(int)ex.Status} {ex.Code}", "Il server ha risposto con un errore: " + ex.Message);
        }
        catch (InvalidOperationException)
        {
            return Fail(log, "Amministrazione: nessun account", SignedOutHint);
        }

        if (!opener.OpenUrl(url))
            return Fail(log, "Amministrazione: il browser non si è aperto", NoBrowserMessage);
        log("Amministrazione: plancia web aperta nel browser");
        return new VpnWebAdminResult(VpnWebAdminOutcome.Opened, OpenedMessage);
    }

    private static VpnWebAdminResult Fail(Action<string> log, string line, string message)
    {
        log(line);
        return new VpnWebAdminResult(VpnWebAdminOutcome.Failed, message);
    }
}
