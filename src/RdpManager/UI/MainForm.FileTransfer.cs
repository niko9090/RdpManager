using RdpManager.Core;

namespace RdpManager.UI;

/// <summary>
/// File in arrivo dagli altri PC dell'account: controllo ogni 30 secondi, avviso con «Accetta» e «Rifiuta». I messaggi di
/// testo di marshmelloVPN (….mvpn.txt, fino a 64 KB) non chiedono niente: si scaricano e se ne mostra il testo.
/// I file accettati e quelli inviati dalla Plancia passano dai trasferimenti a pezzi (<see cref="VpnTransferManager"/>), che
/// continuano anche a Plancia chiusa e riprendono dopo un riavvio; l'avanzamento è nella Plancia, in «Trasferimenti».
/// </summary>
public sealed partial class MainForm
{
    private IncomingFilesCoordinator _incomingFiles = null!;
    private readonly System.Windows.Forms.Timer _filesTimer = new() { Interval = VpnDashboardModel.RefreshSeconds * 1000 };
    private VpnTransferManager _transfers = null!;

    internal VpnTransferManager Transfers => _transfers;

    private void InitFileTransfer()
    {
        _transfers = new VpnTransferManager(new VpnFileServer(_sync), parallel: () => _doc.Settings.FileTransferParts);
        _transfers.Notice += (_, text) =>
        {
            if (IsDisposed || !IsHandleCreated)
                return;
            try
            {
                BeginInvoke(() =>
                {
                    if (IsDisposed)
                        return;
                    ShowNotice(text);
                    _vpnDashboard?.ShowTransferNotice(text);
                });
            }
            catch (InvalidOperationException)
            {
                // finestra in chiusura
            }
        };
        _incomingFiles = new IncomingFilesCoordinator(
            () => _sync.SignedIn && !_locked && !IsDisposed,
            ct => _sync.GetIncomingFilesAsync(ct),
            (file, _) => Task.FromResult(IncomingFileForm.Ask(Visible ? this : null, file)),
            (file, folder, ct) => _sync.AcceptIncomingFileAsync(file, folder, ct),
            (file, ct) => _sync.RejectIncomingFileAsync(file, ct),
            text => { if (!IsDisposed) ShowNotice(text); },
            showText: (file, text, _) =>
            {
                if (!IsDisposed)
                    VpnTextMessageForm.ShowText(Visible ? this : null, file, text);
                return Task.CompletedTask;
            },
            receive: (file, folder) =>
            {
                _transfers.Receive(file, folder);
                if (!IsDisposed)
                    ShowNotice(VpnTransferText.ReceiveStarted(file));
                return Task.CompletedTask;
            },
            known: id => _transfers.Knows(id));
        _filesTimer.Tick += async (_, _) =>
        {
            if (_shutdownCts.IsCancellationRequested)
                return;
            await _incomingFiles.CheckAsync(_shutdownCts.Token);
        };
        if (_autoSync)
        {
            _filesTimer.Start();
            _transfers.Load(); // quelli lasciati a metà: ripartono da soli, tranne quelli messi in pausa
        }
        FormClosed += (_, _) =>
        {
            _filesTimer.Dispose();
            _transfers.Dispose(); // lo stato è salvato: al prossimo avvio si riprende
        };
    }
}
