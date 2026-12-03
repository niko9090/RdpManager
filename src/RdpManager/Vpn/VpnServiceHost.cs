using System.Diagnostics;
using System.Runtime.InteropServices;
using RdpManager.Core;

namespace RdpManager.Vpn;

/// <summary>Posizione dei file della VPN in %ProgramData%\RdpManager\vpn.</summary>
public static class VpnPaths
{
    public static string Directory(string programData) => Path.Combine(programData, "vpn");
    /// <summary>Configurazione con la chiave privata in chiaro: solo SYSTEM e amministratori.</summary>
    public static string Conf(string programData, string tunnelName) => Path.Combine(Directory(programData), tunnelName + ".conf");
    /// <summary>SHA-256 della configurazione installata (leggibile da tutti): dice all'app se può accendere senza UAC.</summary>
    public static string InstalledHash(string programData) => Path.Combine(Directory(programData), "installato.sha256");
    /// <summary>Stato scritto dal servizio ogni due secondi (handshake, byte): leggibile da tutti.</summary>
    public static string Status(string programData) => Path.Combine(Directory(programData), "stato.txt");
    /// <summary>Cartella dove l'utente (senza UAC) lascia la nuova configurazione; il servizio, all'avvio, la sposta in <see cref="Conf"/>.</summary>
    public static string Inbox(string programData) => Path.Combine(Directory(programData), "ingresso");
    public static string InboxConf(string programData, string tunnelName) => Path.Combine(Inbox(programData), tunnelName + ".conf");
    public static string Log(string programData) => Path.Combine(Directory(programData), "servizio.log");
}

/// <summary>Argomenti del servizio: <c>RdpManager.exe --vpn-service &lt;nome-del-tunnel&gt;</c>.</summary>
public static class VpnServiceArgs
{
    public const string Argument = "--vpn-service";

    public static bool TryParse(string[] args, out string tunnelName)
    {
        tunnelName = "";
        if (args.Length != 2 || !args[0].Equals(Argument, StringComparison.OrdinalIgnoreCase))
            return false;
        var name = args[1].Trim();
        // il nome diventa nome di file e di adattatore: niente separatori di percorso o caratteri strani
        if (name.Length is 0 or > 32 || !name.All(c => char.IsLetterOrDigit(c) || c is '-' or '_'))
            return false;
        tunnelName = name;
        return true;
    }
}

/// <summary>
/// Il servizio Windows «RdpManagerVpn» (lo stesso eseguibile con <c>--vpn-service</c>): si registra presso il gestore dei
/// servizi, legge la configurazione, tiene aperto l'adattatore wireguard-nt finché non viene fermato e scrive lo stato.
/// </summary>
internal static class VpnServiceHost
{
    private const int ServiceWin32OwnProcess = 0x10;
    private const int Stopped = 1, StartPending = 2, StopPending = 3, Running = 4;
    private const int AcceptStop = 1, AcceptShutdown = 4;

    private static readonly ManualResetEvent StopEvent = new(false);
    private static IntPtr _statusHandle;
    private static string _tunnelName = "";
    private static string _programData = "";
    private static INtDriver _driver = new WireGuardNtDriver();
    private static int _checkpoint;

    // Tenuti in campi statici: il gestore dei servizi li richiama finché il servizio vive.
    private static readonly ServiceMainFn MainDelegate = ServiceMain;
    private static readonly HandlerFn HandlerDelegate = Handler;

    /// <summary>Entra nel servizio; ritorna quando il servizio è fermato (0) o se non è un servizio avviato da Windows.</summary>
    public static int Run(string tunnelName, string programData)
    {
        _tunnelName = tunnelName;
        _programData = programData;
        var table = new ServiceTableEntry[2];
        table[0] = new ServiceTableEntry { Name = Marshal.StringToHGlobalUni(WireGuardNtTunnel.ServiceName), Proc = Marshal.GetFunctionPointerForDelegate(MainDelegate) };
        try
        {
            return StartServiceCtrlDispatcher(table) ? 0 : 1;
        }
        finally
        {
            Marshal.FreeHGlobal(table[0].Name);
        }
    }

    /// <summary>Argomenti di avvio passati a ServiceMain, senza il primo (il nome del servizio).</summary>
    internal static string[] StartArgs(uint argc, IntPtr argv)
    {
        if (argc <= 1 || argv == IntPtr.Zero)
            return [];
        var args = new string[argc - 1];
        for (int i = 1; i < argc; i++)
            args[i - 1] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) ?? "";
        return args;
    }

    private static void ServiceMain(uint argc, IntPtr argv)
    {
        _statusHandle = RegisterServiceCtrlHandlerEx(WireGuardNtTunnel.ServiceName, HandlerDelegate, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
            return;
        int exitCode = 0;
        var runner = new VpnTunnelRunner(_driver);
        try
        {
            SetStatus(StartPending, 0, 20000);
            // «sc start RdpManagerVpn --migra» (lo chiede RdpManager dell'utente): passaggio a marshmelloVPN in un processo
            // SYSTEM a parte, che sopravvive all'arresto di questo servizio; il tunnel intanto resta acceso come sempre.
            if (VpnMigrateServiceArgs.IsMigrateRequest(StartArgs(argc, argv)))
                StartMigration();
            VpnInbox.Collect(_programData, _tunnelName, VpnFiles.RestrictToAdministrators); // configurazione lasciata dall'utente senza UAC
            // Il ciclo (VpnServiceLoop) sceglie l'endpoint (LAN nella rete del server, se il profilo lo ha), passa all'altro se
            // non arriva l'handshake e ricrea il tunnel quando smette di rispondere (router riavviato, hairpin NAT inceppato).
            WireGuardConfig LoadConf() => WireGuardConfig.Parse(File.ReadAllText(VpnPaths.Conf(_programData, _tunnelName)));
            LoadConf(); // configurazione illeggibile: il servizio si ferma con errore, come prima
            var loop = new VpnServiceLoop(runner, LoadConf, _tunnelName, () => DateTime.UtcNow, log: LogLine);
            SetStatus(Running, 0, 0);
            do
            {
                loop.Tick();
                WriteStatus(loop.LastStatus);
            }
            while (!StopEvent.WaitOne(2000));
        }
        catch (Exception ex)
        {
            exitCode = 1;
            LogError(ex);
        }
        finally
        {
            SetStatus(StopPending, 0, 10000);
            runner.Stop();
            TryDelete(VpnPaths.Status(_programData));
            SetStatus(Stopped, exitCode, 0);
        }
    }

    private static void StartMigration()
    {
        try
        {
            var exe = Environment.ProcessPath ?? throw new InvalidOperationException("percorso del programma sconosciuto");
            var pid = DetachedProcess.Start(exe, VpnMigrateCommand.Argument, out var inJob);
            LogLine($"Passaggio a marshmelloVPN avviato (processo {pid}{(inJob ? ", uscito dal job del servizio" : "")})");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            LogLine("Passaggio a marshmelloVPN non avviato: " + ex.Message);
            try
            {
                new VpnMigrationMarker(VpnMigrationMarker.Failed, DateTime.UtcNow, "Il servizio non è riuscito ad avviare il passaggio: " + ex.Message)
                    .Write(VpnMigrationPaths.Marker(_programData));
            }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static uint Handler(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        if (control is 1 or 5) // SERVICE_CONTROL_STOP, SHUTDOWN
            StopEvent.Set();
        return 0; // NO_ERROR
    }

    private static void SetStatus(int state, int exitCode, int waitHint)
    {
        var st = new ServiceStatus
        {
            ServiceType = ServiceWin32OwnProcess,
            CurrentState = state,
            ControlsAccepted = state == Running ? AcceptStop | AcceptShutdown : 0,
            Win32ExitCode = exitCode == 0 ? 0 : 1066, // ERROR_SERVICE_SPECIFIC_ERROR
            ServiceSpecificExitCode = exitCode,
            CheckPoint = state is StartPending or StopPending ? ++_checkpoint : 0,
            WaitHint = waitHint,
        };
        SetServiceStatus(_statusHandle, ref st);
    }

    private static void WriteStatus(VpnStatus? status)
    {
        if (status is null)
            return;
        try
        {
            var path = VpnPaths.Status(_programData);
            File.WriteAllText(path + ".tmp", status.Format());
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (IOException)
        {
        }
    }

    private static void LogLine(string line)
    {
        try
        {
            File.AppendAllText(VpnPaths.Log(_programData), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}\r\n");
        }
        catch (IOException)
        {
        }
    }

    private static void LogError(Exception ex)
    {
        try
        {
            File.AppendAllText(VpnPaths.Log(_programData), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {ex}\r\n");
        }
        catch (IOException)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ServiceMainFn(uint argc, IntPtr argv);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint HandlerFn(uint control, uint eventType, IntPtr eventData, IntPtr context);

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceTableEntry
    {
        public IntPtr Name;
        public IntPtr Proc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public int ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    // Unicode (StartServiceCtrlDispatcherW): il nome nella tabella è UTF-16 e ServiceMain riceve argomenti UTF-16, come li
    // legge StartArgs. Con la versione ANSI gli argomenti di avvio (--migra) arrivavano illeggibili.
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceCtrlDispatcher([In] ServiceTableEntry[] table);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterServiceCtrlHandlerEx(string name, HandlerFn handler, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetServiceStatus(IntPtr handle, ref ServiceStatus status);
}

/// <summary>
/// Avvia un processo che non muore con chi lo lancia. Un servizio di solito non è in un job; se lo fosse (e il job uccidesse
/// i figli alla chiusura) il processo si fa uscire dal job con CREATE_BREAKAWAY_FROM_JOB.
/// </summary>
internal static class DetachedProcess
{
    private const uint CreateNoWindow = 0x08000000, CreateBreakawayFromJob = 0x01000000, CreateUnicodeEnvironment = 0x400;

    /// <summary>Restituisce l'id del processo; <paramref name="inJob"/> dice se questo processo era in un job.</summary>
    public static int Start(string exePath, string arguments, out bool inJob)
    {
        inJob = IsProcessInJob(Process.GetCurrentProcess().Handle, IntPtr.Zero, out var result) && result;
        var flags = CreateNoWindow | CreateUnicodeEnvironment | (inJob ? CreateBreakawayFromJob : 0);
        var si = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
        var commandLine = new System.Text.StringBuilder($"\"{exePath}\" {arguments}");
        if (!CreateProcess(exePath, commandLine, IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero, Path.GetDirectoryName(exePath), ref si, out var pi))
        {
            var error = Marshal.GetLastWin32Error();
            if (!inJob)
                throw new System.ComponentModel.Win32Exception(error);
            // il job non permette di uscire: meglio un processo nel job che nessun processo
            if (!CreateProcess(exePath, commandLine, IntPtr.Zero, IntPtr.Zero, false, flags & ~CreateBreakawayFromJob, IntPtr.Zero,
                    Path.GetDirectoryName(exePath), ref si, out pi))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
        return pi.dwProcessId;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string applicationName, System.Text.StringBuilder commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, IntPtr environment,
        string? currentDirectory, ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(IntPtr process, IntPtr job, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
