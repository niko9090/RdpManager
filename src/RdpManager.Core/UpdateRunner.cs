using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace RdpManager.Core;

/// <summary>
/// Lavoro del programma di aggiornamento separato (dalla 1.6.1). L'app, prima di chiudersi per «Aggiorna ora», copia
/// la cartella installata in <see cref="BackupDir"/> e avvia la copia con <c>--aggiorna</c>: la copia aspetta che l'app
/// sia chiusa, ricontrolla lo SHA256, installa in silenzio con un log, verifica l'esito e la versione e riapre l'app
/// (che riapre le sessioni salvate). Se qualcosa va storto rimette la versione precedente dalla copia e la riapre con
/// un messaggio. La copia serve quindi sia da programma di aggiornamento sia da riserva.
/// </summary>
/// <param name="AppProcessId">Processo dell'app da aspettare.</param>
/// <param name="InstallerPath">Installer già verificato dall'app; si ricontrolla prima di avviarlo.</param>
/// <param name="Sha256">SHA256 verificato dell'installer (esadecimale).</param>
/// <param name="InstallDir">Cartella installata (quella che l'installer aggiorna).</param>
/// <param name="BackupDir">Copia completa della versione in uso (riserva e programma di aggiornamento).</param>
/// <param name="ExpectedVersion">Versione che deve risultare installata alla fine.</param>
/// <param name="PreviousVersion">Versione in uso prima dell'aggiornamento (per i messaggi).</param>
/// <param name="LogPath">Log del programma di aggiornamento.</param>
/// <param name="SetupLogPath">Log dell'installer (/LOG=).</param>
/// <param name="DataFile">File dati passato con --dati all'app (null = quello predefinito).</param>
/// <param name="SimulateFailure">Solo per le prove: finge che la verifica della versione fallisca dopo l'installazione.</param>
/// <param name="Relaunch">Riapre l'app dopo un aggiornamento riuscito (falso con «Alla chiusura»; se fallisce si riapre comunque per avvisare).</param>
/// <param name="Look">Posizione, misura e tema della finestra principale appena chiusa (facoltativo, dalla 1.23.0): la finestra del programma di aggiornamento si apre lì.</param>
/// <param name="Quiet">
/// Aggiornamento automatico, senza domande (dalla 1.25): la finestra del programma di aggiornamento compare solo se la
/// finestra principale era visibile e se poi si riapre; se non riesce, una riga nel registro di RdpManager e nessun
/// messaggio, e alla chiusura non si riapre nulla.
/// </param>
/// <param name="ReopenHidden">La finestra principale era nell'area di notifica, ridotta o bloccata: si riapre così (<see cref="HiddenArgument"/>).</param>
public sealed record UpdateJob(
    int AppProcessId,
    string InstallerPath,
    string Sha256,
    string InstallDir,
    string BackupDir,
    Version ExpectedVersion,
    Version PreviousVersion,
    string LogPath,
    string SetupLogPath,
    string? DataFile = null,
    bool SimulateFailure = false,
    bool Relaunch = true,
    UpdateWindowLook? Look = null,
    bool Quiet = false,
    bool ReopenHidden = false)
{
    /// <summary>Con questa variabile a 1 l'app chiede al programma di aggiornamento di fallire apposta (prova del ritorno indietro).</summary>
    public const string SimulateFailureVariable = "RDPMANAGER_PROVA_AGGIORNAMENTO_FALLITO";

    public const string ModeArgument = "--aggiorna";
    public const string FailedArgument = "--aggiornamento-fallito";

    /// <summary>Con questo argomento il programma di aggiornamento riapre l'app dopo un aggiornamento riuscito: l'app mostra «Fatto!».</summary>
    public const string SucceededArgument = "--aggiornato";
    public const string ExeName = "RdpManager.exe";

    /// <summary>Argomento dell'app riaperta: parte senza farsi vedere (nell'area di notifica, o ridotta se l'icona non c'è).</summary>
    public const string HiddenArgument = "--nascosta";

    private const string QuietArgument = "--automatico";
    private const string ReopenHiddenArgument = "--riapri-nascosta";

    /// <summary>Cartelle di lavoro predefinite: %LOCALAPPDATA%\RdpManager\update-runner (fuori da «updates», che si ripulisce).</summary>
    public static string DefaultRunnerFolder => Path.Combine(AppPaths.DataFolder, "update-runner");

    /// <summary>Argomenti per avviare la copia in modalità aggiornamento (da passare uno per uno, senza virgolette).</summary>
    public IReadOnlyList<string> ToArguments()
    {
        var args = new List<string>
        {
            ModeArgument,
            "--pid", AppProcessId.ToString(CultureInfo.InvariantCulture),
            "--installer", InstallerPath,
            "--sha256", Sha256,
            "--cartella", InstallDir,
            "--riserva", BackupDir,
            "--versione", ExpectedVersion.ToString(3),
            "--precedente", PreviousVersion.ToString(3),
            "--log", LogPath,
            "--log-setup", SetupLogPath,
        };
        if (DataFile is not null)
            args.AddRange(["--dati", DataFile]);
        if (SimulateFailure)
            args.Add("--simula-errore");
        if (!Relaunch)
            args.Add("--senza-riapertura");
        if (Look is not null)
            args.AddRange([UpdateWindowLook.Argument, Look.ToArgument()]);
        if (Quiet)
            args.Add(QuietArgument);
        if (ReopenHidden)
            args.Add(ReopenHiddenArgument);
        return args;
    }

    /// <summary>Vero se l'app è stata riaperta dal programma di aggiornamento dopo un aggiornamento riuscito.</summary>
    public static bool IsJustUpdated(IReadOnlyList<string> args)
    {
        for (int i = 0; i < args.Count; i++)
        {
            // Il valore di «--dati» o del messaggio d'errore non è il segnale, anche se si chiama così.
            if (args[i].Equals("--dati", StringComparison.OrdinalIgnoreCase) || args[i].Equals(FailedArgument, StringComparison.OrdinalIgnoreCase))
                i++;
            else if (args[i].Equals(SucceededArgument, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>Il messaggio di un aggiornamento non riuscito (argomento <see cref="FailedArgument"/>), null se non c'è.</summary>
    public static string? FailureMessage(IReadOnlyList<string> args)
    {
        for (int i = 0; i + 1 < args.Count; i++)
            if (args[i].Equals(FailedArgument, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }

    /// <summary>Vero se l'app è stata riaperta con <see cref="HiddenArgument"/> (dopo un aggiornamento automatico).</summary>
    public static bool IsHidden(IReadOnlyList<string> args)
    {
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i].Equals("--dati", StringComparison.OrdinalIgnoreCase) || args[i].Equals(FailedArgument, StringComparison.OrdinalIgnoreCase))
                i++;
            else if (args[i].Equals(HiddenArgument, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>Gli argomenti dell'app da riaprire: lo stesso file dati, e nascosta se lo era.</summary>
    public List<string> AppArguments()
    {
        var args = DataFile is null ? new List<string>() : ["--dati", DataFile];
        if (ReopenHidden)
            args.Add(HiddenArgument);
        return args;
    }

    /// <summary>La riga per il registro di RdpManager quando un aggiornamento automatico non riesce (una sola, niente finestre).</summary>
    public string QuietFailureLine(string reason) =>
        $"Aggiornamento automatico a {ExpectedVersion.ToString(3)} non riuscito: {reason.TrimEnd()} Resta la versione {PreviousVersion.ToString(3)}; " +
        $"riprovo fra 24 ore. Dettagli in {LogPath}";

    /// <summary>Vero se gli argomenti chiedono la modalità aggiornamento (anche se poi non sono validi).</summary>
    public static bool IsUpdateMode(IReadOnlyList<string> args) =>
        args.Count > 0 && string.Equals(args[0], ModeArgument, StringComparison.OrdinalIgnoreCase);

    /// <summary>Legge gli argomenti scritti da <see cref="ToArguments"/>; null se mancano o non sono validi.</summary>
    public static UpdateJob? TryParse(IReadOnlyList<string> args)
    {
        if (!IsUpdateMode(args))
            return null;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool simulate = false, relaunch = true, quiet = false, hidden = false;
        for (int i = 1; i < args.Count; i++)
        {
            var key = args[i];
            if (key.Equals("--simula-errore", StringComparison.OrdinalIgnoreCase))
            {
                simulate = true;
                continue;
            }
            if (key.Equals("--senza-riapertura", StringComparison.OrdinalIgnoreCase))
            {
                relaunch = false;
                continue;
            }
            if (key.Equals(QuietArgument, StringComparison.OrdinalIgnoreCase))
            {
                quiet = true;
                continue;
            }
            if (key.Equals(ReopenHiddenArgument, StringComparison.OrdinalIgnoreCase))
            {
                hidden = true;
                continue;
            }
            if (!key.StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Count)
                return null;
            map[key] = args[++i];
        }
        string? Get(string k) => map.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;
        if (!int.TryParse(Get("--pid"), NumberStyles.None, CultureInfo.InvariantCulture, out int pid) || pid <= 0)
            return null;
        if (Get("--installer") is not { } installer || Get("--sha256") is not { } sha || Get("--cartella") is not { } dir
            || Get("--riserva") is not { } backup || Get("--log") is not { } log || Get("--log-setup") is not { } setupLog)
            return null;
        if (!Version.TryParse(Get("--versione"), out var expected) || !Version.TryParse(Get("--precedente"), out var previous))
            return null;
        if (!Path.IsPathFullyQualified(installer) || !Path.IsPathFullyQualified(dir) || !Path.IsPathFullyQualified(backup))
            return null;
        // L'aspetto della finestra è solo estetica: se manca o è rovinato si usano centro dello schermo e tema chiaro.
        return new UpdateJob(pid, installer, sha.Trim(), dir, backup, AppInfo.Normalize(expected), AppInfo.Normalize(previous),
            log, setupLog, Get("--dati"), simulate, relaunch, UpdateWindowLook.TryParse(Get(UpdateWindowLook.Argument)), quiet, hidden);
    }

    /// <summary>Argomenti dell'installer: silenzioso, con il log, senza riapertura (la riapertura la fa il programma di aggiornamento).</summary>
    public string InstallerArguments() => InstallLocation.SilentArguments(relaunch: false) + $" /LOG=\"{SetupLogPath}\"";
}

/// <summary>Esito del programma di aggiornamento.</summary>
public enum UpdateRunOutcome
{
    /// <summary>Installata e verificata: riaperta la nuova versione.</summary>
    Installed,
    /// <summary>L'app non si è chiusa in tempo: non si è installato nulla (l'app è ancora aperta).</summary>
    AppStillRunning,
    /// <summary>L'installer manca o non ha più lo SHA256 verificato: non eseguito, riaperta la versione di prima.</summary>
    NotVerified,
    /// <summary>La copia di riserva non è completa: non si installa senza una via di ritorno.</summary>
    NoBackup,
    /// <summary>L'installer è fallito o non ha finito in tempo: rimessa la versione di prima.</summary>
    InstallerFailed,
    /// <summary>Dopo l'installazione la versione non è quella attesa: rimessa la versione di prima.</summary>
    WrongVersion,
}

/// <param name="Relaunched">Percorso dell'exe riaperto (null se non si è riaperto nulla).</param>
public sealed record UpdateRunResult(UpdateRunOutcome Outcome, string Message, bool RolledBack, string? Relaunched)
{
    public bool Succeeded => Outcome == UpdateRunOutcome.Installed;
}

/// <summary>Operazioni di sistema del programma di aggiornamento (le prove le sostituiscono).</summary>
public interface IUpdateEnvironment
{
    /// <summary>Aspetta la fine del processo; vero se è terminato (o non esiste più).</summary>
    bool WaitForExit(int processId, TimeSpan timeout);
    bool FileExists(string path);
    bool VerifySha256(string path, string sha256);
    /// <summary>Avvia l'installer e ne aspetta la fine; codice di uscita, null se non è finito in tempo (viene fermato).</summary>
    int? RunInstaller(string path, string arguments, TimeSpan timeout);
    /// <summary>Versione (FileVersion, tre cifre) dell'exe; null se manca o non si legge.</summary>
    Version? FileVersion(string exePath);
    /// <summary>Rimette la cartella <paramref name="target"/> uguale alla copia <paramref name="backup"/>.</summary>
    void Restore(string backup, string target);
    void Launch(string exePath, IReadOnlyList<string> arguments);
    /// <summary>
    /// Ferma il servizio Windows della VPN (che gira da RdpManager.exe nella cartella installata e ne tiene in uso i file:
    /// l'installer non potrebbe sostituirli e annullerebbe tutto). Non fa nulla se il servizio non c'è o è già fermo;
    /// vero se alla fine non gira più.
    /// </summary>
    bool StopVpnService(Action<string> log);

    /// <summary>
    /// Processi (descritti per il log: nome, PID, sessione, percorso) che girano da un exe dentro <paramref name="folder"/>,
    /// di qualunque utente o sessione, escluso il programma di aggiornamento stesso. Le prove senza processi non lo ridefiniscono.
    /// </summary>
    IReadOnlyList<string> ProcessesInFolder(string folder) => [];

    void Pause(TimeSpan time) => Thread.Sleep(time);

    /// <summary>Una riga di avviso nel registro di RdpManager (rdpmanager.log nella cartella <paramref name="directory"/>).</summary>
    void WriteAppLog(string directory, string line)
    {
        try
        {
            new AppLog(directory).Warning(line);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Il registro è solo un avviso: il log del programma di aggiornamento ha comunque tutto.
        }
    }
}

/// <summary>Il programma di aggiornamento vero e proprio: sequenza dei passi e ritorno alla versione di prima.</summary>
public static class UpdateRunner
{
    public static readonly TimeSpan AppExitTimeout = TimeSpan.FromSeconds(90);
    public static readonly TimeSpan InstallerTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Quanto si aspetta che nessun processo usi più i file della cartella installata, prima dell'installer e del ripristino.</summary>
    public static readonly TimeSpan FolderFreeTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Aspetta che nessun processo giri più dalla cartella installata. Difetto della 1.19.5 su un PC: l'app chiusa e il servizio
    /// della VPN «fermato», ma un RdpManager.exe di un'altra sessione teneva ancora clrjit.dll; l'installer è fallito con il
    /// codice 5 e anche il ripristino. Qui si scrive nel log chi li tiene, si riprova a fermare il servizio (può essere
    /// ripartito) e si aspetta; se restano, si prova comunque (l'installer chiude a sua volta i processi dell'utente).
    /// </summary>
    internal static void WaitUntilFolderFree(string folder, IUpdateEnvironment env, Action<string> log)
    {
        var users = env.ProcessesInFolder(folder);
        if (users.Count == 0)
            return;
        log("File della cartella installata in uso da: " + string.Join("; ", users) + " — aspetto che si liberino");
        var step = TimeSpan.FromSeconds(1);
        var waited = TimeSpan.Zero;
        while (waited < FolderFreeTimeout)
        {
            if (waited == TimeSpan.FromSeconds(5) || waited == TimeSpan.FromSeconds(30))
                env.StopVpnService(log);
            env.Pause(step);
            waited += step;
            users = env.ProcessesInFolder(folder);
            if (users.Count == 0)
            {
                log($"Cartella installata libera (atteso {waited.TotalSeconds:0} s)");
                return;
            }
        }
        log($"Dopo {FolderFreeTimeout.TotalSeconds:0} s ancora in uso da: " + string.Join("; ", users) + " — provo comunque");
    }

    /// <param name="step">Facoltativo: riceve i passi per la finestra del programma di aggiornamento (un suo errore non ferma nulla).</param>
    public static UpdateRunResult Run(UpdateJob job, IUpdateEnvironment env, Action<string> log, Action<UpdateRunStep>? step = null)
    {
        var exe = Path.Combine(job.InstallDir, UpdateJob.ExeName);
        var target = job.ExpectedVersion.ToString(3);
        var previous = job.PreviousVersion.ToString(3);
        void Report(UpdateRunStep s)
        {
            try
            {
                step?.Invoke(s);
            }
            catch (Exception ex)
            {
                // La finestra è solo un avviso: qualunque suo errore si scrive nel log e l'aggiornamento continua.
                log("Finestra del programma di aggiornamento: " + ex.Message);
            }
        }
        Report(UpdateRunStep.WaitingForApp);
        log($"Aggiornamento {previous} → {target}: aspetto la chiusura di RdpManager (processo {job.AppProcessId})");

        if (!env.WaitForExit(job.AppProcessId, AppExitTimeout))
        {
            log("RdpManager non si è chiuso in tempo: non installo nulla");
            return new UpdateRunResult(UpdateRunOutcome.AppStillRunning,
                "RdpManager non si è chiuso in tempo: l'aggiornamento non è stato installato.", false, null);
        }
        log("RdpManager chiuso");
        Report(UpdateRunStep.Installing);

        // Base per riaprire l'app: stesso file dati, sessioni riaperte dall'app stessa (segnale salvato prima di uscire),
        // e nascosta se lo era (aggiornamento automatico).
        var appArgs = job.AppArguments();

        UpdateRunResult Fail(UpdateRunOutcome outcome, string reason, bool restore)
        {
            log(reason);
            bool rolledBack = false;
            var relaunch = exe;
            if (restore)
            {
                Report(UpdateRunStep.RollingBack);
                try
                {
                    log("Rimetto la versione " + previous + " dalla copia di riserva");
                    WaitUntilFolderFree(job.InstallDir, env, log);
                    env.Restore(job.BackupDir, job.InstallDir);
                    rolledBack = true;
                    log("Versione " + previous + " rimessa");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Ultima risorsa: la copia di riserva è un'installazione completa e si avvia da sola.
                    log("Ripristino non riuscito: " + ex.Message + " — riapro la copia di riserva");
                    relaunch = Path.Combine(job.BackupDir, UpdateJob.ExeName);
                }
            }
            // Aggiornamento automatico con la versione di prima al suo posto: una riga nel registro e nessun messaggio; alla
            // chiusura RdpManager resta chiuso. Se il ripristino non è riuscito si riapre la riserva con il messaggio, come sempre.
            if (job.Quiet && relaunch == exe)
            {
                env.WriteAppLog(Path.GetDirectoryName(job.LogPath)!, job.QuietFailureLine(reason));
                if (!job.Relaunch)
                {
                    log("Aggiornamento automatico alla chiusura: RdpManager resta chiuso");
                    return new UpdateRunResult(outcome, reason, rolledBack, null);
                }
                Report(UpdateRunStep.Reopening);
                env.Launch(exe, appArgs);
                log("Riaperto " + exe + " senza messaggi (aggiornamento automatico)");
                return new UpdateRunResult(outcome, reason, rolledBack, exe);
            }
            var message = $"L'aggiornamento a RdpManager {target} non è riuscito: {reason}\n\n" +
                          (restore ? $"È stata riaperta la versione precedente ({previous}). " : $"Resta in uso la versione {previous}. ") +
                          $"Dettagli nel log: {job.LogPath}";
            Report(UpdateRunStep.Reopening);
            env.Launch(relaunch, [.. appArgs, UpdateJob.FailedArgument, message]);
            log("Riaperto " + relaunch);
            return new UpdateRunResult(outcome, message, rolledBack, relaunch);
        }

        // Un file non verificato non si esegue mai.
        if (!env.FileExists(job.InstallerPath) || !env.VerifySha256(job.InstallerPath, job.Sha256))
            return Fail(UpdateRunOutcome.NotVerified, "l'installer non corrisponde più allo SHA256 verificato e non è stato avviato.", restore: false);
        log("Installer verificato con SHA256");

        if (!env.FileExists(Path.Combine(job.BackupDir, UpdateJob.ExeName)) || env.FileVersion(Path.Combine(job.BackupDir, UpdateJob.ExeName)) is null)
            return Fail(UpdateRunOutcome.NoBackup, "la copia di riserva della versione in uso non è completa, quindi non ho installato nulla.", restore: false);

        // Il servizio della VPN usa i file della cartella installata: va fermato prima, altrimenti l'installer li trova in
        // uso, fallisce e si torna alla versione di prima (difetto della 1.14.0 con la VPN accesa).
        if (!env.StopVpnService(log))
            log("Il servizio della VPN non si è fermato: provo comunque a installare");
        WaitUntilFolderFree(job.InstallDir, env, log);

        log($"Avvio dell'installer: {Path.GetFileName(job.InstallerPath)} {job.InstallerArguments()}");
        int? code = env.RunInstaller(job.InstallerPath, job.InstallerArguments(), InstallerTimeout);
        if (code is null)
            return Fail(UpdateRunOutcome.InstallerFailed, $"l'installer non ha finito entro {InstallerTimeout.TotalMinutes:0} minuti.", restore: true);
        log("Installer terminato con codice " + code);
        // Senza log l'installazione non è nemmeno cominciata (Inno Setup lo apre prima di toccare qualsiasi file): non c'è nulla da rimettere.
        if (code == InstallerTemp.SetupFailedToStart && !env.FileExists(job.SetupLogPath))
            return Fail(UpdateRunOutcome.InstallerFailed,
                $"l'installer non è riuscito nemmeno a partire (codice {code}, nessun log). Di solito è un antivirus che blocca " +
                "i programmi nella cartella temporanea: aggiungi un'eccezione per RdpManager o installa a mano la nuova versione.", restore: false);
        if (code != 0)
            return Fail(UpdateRunOutcome.InstallerFailed, $"l'installer è terminato con il codice {code} (log dell'installazione: {job.SetupLogPath}).", restore: true);

        var installed = job.SimulateFailure ? null : env.FileVersion(exe);
        if (job.SimulateFailure)
            log("Prova: errore simulato nella verifica della versione");
        if (installed != job.ExpectedVersion)
            return Fail(UpdateRunOutcome.WrongVersion,
                $"dopo l'installazione la versione è {(installed is null ? "illeggibile" : installed.ToString(3))} invece di {target}.", restore: true);
        log("Versione installata verificata: " + target);

        if (!job.Relaunch)
        {
            Report(UpdateRunStep.Installed);
            return new UpdateRunResult(UpdateRunOutcome.Installed, $"RdpManager aggiornato alla {target}.", false, null);
        }
        Report(UpdateRunStep.Reopening);
        // Con il segnale dell'esito buono l'app riaperta mostra «Fatto! RdpManager è aggiornato».
        env.Launch(exe, [.. appArgs, UpdateJob.SucceededArgument]);
        log("Riaperto RdpManager " + target);
        return new UpdateRunResult(UpdateRunOutcome.Installed, $"RdpManager aggiornato alla {target}.", false, exe);
    }
}

/// <summary>Copia di riserva della cartella installata e ripristino (cartella identica alla copia).</summary>
public static class FolderBackup
{
    /// <summary>Copia completa di <paramref name="source"/> in <paramref name="destination"/>, svuotata prima.</summary>
    public static void Copy(string source, string destination)
    {
        if (!Directory.Exists(source))
            throw new DirectoryNotFoundException("Cartella non trovata: " + source);
        if (Directory.Exists(destination))
            Directory.Delete(destination, recursive: true);
        CopyInto(source, destination);
    }

    /// <summary>
    /// Prepara la copia di riserva in modo robusto (difetto della 1.14.1: «Access to the path 'Accessibility.dll' is denied»,
    /// perché la vecchia copia era in uso, per esempio dal servizio della VPN o da un'app avviata da lì, e non si poteva cancellare).
    /// 1) ferma il servizio della VPN (<paramref name="stopVpn"/>), che altrimenti tiene in uso exe e DLL;
    /// 2) svuota la destinazione togliendo la sola lettura e riprovando; se è ancora in uso, o se l'app gira proprio da lì,
    /// usa una cartella nuova accanto («riserva-data»), invece di rinunciare all'aggiornamento;
    /// 3) legge i file di origine consentendo agli altri di tenerli aperti (exe e DLL in uso si copiano lo stesso).
    /// Un file che non si riesce a copiare NON si salta: la copia è anche il programma di aggiornamento e la via di ritorno,
    /// quindi una riserva incompleta renderebbe l'aggiornamento senza rete (l'errore resta, con il nome del file).
    /// Restituisce la cartella usata, da passare al programma di aggiornamento.
    /// </summary>
    public static string Prepare(string source, string destination, Func<Action<string>, bool>? stopVpn, Action<string> log,
        int attempts = 3, Action<TimeSpan>? sleep = null, string? stamp = null)
    {
        if (!Directory.Exists(source))
            throw new DirectoryNotFoundException("Cartella non trovata: " + source);
        sleep ??= Thread.Sleep;
        if (stopVpn is not null && !stopVpn(log))
            log("Il servizio della VPN non si è fermato: provo comunque a preparare la copia di riserva");

        var chosen = destination;
        if (IsSameOrInside(source, destination) || !TryClear(destination, attempts, sleep, log))
        {
            stamp ??= DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            chosen = destination + "-" + stamp;
            log($"La cartella di riserva {destination} non è utilizzabile (in uso): uso {chosen}");
            if (!TryClear(chosen, attempts, sleep, log))
                throw new IOException("Non riesco a svuotare nemmeno la cartella di riserva alternativa: " + chosen);
        }
        CopyInto(source, chosen);
        RemoveOldAlternatives(destination, chosen, log);
        return chosen;
    }

    /// <summary>Vero se <paramref name="source"/> è <paramref name="folder"/> o sta dentro (l'app gira dalla copia di riserva).</summary>
    private static bool IsSameOrInside(string source, string folder)
    {
        var s = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)) + Path.DirectorySeparatorChar;
        var f = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        return s.StartsWith(f, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Cancella la cartella (anche file di sola lettura), riprovando; falso se qualcosa resta in uso.</summary>
    private static bool TryClear(string folder, int attempts, Action<TimeSpan> sleep, Action<string> log)
    {
        for (var i = 1; i <= attempts; i++)
        {
            try
            {
                if (!Directory.Exists(folder))
                    return true;
                foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(folder, recursive: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"Svuotare {folder} non riesce (tentativo {i} di {attempts}): {ex.Message}");
                if (i < attempts)
                    sleep(TimeSpan.FromMilliseconds(500));
            }
        }
        return false;
    }

    private static void RemoveOldAlternatives(string destination, string keep, Action<string> log)
    {
        try
        {
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination)));
            if (parent is null || !Directory.Exists(parent))
                return;
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(destination));
            foreach (var dir in Directory.GetDirectories(parent, name + "-*"))
                if (!string.Equals(Path.GetFullPath(dir), Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase))
                    TryClear(dir, 1, _ => { }, _ => { }); // se è in uso resta: la prossima volta
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log("Pulizia delle vecchie copie di riserva non riuscita: " + ex.Message);
        }
    }

    /// <summary>
    /// Rende <paramref name="target"/> uguale a <paramref name="backup"/>: toglie i file che nella copia non ci sono
    /// (aggiunti da un'installazione a metà) e rimette tutti gli altri.
    /// </summary>
    public static void Restore(string backup, string target)
    {
        if (!File.Exists(Path.Combine(backup, UpdateJob.ExeName)))
            throw new IOException("Copia di riserva incompleta: " + backup);
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(target, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(target, file);
            if (!File.Exists(Path.Combine(backup, rel)))
            {
                File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
            }
        }
        foreach (var dir in Directory.GetDirectories(target, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
            if (!Directory.Exists(Path.Combine(backup, Path.GetRelativePath(target, dir))) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        CopyInto(backup, target);
    }

    private static void CopyInto(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, dir)));
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(destination, Path.GetRelativePath(source, file));
            if (File.Exists(dest))
                File.SetAttributes(dest, FileAttributes.Normal);
            // Lettura che lascia gli altri liberi di tenere il file aperto (exe e DLL in uso da un servizio o da un'app).
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
            output.Flush();
            output.Dispose();
            File.SetLastWriteTimeUtc(dest, File.GetLastWriteTimeUtc(file));
        }
    }
}

/// <summary>Le operazioni vere del programma di aggiornamento.</summary>
public sealed class SystemUpdateEnvironment : IUpdateEnvironment
{
    public bool WaitForExit(int processId, TimeSpan timeout)
    {
        try
        {
            using var p = Process.GetProcessById(processId);
            return p.WaitForExit(timeout);
        }
        catch (ArgumentException)
        {
            return true; // già chiuso
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    public bool FileExists(string path) => File.Exists(path);

    public bool VerifySha256(string path, string sha256)
    {
        try
        {
            return Sha256Sums.Verify(path, sha256);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Con una cartella temporanea accanto all'installer: su alcuni PC da %TEMP% non si può eseguire (vedi <see cref="InstallerTemp"/>).</summary>
    public int? RunInstaller(string path, string arguments, TimeSpan timeout) => InstallerTemp.Run(path, arguments, timeout);

    public Version? FileVersion(string exePath)
    {
        if (!File.Exists(exePath))
            return null;
        var info = FileVersionInfo.GetVersionInfo(exePath);
        return info.FileMajorPart == 0 && info.FileMinorPart == 0 && info.FileBuildPart == 0
            ? null
            : new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
    }

    public void Restore(string backup, string target) => FolderBackup.Restore(backup, target);

    /// <summary>Come fermare il servizio della VPN (la imposta il programma Windows, che conosce il gestore dei servizi); senza, non si fa nulla.</summary>
    public Func<Action<string>, bool>? VpnStopper { get; init; }

    public bool StopVpnService(Action<string> log) => VpnStopper?.Invoke(log) ?? true;

    /// <summary>Come trovare i processi che girano da una cartella (lo imposta il programma Windows); senza, nessuno.</summary>
    public Func<string, IReadOnlyList<string>>? FolderProcesses { get; init; }

    public IReadOnlyList<string> ProcessesInFolder(string folder) => FolderProcesses?.Invoke(folder) ?? [];

    public void Pause(TimeSpan time) => Thread.Sleep(time);

    public void Launch(string exePath, IReadOnlyList<string> arguments)
    {
        var psi = new ProcessStartInfo(exePath) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exePath)! };
        foreach (var a in arguments)
            psi.ArgumentList.Add(a);
        using var _ = Process.Start(psi);
    }

    /// <summary>Riga del log del programma di aggiornamento (UTF-8, con data e ora).</summary>
    public static void AppendLog(string logPath, string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            File.AppendAllText(logPath, $"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)} {line}{Environment.NewLine}", new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
