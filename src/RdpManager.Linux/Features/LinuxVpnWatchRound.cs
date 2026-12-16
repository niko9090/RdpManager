using System.ComponentModel;
using RdpManager.Core;
using RdpManager.Platform.Linux;

namespace RdpManager.Linux.Features;

/// <summary>
/// Un giro del controllo della VPN (il timer della finestra principale, ogni 5 o 60 s): prima la riconferma del profilo, poi
/// il supervisore del tunnel, il recupero della chiave e, finché manca, la richiesta del primo profilo. Ogni parte ha il suo
/// blocco di errori: un errore in una, anche inatteso, finisce nel registro e non salta le altre. La riconferma non dipende
/// dal tunnel e serve proprio quando il tunnel non porta niente: un PC tolto dal server per inattività non ha più
/// handshake, né in UDP, né nella LAN, né via HTTPS. Un supervisore che fallisce a ogni giro non la deve fermare.
/// </summary>
/// <param name="auto">Il supervisore del tunnel.</param>
/// <param name="tunnel">Il tunnel, letto a ogni giro (per riaccenderlo dopo una riconferma con un indirizzo nuovo).</param>
/// <param name="reconfirm">La riconferma; null = nessuna.</param>
/// <param name="recovery">Il recupero della chiave; null = nessuno.</param>
/// <param name="notice">Gli avvisi per l'utente.</param>
/// <param name="log">Le righe per il registro.</param>
/// <param name="provision">
/// La richiesta del primo profilo di questo PC (null = nessuna): restituisce la riga da mostrare, "" se non c'era niente da
/// fare (profilo già presente, nessun accesso all'account). Si chiama al massimo ogni <see cref="ProvisionEvery"/>, la prima
/// volta un intervallo dopo il primo giro (all'avvio la chiede già l'avvio stesso).
/// </param>
/// <param name="utcNow">L'orologio (prove: uno finto).</param>
internal sealed class LinuxVpnWatchRound(LinuxVpnAutoConnector auto, Func<LinuxWireGuard> tunnel, VpnReconfirm? reconfirm,
    LinuxVpnKeyRecovery? recovery, Action<string> notice, Action<string> log,
    Func<CancellationToken, Task<string>>? provision = null, Func<DateTime>? utcNow = null)
{
    /// <summary>Senza profilo, la richiesta al server si ripete così spesso.</summary>
    public static readonly TimeSpan ProvisionEvery = TimeSpan.FromMinutes(15);

    /// <summary>Lo stesso errore della stessa parte si scrive nel registro al massimo una volta ogni tanto.</summary>
    public static readonly TimeSpan SameErrorGap = TimeSpan.FromMinutes(15);

    private readonly Func<DateTime> _now = utcNow ?? (() => DateTime.UtcNow);
    private readonly Dictionary<string, (string Line, DateTime At)> _lastError = new(StringComparer.Ordinal);
    private DateTime? _lastProvision;

    /// <summary>Un giro. Restituisce fra quanto rifarlo: quello che chiede il supervisore, 5 s dopo una riaccensione.</summary>
    public async Task<TimeSpan> RunAsync(CancellationToken ct = default)
    {
        var reapplied = false;
        if (reconfirm is not null)
        {
            var going = await StepAsync("VPN: riconferma del profilo non riuscita: ", async () =>
            {
                if (await reconfirm.TickAsync(ct) is { TunnelChanged: true } moved)
                {
                    reapplied = true; // il tunnel riparte col profilo nuovo: il supervisore lo guarda fra 5 s
                    if (await VpnViewModel.ApplyReconfirmAsync(moved, tunnel(), ct, auto) is { Length: > 0 } changed)
                        notice(changed);
                }
            }, ct);
            if (!going)
                return auto.NextCheck;
        }

        if (!await StepAsync("VPN automatica non riuscita: ", async () =>
            {
                if (await auto.TickAsync(ct) is { Length: > 0 } line)
                    notice(line);
            }, ct))
            return auto.NextCheck;

        if (recovery is not null && !await StepAsync("VPN: recupero della chiave non riuscito: ", async () =>
            {
                if (await recovery.TickAsync(ct) is { Length: > 0 } recovered)
                    log(recovered);
            }, ct))
            return auto.NextCheck;

        if (provision is not null)
        {
            var now = _now();
            _lastProvision ??= now;
            if (now - _lastProvision.Value >= ProvisionEvery)
            {
                _lastProvision = now;
                await StepAsync("VPN: richiesta del profilo non riuscita: ", async () =>
                {
                    if (await provision(ct) is { Length: > 0 } line)
                        notice(line);
                }, ct);
            }
        }
        return reapplied ? LinuxVpnAutoConnector.FastCheck : auto.NextCheck;
    }

    /// <summary>
    /// Una parte del giro, con tutti i suoi errori nel registro (gli inattesi col tipo). Falso solo all'arresto del
    /// programma: allora il giro finisce lì.
    /// </summary>
    private async Task<bool> StepAsync(string prefix, Func<Task> step, CancellationToken ct)
    {
        try
        {
            await step();
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Report(prefix, ex);
            return true;
        }
    }

    /// <summary>Lo stesso errore della stessa parte una volta ogni <see cref="SameErrorGap"/>; uno diverso subito.</summary>
    private void Report(string prefix, Exception ex)
    {
        var line = prefix + ex.Message + (Expected(ex) ? "" : " (errore inatteso: " + ex.GetType().Name + ")");
        var now = _now();
        if (_lastError.TryGetValue(prefix, out var last) && last.Line == line && now - last.At < SameErrorGap)
            return;
        _lastError[prefix] = (line, now);
        log(line);
    }

    /// <summary>Gli errori previsti (per esempio un endpoint IPv6 senza parentesi: UriFormatException).</summary>
    private static bool Expected(Exception ex)
        => ex is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException or Win32Exception
            or FormatException;
}
