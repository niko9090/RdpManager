using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using RdpManager.Core;

namespace RdpManager.Vpn;

/// <summary>
/// Passaggio dal tunnel integrato («RdpManagerVpn», RdpManager.exe come SYSTEM dalla cartella dell'utente) a marshmelloVPN,
/// senza che l'utente faccia niente:
/// <list type="number">
/// <item>RdpManager (utente) vede il vecchio servizio, la sua configurazione e niente marshmelloVPN →
/// <c>sc start RdpManagerVpn --migra</c> (<see cref="VpnMigrationTrigger"/>; gli utenti hanno già il permesso di avvio);</item>
/// <item>il servizio, con esattamente <c>--migra</c>, lancia <c>RdpManager.exe --vpn-migra</c> come processo SYSTEM a parte e
/// continua a tenere acceso il tunnel (<see cref="VpnServiceHost"/>);</item>
/// <item><c>--vpn-migra</c> (<see cref="VpnMigrator"/>) scarica l'installer di marshmelloVPN da un indirizzo FISSO, lo confronta
/// con SHA256SUMS.txt e lo esegue con <c>/MIGRA=1</c>: l'installer importa il profilo, ferma il vecchio servizio e accende
/// marshmelloVPN (o rimette tutto com'era). Ogni fallimento lascia <see cref="VpnMigrationPaths.Marker"/>: si riprova dopo 24 ore.</item>
/// </list>
/// </summary>
public static class VpnMigrationPaths
{
    /// <summary>Cartella di lavoro del processo SYSTEM (installer scaricato, registro): solo SYSTEM e amministratori.</summary>
    public static string WorkFolder(string programData) => Path.Combine(VpnPaths.Directory(programData), "migra");
    public static string Log(string programData) => Path.Combine(WorkFolder(programData), "migra.log");
    /// <summary>Esito dell'ultimo tentativo (in corso / non riuscito, con l'ora): fuori dalla cartella di lavoro perché l'utente lo deve poter leggere.</summary>
    public static string Marker(string programData) => Path.Combine(VpnPaths.Directory(programData), "migra-esito.txt");
}

/// <summary>Argomenti di avvio del servizio che chiedono il passaggio a marshmelloVPN.</summary>
public static class VpnMigrateServiceArgs
{
    public const string Flag = "--migra";

    /// <summary>Vero solo se gli argomenti di avvio (dopo il nome del servizio) sono esattamente <c>--migra</c>.</summary>
    /// <remarks>
    /// Solo due forme, nient'altro: <c>[--migra]</c> (ServiceMain riceve il nome del servizio come argv[0] e lo si salta) e
    /// <c>[RdpManagerVpn, --migra]</c> (il nome ripetuto, se il gestore dei servizi lo aggiunge anche lui).
    /// </remarks>
    public static bool IsMigrateRequest(IReadOnlyList<string> startArgs) => startArgs.Count switch
    {
        1 => string.Equals(startArgs[0], Flag, StringComparison.Ordinal),
        2 => string.Equals(startArgs[0], WireGuardNtTunnel.ServiceName, StringComparison.OrdinalIgnoreCase)
             && string.Equals(startArgs[1], Flag, StringComparison.Ordinal),
        _ => false,
    };
}

/// <summary>Esito scritto da <c>--vpn-migra</c>: righe <c>chiave=valore</c> (stato, quando in UTC, motivo).</summary>
public sealed record VpnMigrationMarker(string State, DateTime WhenUtc, string Reason)
{
    public const string InProgress = "in corso";
    public const string Failed = "non riuscita";

    public string Format() =>
        $"esito={State}\r\nquando={WhenUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)}\r\nmotivo={Reason.Replace('\r', ' ').Replace('\n', ' ')}\r\n";

    public static VpnMigrationMarker? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var values = text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('=', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0]).ToDictionary(g => g.Key, g => g.Last()[1]);
        if (!values.TryGetValue("esito", out var state) || !values.TryGetValue("quando", out var when)
            || !DateTime.TryParse(when, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var whenUtc))
            return null;
        return new VpnMigrationMarker(state, DateTime.SpecifyKind(whenUtc, DateTimeKind.Utc), values.GetValueOrDefault("motivo", ""));
    }

    public static VpnMigrationMarker? Read(string path)
    {
        try
        {
            return File.Exists(path) ? Parse(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Format());
    }
}

/// <summary>Quello che serve sapere per decidere se avviare il passaggio.</summary>
/// <param name="ClientImportFailed">
/// marshmelloVPN è installata ma senza un tunnel suo: l'importazione è fallita ed è tornata indietro, o non è mai arrivata
/// in fondo (né migrato.txt né vpn.conf). Il passaggio si rifà.
/// </param>
/// <param name="OldTunnelHealthy">
/// Il tunnel integrato ha parlato col server da poco (handshake negli ultimi minuti, dal suo stato.txt): la configurazione che
/// marshmelloVPN erediterà è quella buona. Subito dopo un aggiornamento o un cambio di chiave non lo è ancora: si aspetta.
/// </param>
/// <param name="OldTunnelUnhealthySinceUtc">
/// Da quando il tunnel integrato è acceso ma non sano: la prima volta che lo si è visto così, ricordata in un file. Null se è
/// sano, se è spento (spento dall'utente non è «non sano») o se non si sa.
/// </param>
public sealed record VpnMigrationFacts(bool OldServiceExists, bool ClientServiceExists, bool OldConfExists, VpnMigrationMarker? Marker,
    bool ClientImportFailed = false, bool OldTunnelHealthy = true, DateTime? OldTunnelUnhealthySinceUtc = null);

/// <summary>Lato utente: decide se chiedere il passaggio e lo chiede al servizio (<c>sc start RdpManagerVpn --migra</c>). Nessuna domanda.</summary>
public static class VpnMigrationTrigger
{
    /// <summary>Dopo un tentativo non riuscito si aspetta tanto prima di riprovare.</summary>
    public static readonly TimeSpan FailureWait = TimeSpan.FromHours(24);
    /// <summary>Un tentativo «in corso» più vecchio di così si considera finito male (processo interrotto).</summary>
    public static readonly TimeSpan InProgressWait = TimeSpan.FromMinutes(30);
    /// <summary>Ogni quanto RdpManager, se resta aperto, ricontrolla.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(15);
    /// <summary>Handshake del tunnel integrato più recente di così = tunnel sano (WireGuard lo rinnova ogni 2 minuti).</summary>
    public static readonly TimeSpan HealthyWindow = TimeSpan.FromMinutes(5);
    /// <summary>
    /// Un tunnel integrato che non è sano da così tanto non migliora aspettando: il passaggio si fa lo stesso (la
    /// configurazione la controlla il passaggio, <see cref="VpnMigrator.OldConfigProblem"/>).
    /// </summary>
    public static readonly TimeSpan UnhealthyWait = TimeSpan.FromHours(24);

    /// <summary>Il tunnel integrato ha fatto l'handshake da poco (dal suo stato.txt, leggibile da tutti).</summary>
    public static bool IsOldTunnelHealthy(string programData, DateTime nowUtc) =>
        MarshmelloVpnInstall.ReadStatus(VpnPaths.Status(programData))?.LastHandshakeUtc is { } hs && nowUtc - hs < HealthyWindow;

    /// <summary>
    /// Vecchio servizio presente, marshmelloVPN assente, configurazione del vecchio tunnel presente e nessun tentativo
    /// fallito nelle ultime 24 ore (né uno in corso). Unica eccezione per marshmelloVPN già installata: senza un tunnel suo
    /// (importazione fallita o mai fatta) e col vecchio tunnel ancora lì si riprova (l'importazione si può rifare).
    /// </summary>
    public static bool ShouldTrigger(VpnMigrationFacts f, DateTime nowUtc)
    {
        if (!f.OldServiceExists || !f.OldConfExists)
            return false;
        if (f.ClientServiceExists && !f.ClientImportFailed)
            return false;
        // Con il tunnel integrato che funziona: marshmelloVPN eredita la sua configurazione (chiave e indirizzo). Se non
        // funziona da 24 ore si passa lo stesso: aspettare non serve più, e la configurazione la controlla il passaggio.
        if (!f.OldTunnelHealthy && !(f.OldTunnelUnhealthySinceUtc is { } since && nowUtc - since >= UnhealthyWait))
            return false;
        if (f.Marker is { } m)
        {
            var age = nowUtc - m.WhenUtc;
            if (m.State == VpnMigrationMarker.InProgress && age < InProgressWait)
                return false;
            if (m.State != VpnMigrationMarker.InProgress && age < FailureWait)
                return false;
        }
        return true;
    }

    /// <param name="programData">%ProgramData%\RdpManager.</param>
    /// <param name="commonAppData">%ProgramData%.</param>
    /// <param name="unhealthyMarkPath">
    /// Dove ricordare la prima volta che il tunnel integrato era acceso ma non sano (un file dell'utente; null = non si
    /// ricorda, e il passaggio aspetta sempre il tunnel sano).
    /// </param>
    public static VpnMigrationFacts Gather(IVpnServiceControl control, string programData, string commonAppData, DateTime? nowUtc = null,
        string? unhealthyMarkPath = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var installed = MarshmelloVpnInstall.IsInstalled(control);
        var healthy = IsOldTunnelHealthy(programData, now);
        return new(
            MarshmelloVpnInstall.OldTunnelExists(control),
            installed,
            File.Exists(VpnPaths.Conf(programData, VpnDefaults.TunnelName)),
            VpnMigrationMarker.Read(VpnMigrationPaths.Marker(programData)),
            MarshmelloVpnInstall.ImportFailedAndRolledBack(commonAppData) || (installed && !MarshmelloVpnInstall.HasOwnTunnel(commonAppData)),
            healthy,
            healthy ? Healthy(unhealthyMarkPath)
            : OldTunnelRunning(control) ? UnhealthySince(unhealthyMarkPath, now)
            : null);
    }

    /// <summary>Il servizio del tunnel integrato è acceso, si sta accendendo o è in errore: è in uso, non spento dall'utente.</summary>
    private static bool OldTunnelRunning(IVpnServiceControl control)
    {
        try
        {
            return control.Query(WireGuardNtTunnel.ServiceName) is TunnelState.Acceso or TunnelState.InAvvio or TunnelState.Errore;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    /// <summary>Il tunnel integrato è sano: la prima volta «non sano» ricordata non vale più.</summary>
    private static DateTime? Healthy(string? markPath)
    {
        if (markPath is not null)
        {
            try
            {
                File.Delete(markPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return null;
    }

    /// <summary>
    /// Da quando il tunnel integrato è acceso ma non sano: la prima volta che lo si è visto così, scritta in
    /// <paramref name="markPath"/> (adesso, se non c'era). Non l'ultimo handshake di stato.txt: un tunnel appena riacceso
    /// dopo giorni da spento non è «non sano da giorni». Null senza file o se non si scrive.
    /// </summary>
    internal static DateTime? UnhealthySince(string? markPath, DateTime nowUtc)
    {
        if (markPath is null)
            return null;
        try
        {
            if (File.Exists(markPath)
                && DateTime.TryParse(File.ReadAllText(markPath).Trim(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var read)
                && read <= nowUtc)
                return DateTime.SpecifyKind(read, DateTimeKind.Utc);
            Directory.CreateDirectory(Path.GetDirectoryName(markPath)!);
            File.WriteAllText(markPath, nowUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
            return nowUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Avvia il vecchio servizio con <c>--migra</c>. Se è già acceso prima lo ferma (Windows non consegna gli argomenti a un
    /// servizio già avviato): il tunnel resta giù un paio di secondi. Vero se la richiesta è partita.
    /// </summary>
    public static bool Request(IVpnServiceControl control, Action<string> log, TimeSpan? timeout = null, Action<TimeSpan>? sleep = null)
    {
        sleep ??= Thread.Sleep;
        var name = WireGuardNtTunnel.ServiceName;
        var limit = timeout ?? TimeSpan.FromSeconds(20);
        try
        {
            if (control.Query(name) != TunnelState.Spento)
            {
                if (control.Query(name) != TunnelState.InArresto)
                    control.Stop(name);
                var step = TimeSpan.FromMilliseconds(250);
                var waited = TimeSpan.Zero;
                while (control.Query(name) != TunnelState.Spento)
                {
                    if (waited > limit)
                    {
                        log("Passaggio a marshmelloVPN non chiesto: il servizio della VPN non si ferma");
                        return false;
                    }
                    sleep(step);
                    waited += step;
                }
            }
            control.Start(name, [VpnMigrateServiceArgs.Flag]);
            log("Passaggio a marshmelloVPN chiesto al servizio della VPN");
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            log("Passaggio a marshmelloVPN non chiesto: " + ex.Message);
            try
            {
                if (control.Query(name) == TunnelState.Spento)
                    control.Start(name); // il tunnel non resta spento per colpa nostra
            }
            catch (Exception again) when (again is InvalidOperationException or Win32Exception)
            {
            }
            return false;
        }
    }

    /// <summary>Controllo completo: raccoglie i fatti, decide e, se serve, chiede il passaggio.</summary>
    public static bool TryRun(IVpnServiceControl control, string programData, string commonAppData, DateTime nowUtc, Action<string> log,
        Action<TimeSpan>? sleep = null, string? unhealthyMarkPath = null)
    {
        var facts = Gather(control, programData, commonAppData, nowUtc, unhealthyMarkPath);
        if (!ShouldTrigger(facts, nowUtc))
            return false;
        if (!facts.OldTunnelHealthy)
            log("Il tunnel integrato non parla col server da più di 24 ore: chiedo lo stesso il passaggio a marshmelloVPN.");
        return Request(control, log, sleep: sleep);
    }
}

/// <summary>Scarica un file (nelle prove: finto).</summary>
public interface IMigraDownloader
{
    /// <param name="progress">Percentuale scaricata (0-100), se il server dice quanto è grande il file.</param>
    Task DownloadAsync(Uri url, string destination, IProgress<int>? progress, CancellationToken ct);
}

/// <summary>Esegue un programma e ne aspetta la fine (nelle prove: finto). Restituisce il codice di uscita.</summary>
public interface IMigraRunner
{
    int Run(string exePath, string arguments);

    /// <summary>Esegue un installer di Inno Setup (quello vero gli dà una cartella temporanea propria, vedi <see cref="InstallerTemp"/>).</summary>
    int RunInstaller(string setupPath, string arguments) => Run(setupPath, arguments);
}

public sealed record VpnMigrationResult(bool Success, string Message, bool Cancelled = false);

/// <summary>
/// Il passaggio vero e proprio: scarica l'installer di marshmelloVPN e SHA256SUMS.txt SOLO dagli indirizzi fissi qui sotto
/// (mai da argomenti), li confronta, esegue l'installer con <c>/MIGRA=1</c> e legge l'esito scritto da marshmelloVPN.
/// Se marshmelloVPN è già installata (la sua importazione era fallita) si rifà solo l'importazione.
/// </summary>
public sealed class VpnMigrator(IMigraDownloader downloader, IMigraRunner runner, string workFolder, string commonAppData, Action<string> log)
{
    /// <summary>L'installer nella release, dalla 3.0.0.</summary>
    public const string SetupName = "marshmelloVPN-Setup.exe";
    /// <summary>L'installer fino alla 2.x: dalla 3.0.0 è una copia identica, ma una release vecchia ha solo questo.</summary>
    public const string LegacySetupName = "RdpManagerVPN-Setup.exe";
    public const string SumsName = "SHA256SUMS.txt";
    private const string DownloadBase = "https://github.com/niko9090/marshmelloVPN/releases/latest/download/";
    public static readonly Uri SetupUrl = new(DownloadBase + SetupName);
    public static readonly Uri LegacySetupUrl = new(DownloadBase + LegacySetupName);
    public static readonly Uri SumsUrl = new("https://github.com/niko9090/marshmelloVPN/releases/latest/download/" + SumsName);
    /// <summary>
    /// Quale allegato della release scaricare, guardando cosa elenca SHA256SUMS.txt: prima <see cref="SetupName"/>, se non
    /// c'è <see cref="LegacySetupName"/>. Mai gli installer per un solo PC (<c>RdpManagerVPN-Setup-nome.exe</c> e simili):
    /// si cercano solo i due nomi esatti. Null se non c'è nessuno dei due.
    /// </summary>
    public static string? ChooseSetupName(IReadOnlyDictionary<string, string> sums) =>
        sums.ContainsKey(SetupName) ? SetupName : sums.ContainsKey(LegacySetupName) ? LegacySetupName : null;

    /// <summary>L'indirizzo fisso di un allegato scelto con <see cref="ChooseSetupName"/>.</summary>
    public static Uri SetupUrlFor(string setupName) => setupName == SetupName ? SetupUrl : LegacySetupUrl;

    /// <summary>Installazione senza finestre, poi l'importazione del tunnel di RdpManager (contratto di marshmelloVPN, §4).</summary>
    public const string SilentArguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /MIGRA=1";
    /// <summary>Dal pulsante «Passa a marshmelloVPN»: con la barra di avanzamento.</summary>
    public const string VisibleArguments = "/SILENT /SUPPRESSMSGBOXES /NORESTART /MIGRA=1";
    /// <summary>«Scarica e installa marshmelloVPN…» (PC senza VPN): installazione normale, niente da importare.</summary>
    public const string InstallArguments = "/SILENT /SUPPRESSMSGBOXES /NORESTART";
    public const string ImportArgument = "--importa-rdpmanager";
    /// <summary>Codice di uscita di un programma lanciato con UAC quando l'utente rifiuta.</summary>
    public const int Cancelled = 1223;

    public string InstallerArguments { get; init; } = SilentArguments;
    /// <summary>Prepara la cartella di lavoro (il processo SYSTEM la rifà con permessi solo per gli amministratori).</summary>
    public Action<string> PrepareFolder { get; init; } = dir => Directory.CreateDirectory(dir);
    /// <summary>Dove scrivere l'esito per chi deve decidere se riprovare (null = da nessuna parte).</summary>
    public string? MarkerPath { get; init; }
    /// <summary>marshmelloVPN già installata: il suo programma (null = non c'è, si scarica l'installer).</summary>
    public Func<string?> InstalledClientExe { get; init; } = () => null;
    public Func<DateTime> Now { get; init; } = () => DateTime.UtcNow;
    /// <summary>
    /// Solo installazione (PC senza VPN, «Scarica e installa marshmelloVPN…»): niente importazione né esito di marshmelloVPN da
    /// leggere; riuscita = installer uscito con 0 e marshmelloVPN poi rilevata (<see cref="ClientDetected"/>).
    /// </summary>
    public bool InstallOnly { get; init; }
    /// <summary>Rileva marshmelloVPN dopo l'installazione (servizio presente).</summary>
    public Func<bool> ClientDetected { get; init; } = () => false;
    /// <summary>A che punto si è, per la finestra di avanzamento: testo e percentuale (null = indeterminato).</summary>
    public Action<string, int?>? Status { get; init; }
    /// <summary>
    /// Controllo della configurazione del tunnel integrato prima del passaggio: null se va bene, se no il motivo
    /// (<see cref="OldConfigProblem"/>; nelle prove e predefinito: sempre bene).
    /// </summary>
    public Func<string?> CheckOldConfig { get; init; } = () => null;

    /// <summary>
    /// La configurazione del tunnel integrato, che marshmelloVPN erediterà, si legge ed è valida (chiavi comprese)? Null se
    /// va bene, se no il motivo (senza segreti). Col tunnel che non parla col server da 24 ore è l'unica garanzia che resta.
    /// </summary>
    public static string? OldConfigProblem(string confPath)
    {
        try
        {
            var errors = WireGuardConfig.Parse(File.ReadAllText(confPath)).Validate();
            return errors.Count == 0 ? null : "la configurazione del tunnel integrato non è valida: " + string.Join(" ", errors);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            return "la configurazione del tunnel integrato non si legge: " + ex.Message;
        }
    }

    public async Task<VpnMigrationResult> RunAsync(CancellationToken ct = default)
    {
        var started = Now();
        WriteMarker(VpnMigrationMarker.InProgress, started, "Passaggio a marshmelloVPN in corso.");
        VpnMigrationResult result;
        try
        {
            PrepareFolder(workFolder);
            log("Inizio del passaggio a marshmelloVPN");
            result = await RunCoreAsync(started, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result = new VpnMigrationResult(false, "Annullato: non è cambiato niente.", Cancelled: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or InvalidOperationException
                                       or Win32Exception or OperationCanceledException or CryptographicException or FormatException)
        {
            result = new VpnMigrationResult(false, (InstallOnly ? "Installazione di marshmelloVPN non riuscita: " : "Passaggio a marshmelloVPN non riuscito: ") + ex.Message);
        }
        log(result.Message);
        if (result.Success)
            DeleteMarker();
        else
            WriteMarker(VpnMigrationMarker.Failed, Now(), result.Message);
        return result;
    }

    private async Task<VpnMigrationResult> RunCoreAsync(DateTime started, CancellationToken ct)
    {
        if (!InstallOnly && CheckOldConfig() is { } problem)
            return new VpnMigrationResult(false, "Passaggio a marshmelloVPN non fatto: " + problem);
        int code;
        if (!InstallOnly && InstalledClientExe() is { } exe && File.Exists(exe))
        {
            log("marshmelloVPN è già installata: rifaccio solo l'importazione (" + exe + " " + ImportArgument + ")");
            code = runner.Run(exe, ImportArgument);
        }
        else
        {
            var sums = Path.Combine(workFolder, SumsName);
            DeleteQuietly(sums);
            log("Scarico " + SumsUrl);
            Status?.Invoke("Scarico marshmelloVPN…", 0);
            await downloader.DownloadAsync(SumsUrl, sums, null, ct);
            var listed = Sha256Sums.Parse(await File.ReadAllTextAsync(sums, ct));
            if (ChooseSetupName(listed) is not { } setupName)
            {
                DeleteQuietly(sums);
                return new VpnMigrationResult(false, "Passaggio a marshmelloVPN non riuscito: " + SumsName + " non elenca " + SetupName + ".");
            }
            var expected = listed[setupName];
            var setup = Path.Combine(workFolder, setupName);
            DeleteQuietly(setup);
            var setupUrl = SetupUrlFor(setupName);
            log("Scarico " + setupUrl);
            await downloader.DownloadAsync(setupUrl, setup, new InlineProgress(p => Status?.Invoke("Scarico marshmelloVPN…", p)), ct);
            ct.ThrowIfCancellationRequested();
            try
            {
                // Il file resta aperto (solo lettura per gli altri) dal controllo fino alla fine dell'installer: nessuno lo può
                // sostituire nel frattempo.
                using (var hold = new FileStream(setup, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var actual = Convert.ToHexString(SHA256.HashData(hold));
                    if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                        return new VpnMigrationResult(false, "Il file scaricato di marshmelloVPN non corrisponde a quello pubblicato (" + SumsName
                            + ", SHA256 diverso): l'ho cancellato senza avviarlo. Riprova più tardi.");
                    log("SHA256 verificato, avvio l'installer " + InstallerArguments);
                    Status?.Invoke(InstallOnly ? "Installazione di marshmelloVPN…" : "Passaggio a marshmelloVPN…", null);
                    code = runner.RunInstaller(setup, InstallerArguments);
                }
            }
            finally
            {
                DeleteQuietly(setup);
                DeleteQuietly(sums);
            }
        }
        log("Codice di uscita: " + code);
        if (code == Cancelled)
            return new VpnMigrationResult(false, (InstallOnly ? "Installazione" : "Passaggio a marshmelloVPN")
                + " annullat" + (InstallOnly ? "a" : "o") + ": serve il permesso di amministratore. Non è cambiato niente.", Cancelled: true);
        if (InstallOnly)
            return code == 0 && ClientDetected()
                ? new VpnMigrationResult(true, "marshmelloVPN installata.")
                : new VpnMigrationResult(false, $"Installazione di marshmelloVPN non riuscita (codice {code}).");
        return Outcome(code, started);
    }

    /// <summary>Progresso chiamato subito, nel thread di chi scarica (Progress&lt;T&gt; passerebbe dal contesto dell'interfaccia).</summary>
    private sealed class InlineProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    /// <summary>Esito scritto da marshmelloVPN (migrato.txt / migrazione-fallita.txt) di QUESTO tentativo.</summary>
    private VpnMigrationResult Outcome(int code, DateTime started)
    {
        var ok = MarshmelloVpnInstall.MigratedFile(commonAppData);
        var failed = MarshmelloVpnInstall.MigrationFailedFile(commonAppData);
        var since = started - TimeSpan.FromMinutes(1);
        if (code == 0 && File.Exists(ok) && File.GetLastWriteTimeUtc(ok) >= since)
            return new VpnMigrationResult(true, "Passaggio a marshmelloVPN riuscito: " + Reason(ok, "marshmelloVPN è collegata."));
        if (File.Exists(failed) && File.GetLastWriteTimeUtc(failed) >= since)
            return new VpnMigrationResult(false, "Passaggio a marshmelloVPN non riuscito (la VPN di prima è rimasta): " + Reason(failed, "motivo sconosciuto."));
        return new VpnMigrationResult(false, $"Passaggio a marshmelloVPN non riuscito: l'installer è uscito con il codice {code} senza scrivere l'esito.");
    }

    private static string Reason(string path, string fallback)
    {
        try
        {
            return File.ReadAllLines(path).Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("motivo=", StringComparison.Ordinal))?["motivo=".Length..] is { Length: > 0 } m
                ? m
                : fallback;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return fallback;
        }
    }

    private void WriteMarker(string state, DateTime when, string reason)
    {
        if (MarkerPath is null)
            return;
        try
        {
            new VpnMigrationMarker(state, when, reason).Write(MarkerPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log("Non riesco a scrivere l'esito del passaggio: " + ex.Message);
        }
    }

    private void DeleteMarker()
    {
        if (MarkerPath is not null)
            DeleteQuietly(MarkerPath);
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Scaricamento vero, con HttpClient (segue i redirect di GitHub verso l'allegato della release).</summary>
public sealed class HttpMigraDownloader : IMigraDownloader
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("RdpManager", AppInfo.VersionText));
        return http;
    }

    public async Task DownloadAsync(Uri url, string destination, IProgress<int>? progress, CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength;
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var file = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
        var buffer = new byte[81920];
        long done = 0;
        int last = -1, read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            await file.WriteAsync(buffer.AsMemory(0, read), ct);
            done += read;
            if (total is > 0 && progress is not null && (int)(done * 100 / total.Value) is var pct && pct != last)
                progress.Report(last = pct);
        }
    }
}

/// <summary>
/// Lato utente, quando marshmelloVPN è installata: il vecchio profilo (%APPDATA%\RdpManager\vpn.json) si mette da parte UNA
/// volta (vpn.json.migrato), così RdpManager non ricrea né riaccende il tunnel integrato; dopo un passaggio appena fatto
/// si avvia l'icona di marshmelloVPN e si avvisa con una riga.
/// </summary>
public static class VpnClientTakeover
{
    public const string Notice = "La VPN ora è il programma marshmelloVPN: si aggiorna da sola e non si ferma più con gli aggiornamenti di RdpManager.";
    public const string RetiredSuffix = ".migrato";

    public sealed record Outcome(bool ProfileRetired, bool ShowNotice, bool StartTray);

    public static readonly Outcome Nothing = new(false, false, false);

    /// <summary>Rinomina vpn.json in vpn.json.migrato se non è già stato fatto. Vero se l'ha fatto ora.</summary>
    public static bool RetireOldProfile(string profilePath)
    {
        var target = profilePath + RetiredSuffix;
        if (!File.Exists(profilePath) || File.Exists(target))
            return false;
        File.Move(profilePath, target);
        return true;
    }

    /// <param name="clientInstalled">C'è il servizio di marshmelloVPN.</param>
    /// <param name="migratedMarkerExists">C'è migrato.txt in %ProgramData%\marshmelloVPN (o in RdpManagerVPN, 2.x) (passaggio fatto da RdpManager).</param>
    public static Outcome Apply(bool clientInstalled, string profilePath, bool migratedMarkerExists, Action<string>? log = null)
    {
        if (!clientInstalled)
            return Nothing;
        bool retired;
        try
        {
            retired = RetireOldProfile(profilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke("Non riesco a mettere da parte il vecchio profilo VPN: " + ex.Message);
            return Nothing;
        }
        if (retired)
            log?.Invoke("VPN gestita da marshmelloVPN: vecchio profilo messo da parte (" + Path.GetFileName(profilePath) + RetiredSuffix + ")");
        return new Outcome(retired, retired, retired && migratedMarkerExists);
    }
}

/// <summary>Esegue un programma e aspetta (al massimo 15 minuti); con <paramref name="elevate"/> lo chiede con UAC.</summary>
public sealed class ProcessMigraRunner(bool elevate) : IMigraRunner
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(15);

    /// <summary>Un programma qualsiasi (per esempio marshmelloVPN già installata, per rifare l'importazione).</summary>
    public int Run(string exePath, string arguments)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(exePath, arguments)
        {
            UseShellExecute = elevate,
            CreateNoWindow = !elevate,
            WorkingDirectory = Path.GetDirectoryName(exePath)!,
        };
        if (elevate)
            psi.Verb = "runas";
        return Start(psi);
    }

    /// <summary>
    /// Un installer di Inno Setup, sempre con una cartella temporanea accanto a sé (<see cref="InstallerTemp"/>): su alcuni PC da
    /// %TEMP% non si può eseguire e l'installer si fermava con «Errore 5: Accesso negato». Con UAC le variabili d'ambiente non
    /// arrivano al processo elevato, quindi si avvia elevato RdpManager stesso (<see cref="ElevatedInstallerCommand"/>), che
    /// imposta la cartella e poi avvia l'installer.
    /// </summary>
    public int RunInstaller(string setupPath, string arguments)
    {
        if (!elevate)
            return InstallerTemp.Run(setupPath, arguments, Timeout, hideWindow: true) ?? -1;
        var self = Environment.ProcessPath ?? throw new InvalidOperationException("Percorso di RdpManager sconosciuto");
        return Start(ElevatedInstallerCommand.ElevatedStartInfo(self, setupPath, arguments));
    }

    private static int Start(System.Diagnostics.ProcessStartInfo psi)
    {
        try
        {
            using var p = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("Il programma non parte: " + psi.FileName);
            if (!p.WaitForExit(Timeout))
                return -1;
            return p.ExitCode;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == VpnMigrator.Cancelled)
        {
            return VpnMigrator.Cancelled;
        }
    }
}

/// <summary><c>RdpManager.exe --vpn-migra</c>: il passaggio fatto dal processo SYSTEM lanciato dal servizio.</summary>
public static class VpnMigrateCommand
{
    public const string Argument = "--vpn-migra";

    /// <summary>Solo l'argomento, da solo: nessun percorso o indirizzo arriva mai dalla riga di comando.</summary>
    public static bool IsMigrateMode(string[] args) => args.Length == 1 && args[0].Equals(Argument, StringComparison.OrdinalIgnoreCase);

    /// <param name="programData">%ProgramData%\RdpManager.</param>
    public static int Run(string programData)
    {
        if (!OperatingSystem.IsWindows() || !IsSystemOrAdministrator())
            return 5;
        using var single = new Mutex(true, @"Global\RdpManagerVpnMigra", out bool first);
        if (!first)
            return 0; // un altro passaggio è già in corso
        var logPath = VpnMigrationPaths.Log(programData);
        void Log(string line)
        {
            try
            {
                File.AppendAllText(logPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}\r\n", Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        var migrator = new VpnMigrator(new HttpMigraDownloader(), new ProcessMigraRunner(elevate: false),
            VpnMigrationPaths.WorkFolder(programData), MarshmelloVpnInstall.CommonAppData, Log)
        {
            PrepareFolder = VpnFiles.RecreateAdminOnlyDirectory,
            MarkerPath = VpnMigrationPaths.Marker(programData),
            InstalledClientExe = () => MarshmelloVpnInstall.ClientExe(),
            CheckOldConfig = () => VpnMigrator.OldConfigProblem(VpnPaths.Conf(programData, VpnDefaults.TunnelName)),
        };
        var result = migrator.RunAsync().GetAwaiter().GetResult();
        return result.Success ? 0 : 1;
    }

    private static bool IsSystemOrAdministrator()
    {
        using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        return id.IsSystem || new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }
}
