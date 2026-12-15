using RdpManager.Core;
using RdpManager.UI;
using RdpManager.Vpn;

namespace RdpManager;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        PlatformInit.Register();
        var programData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RdpManager");
        // «--vpn-service <nome>»: questo processo è il servizio del tunnel WireGuard (wireguard-nt); nessuna interfaccia.
        if (VpnServiceArgs.TryParse(args, out var tunnelName))
        {
            Environment.Exit(VpnServiceHost.Run(tunnelName, programData));
            return;
        }
        // «--vpn-migra»: lanciato come SYSTEM dal servizio (avviato con «--migra»): passaggio a marshmelloVPN. Nessun altro argomento.
        if (VpnMigrateCommand.IsMigrateMode(args))
        {
            Environment.Exit(VpnMigrateCommand.Run(programData));
            return;
        }
        // «--vpn-helper su|giu|rimuovi …»: assistente elevato (UAC) che registra, ferma o rimuove il servizio del tunnel.
        if (VpnHelper.IsHelperMode(args))
        {
            var helper = new VpnHelper(new ScServiceManager(), programData, Environment.ProcessPath ?? Application.ExecutablePath);
            Environment.Exit(helper.Run(args));
            return;
        }
        // «--esegui-installer <installer> <argomenti>»: avviato con UAC, esegue un installer con la cartella temporanea accanto
        // (un processo elevato non riceve TMP e TEMP da chi lo avvia; su alcuni PC da %TEMP% non si può eseguire).
        if (ElevatedInstallerCommand.IsMode(args))
        {
            Environment.Exit(ElevatedInstallerCommand.Run(args));
            return;
        }
        ApplicationConfiguration.Initialize();
        // «--aggiorna …»: questa è la copia di riserva avviata come programma di aggiornamento (vedi UpdateRunner); la sua
        // finestra ha l'aspetto della finestra principale appena chiusa (argomento facoltativo «--finestra»).
        if (UpdateJob.IsUpdateMode(args))
        {
            UpdateRunnerWindow.RunUpdate(args);
            return;
        }
        // «--dati <file>»: un elenco di connessioni diverso da quello predefinito (prove, PC condivisi).
        int i = Array.FindIndex(args, a => a.Equals("--dati", StringComparison.OrdinalIgnoreCase));
        bool otherData = i >= 0 && i + 1 < args.Length;
        // «--apri-pc <nome> <indirizzo>» (Desktop remoto dalla plancia di marshmelloVPN): se un RdpManager è già aperto
        // nella stessa sessione, il comando va a lui e questo processo esce subito, senza finestre. Con «--dati» no: il PC
        // si apre in questa istanza, con il suo elenco.
        OpenPcRequest? openPc = OpenPcCommand.TryParse(args, out var pcName, out var pcAddress) ? new OpenPcRequest(pcName, pcAddress) : null;
        if (openPc is not null && !otherData && CommandPipe.TrySend(CommandPipe.DefaultName(), openPc))
            return;
        AppLog.Default = new AppLog(AppLog.DefaultDirectory);
        AppLog.Default.Info($"Avvio di RdpManager {AppInfo.VersionText} ({(InstallLocation.IsPortable(Application.ExecutablePath) ? "portatile" : "installato")})");
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        // Rete di sicurezza: ogni eccezione non gestita (interfaccia, altri thread, attività) va in crash.log con lo stack
        // completo; l'interfaccia continua e l'utente è avvisato (al più ogni 30 secondi, mai finestre a raffica).
        var crash = CrashLog.Default = new CrashLog(AppLog.DefaultDirectory);
        crash.Attach(ex => MessageBox.Show(
            "Si è verificato un errore imprevisto, ma RdpManager continua a funzionare.\n\n" + ex.Message +
            "\n\nI dettagli sono in " + crash.CurrentPath, "RdpManager", MessageBoxButtons.OK, MessageBoxIcon.Warning));
        Application.ThreadException += (_, e) => crash.UiHandler(e.Exception);
        Application.ApplicationExit += (_, _) => AppLog.Default?.Info("Uscita da RdpManager");
        var form = otherData
            ? new MainForm(new ConnectionStore(Path.GetFullPath(args[i + 1])), checkUpdatesOnStartup: true, backgroundChecks: true)
            : new MainForm();
        // «--aggiornamento-fallito <messaggio>»: riaperta dal programma di aggiornamento dopo un errore (striscia rossa).
        form.UpdateFailureMessage = UpdateJob.FailureMessage(args);
        // «--aggiornato»: riaperta dal programma di aggiornamento dopo un aggiornamento riuscito (striscia verde «Fatto!»).
        form.JustUpdated = UpdateJob.IsJustUpdated(args);
        // «--nascosta»: riaperta dall'aggiornamento automatico mentre era nell'area di notifica, ridotta o bloccata: resta così.
        form.StartHidden = UpdateJob.IsHidden(args);
        // Anche senza «--aggiornato» (programma di aggiornamento di una versione di prima, o installer lanciato a mano):
        // se l'ultimo avvio era di una versione più vecchia, «Fatto!» una volta.
        form.TrackLaunchedVersion = true;
        // «RdpManager.exe file.rdpmconfig» (anche col doppio clic): il file di configurazione si importa appena si apre la finestra.
        if (RdpmConfigFile.FindArgument(args) is { } configFile)
            form.PendingConfigFile = configFile;
        // «--apri-pc» senza un'istanza già aperta: il PC si apre appena la finestra è pronta (dopo il PIN, se c'è).
        if (openPc is not null)
            form.PendingOpenPc = openPc;
        else if (OpenPcCommand.IsPresent(args))
            AppLog.Default?.Warning("«--apri-pc» con nome o indirizzo non validi: ignorato");
        // Ruolo scelto all'installazione (role.json): «Gestore VPN» apre la plancia VPN in primo piano all'avvio.
        // Riaperta nascosta dall'aggiornamento automatico: la plancia resta chiusa com'era.
        form.OpenVpnDashboardOnStart = !form.StartHidden && AppRoleStore.Load() == AppRole.VpnManager;
        form.VpnOnExit = new RdpManager.Vpn.VpnExitHandler(MainForm.CreateTunnel(), new RdpManager.Vpn.ScControl(), msg => AppLog.Default?.Info(msg));
        // Pipe dei comandi: solo l'istanza normale (senza «--dati») e solo se nessun'altra la tiene già. Le richieste
        // passano al thread dell'interfaccia anche prima che la finestra sia visibile: il PC resta in attesa come «--apri-pc».
        using var commands = otherData ? null : form.StartCommandPipe(CommandPipe.DefaultName());
        ShutdownWatchdog.Enabled = true; // solo qui il cane da guardia della chiusura può far uscire il processo
        Application.Run(form);
    }
}
