using System.Diagnostics;
using RdpManager.Core;

namespace RdpManager.UI;

/// <summary>
/// File in arrivo dagli altri PC dell'account: controllo ogni 30 secondi e ricezione da sola, senza domande, nella cartella
/// delle impostazioni o in quella dei download (<see cref="VpnFileModel.ReceiveFolder"/>), con la Plancia chiusa e anche
/// con la finestra nell'area di notifica. Si vede solo un fumetto a file arrivato, «Ricevuto … da …», che col clic apre la
/// cartella. Chi non vuole un file lo rifiuta dalla Plancia, in «Trasferimenti».
/// I messaggi di testo di marshmelloVPN (….mvpn.txt, fino a 64 KB) si scaricano e se ne mostra il testo (col programma
/// bloccato dal PIN aspettano lo sblocco). I file passano dai trasferimenti a pezzi (<see cref="VpnTransferManager"/>), che
/// riprendono dopo un riavvio; l'avanzamento è nella Plancia, in «Trasferimenti».
/// </summary>
public sealed partial class MainForm
{
    private IncomingFilesCoordinator _incomingFiles = null!;
    private readonly System.Windows.Forms.Timer _filesTimer = new() { Interval = VpnDashboardModel.RefreshSeconds * 1000 };
    private VpnTransferManager _transfers = null!;

    /// <summary>Il file dell'ultimo fumetto «Ricevuto…» dell'icona nell'area di notifica: il clic apre la sua cartella.</summary>
    private string? _balloonFolder;

    /// <summary>Icona solo per il fumetto «Ricevuto…» quando quella dell'area di notifica è spenta nelle impostazioni.</summary>
    private NotifyIcon? _receivedIcon;

    internal VpnTransferManager Transfers => _transfers;

    /// <summary>Per le prove: al posto del fumetto riceve titolo e percorso del file arrivato.</summary>
    internal Action<string, string>? FileReceivedForTests { get; set; }

    /// <summary>Per le prove: un giro del controllo dei file in arrivo, come quello del timer.</summary>
    internal Task CheckIncomingFilesForTests() => _incomingFiles.CheckAsync(_shutdownCts.Token);

    private void InitFileTransfer()
    {
        _transfers = new VpnTransferManager(new VpnFileServer(_sync), parallel: () => _doc.Settings.FileTransferParts);
        _transfers.Notice += (_, text) => OnUiThread(() =>
        {
            ShowNotice(text);
            _vpnDashboard?.ShowTransferNotice(text);
        });
        _transfers.Received += (t, path) => OnUiThread(() =>
        {
            var title = VpnFileModel.ReceivedTitle(t.Name, t.Peer);
            _vpnDashboard?.ShowTransferNotice(title);
            ShowFileReceived(title, path);
        });
        _incomingFiles = new IncomingFilesCoordinator(
            () => _sync.SignedIn && !IsDisposed,
            ct => _sync.GetIncomingFilesAsync(ct),
            () => VpnFileModel.ReceiveFolder(_doc.Settings.ReceivedFilesFolder),
            (file, folder) =>
            {
                _transfers.Receive(file, folder);
                return Task.CompletedTask;
            },
            text => { if (!IsDisposed) ShowNotice(text); },
            accept: (file, folder, ct) => _sync.AcceptIncomingFileAsync(file, folder, ct),
            showText: (file, text, _) =>
            {
                if (!IsDisposed)
                    VpnTextMessageForm.ShowText(Visible ? this : null, file, text);
                return Task.CompletedTask;
            },
            known: id => _transfers.Knows(id),
            textLater: () => _locked);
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
            CloseReceivedIcon();
        };
    }

    /// <summary>Gli eventi dei trasferimenti arrivano da altri thread: si passa a quello della finestra.</summary>
    private void OnUiThread(Action action)
    {
        if (IsDisposed || !IsHandleCreated)
            return;
        try
        {
            BeginInvoke(() =>
            {
                if (!IsDisposed)
                    action();
            });
        }
        catch (InvalidOperationException)
        {
            // finestra in chiusura
        }
    }

    /// <summary>
    /// L'unico avviso di un file arrivato: il fumetto dell'icona nell'area di notifica (su Windows 10 e 11 una notifica),
    /// anche con la finestra nascosta. Col clic si apre la cartella col file selezionato. Senza l'icona (spenta nelle
    /// impostazioni) se ne mostra una solo per il fumetto, che poi sparisce.
    /// </summary>
    private void ShowFileReceived(string title, string path)
    {
        if (FileReceivedForTests is { } test)
        {
            test(title, path);
            return;
        }
        var text = VpnFileModel.ReceivedText(path);
        if (_tray is { } tray)
        {
            _balloonOpensWindow = false;
            _balloonFolder = path;
            tray.ShowBalloonTip(8000, title, text, ToolTipIcon.Info);
            return;
        }
        CloseReceivedIcon();
        var icon = new NotifyIcon { Icon = Icon, Text = "RdpManager", Visible = true };
        var timer = new System.Windows.Forms.Timer { Interval = 30_000 };
        void Close()
        {
            timer.Dispose();
            if (ReferenceEquals(_receivedIcon, icon))
                CloseReceivedIcon();
        }
        icon.BalloonTipClicked += (_, _) =>
        {
            Close();
            OpenReceivedFile(path);
        };
        icon.BalloonTipClosed += (_, _) => Close();
        timer.Tick += (_, _) => Close();
        _receivedIcon = icon;
        timer.Start();
        icon.ShowBalloonTip(8000, title, text, ToolTipIcon.Info);
    }

    private void CloseReceivedIcon()
    {
        if (_receivedIcon is not { } icon)
            return;
        _receivedIcon = null;
        icon.Visible = false;
        icon.Dispose();
    }

    /// <summary>Apre la cartella del file arrivato, col file selezionato (o la cartella sola, se il file è stato spostato).</summary>
    internal static void OpenReceivedFile(string path)
    {
        try
        {
            var psi = File.Exists(path)
                ? new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"")
                : new ProcessStartInfo(Path.GetDirectoryName(path) ?? path) { UseShellExecute = true };
            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            AppLog.Default?.Info("File: non riesco ad aprire la cartella di " + path + ": " + ex.Message);
        }
    }
}
