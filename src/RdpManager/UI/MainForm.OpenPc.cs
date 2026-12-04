using RdpManager.Core;

namespace RdpManager.UI;

/// <summary>
/// «Desktop remoto» dalla plancia di marshmelloVPN (<c>RdpManager.exe --apri-pc &lt;nome&gt; &lt;indirizzo&gt;</c>): il PC si apre
/// in una scheda con la connessione salvata per quell'indirizzo (credenziali comprese) o con una temporanea, come dalla
/// Plancia di RdpManager. Arriva dalla riga di comando (<see cref="PendingOpenPc"/>) o dalla pipe dei comandi
/// (<see cref="RequestOpenPc"/>) e non si perde: aspetta che la finestra sia visibile, il PIN sbloccato e nessun dialogo aperto.
/// </summary>
public sealed partial class MainForm
{
    private readonly System.Windows.Forms.Timer _openPcRetry = new() { Interval = 1000 };
    private bool _shownOnce;

    /// <summary>PC da aprire appena la finestra è pronta (impostato da Program con «--apri-pc», o dalla pipe prima che sia visibile).</summary>
    internal OpenPcRequest? PendingOpenPc { get; set; }

    private void InitOpenPc()
    {
        _openPcRetry.Tick += (_, _) => RunPendingOpenPc();
        // BeginInvoke: dopo gli altri gestori di Shown (schermata del PIN compresa), come il file di configurazione.
        Shown += (_, _) =>
        {
            _shownOnce = true;
            BeginInvoke(RunPendingOpenPc);
        };
        FormClosed += (_, _) => _openPcRetry.Dispose();
    }

    /// <summary>
    /// Comincia ad ascoltare la pipe dei comandi (da Program, solo l'istanza normale); null se un'altra istanza la tiene già.
    /// Va chiamato sul thread dell'interfaccia: le richieste arrivano su un thread in sottofondo e passano a questo con
    /// BeginInvoke sul controllo di smistamento del thread, che esiste già prima che la finestra sia visibile.
    /// </summary>
    internal CommandPipeServer? StartCommandPipe(string pipeName)
    {
        // Contesto creato apposta, non SynchronizationContext.Current: Windows Forms lo rimette al contesto base alla fine
        // di ogni ciclo di messaggi annidato (DoEvents, MessageBox) e allora Post finirebbe su un thread qualsiasi.
        // Niente Dispose: chiuderebbe il controllo di smistamento del thread, che è condiviso.
        var ui = new WindowsFormsSynchronizationContext();
        return CommandPipeServer.TryStart(pipeName,
            request => ui.Post(_ => RequestOpenPc(request.Name, request.Address), null),
            msg => AppLog.Default?.Info(msg));
    }

    /// <summary>
    /// Comando arrivato dalla pipe (già sul thread dell'interfaccia): RdpManager viene in primo piano anche se minimizzato o
    /// nell'area di notifica (bloccato: la schermata del PIN) e il PC si apre appena possibile.
    /// </summary>
    internal void RequestOpenPc(string name, string address)
    {
        if (IsDisposed || _shutdownInProgress)
            return;
        // Sicurezza: mai toccare la finestra da un altro thread.
        if (IsHandleCreated && InvokeRequired)
        {
            BeginInvoke(() => RequestOpenPc(name, address));
            return;
        }
        AppLog.Default?.Info($"Richiesta di aprire {name} ({address}) dalla plancia di marshmelloVPN");
        PendingOpenPc = new OpenPcRequest(name, address);
        if (!_shownOnce)
            return; // finestra non ancora visibile: ci pensa Shown
        // Minimizzata: torna com'era prima (anche ingrandita); RestoreFromTray la rimetterebbe a dimensione normale.
        if (!_locked && IsHandleCreated && WindowState == FormWindowState.Minimized)
            NativeMethods.ShowWindow(Handle, NativeMethods.SW_RESTORE);
        RestoreFromTray();
        RunPendingOpenPc();
    }

    /// <summary>Apre il PC in attesa se la finestra è pronta; bloccata aspetta lo sblocco (Unlock), con un dialogo aperto riprova fra un secondo.</summary>
    private void RunPendingOpenPc()
    {
        if (IsDisposed)
            return;
        _openPcRetry.Stop();
        if (PendingOpenPc is not { } pc || _shutdownInProgress || !_shownOnce || _locked)
            return;
        if (!Visible || !IsHandleCreated || !NativeMethods.IsWindowEnabled(Handle))
        {
            _openPcRetry.Start();
            return;
        }
        PendingOpenPc = null;
        OpenVpnDashboardPc(pc.Name, pc.Address);
    }
}
