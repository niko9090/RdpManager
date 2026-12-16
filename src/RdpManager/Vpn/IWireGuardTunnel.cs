using RdpManager.Core;

namespace RdpManager.Vpn;

public enum TunnelState
{
    Spento,
    InAvvio,
    Acceso,
    InArresto,
    Errore,
}

/// <summary>Errore nell'accendere o spegnere il tunnel (messaggio già leggibile dall'utente).</summary>
public class VpnException(string message) : Exception(message);

/// <summary>La richiesta di amministratore (UAC) è stata rifiutata o annullata.</summary>
public sealed class VpnElevationDeclinedException(string message) : VpnException(message);

/// <summary>Il tunnel WireGuard di RdpManager.</summary>
public interface IWireGuardTunnel
{
    /// <summary>Stato attuale, riletto ogni volta.</summary>
    TunnelState Stato { get; }

    /// <summary>Accende il tunnel con la configurazione data (che deve essere valida). Se è già acceso o in avvio non fa nulla.</summary>
    /// <exception cref="ArgumentException">Configurazione non valida.</exception>
    /// <exception cref="VpnException">Accensione non riuscita o rifiutata (per esempio UAC annullato).</exception>
    void Accendi(WireGuardConfig config);

    /// <summary>Spegne il tunnel. Se è già spento non fa nulla.</summary>
    void Spegni();

    /// <summary>Ultimo stato scritto dal servizio (handshake, byte); null se spento o non ancora disponibile.</summary>
    VpnStatus? Dettagli => null;
}

/// <summary>Chi esegue un'azione con i diritti di amministratore (nella versione vera: RdpManager.exe con elevazione UAC).</summary>
public interface IVpnElevator
{
    /// <summary>Esegue RdpManager.exe con gli argomenti dati, elevato, e aspetta; restituisce il codice di uscita.</summary>
    int RunHelper(IReadOnlyList<string> args);
}

/// <summary>Controllo del servizio del tunnel senza diritti di amministratore (il servizio ne dà i permessi agli utenti).</summary>
public interface IVpnServiceControl
{
    TunnelState Query(string serviceName);
    bool Exists(string serviceName);
    /// <exception cref="InvalidOperationException">Il gestore dei servizi rifiuta (per esempio permessi mancanti).</exception>
    void Start(string serviceName);
    /// <summary>
    /// Avvia il servizio passandogli degli argomenti (arrivano a ServiceMain, come <c>sc start nome arg</c>). Se il servizio
    /// è già avviato Windows non li consegna: chi chiama deve prima fermarlo.
    /// </summary>
    /// <exception cref="InvalidOperationException">Il gestore dei servizi rifiuta o il servizio è già avviato.</exception>
    void Start(string serviceName, IReadOnlyList<string> args) => throw new NotSupportedException("Avvio con argomenti non disponibile.");
    /// <exception cref="InvalidOperationException">Il gestore dei servizi rifiuta.</exception>
    void Stop(string serviceName);
}

/// <summary>Gestione del servizio Windows del tunnel (creare e cancellare richiede amministratore: la chiama solo l'assistente elevato).</summary>
public interface IServiceManager : IVpnServiceControl
{
    void Create(string serviceName, string displayName, string binaryPathWithArgs);
    /// <summary>Permette agli utenti locali di avviare e fermare il servizio (e leggerne lo stato) senza UAC.</summary>
    void GrantUserControl(string serviceName);
    /// <summary>
    /// Se il servizio si ferma per un errore (processo finito senza dire «fermato»), Windows lo riavvia: dopo 5 s, 30 s, poi
    /// ogni 60 s; il conto si azzera dopo 24 ore senza errori. Come il servizio di marshmelloVPN.
    /// </summary>
    void SetRestartOnFailure(string serviceName);
    void Delete(string serviceName);
}
