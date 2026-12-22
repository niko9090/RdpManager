using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;
using RdpManager.Core;

namespace RdpManager.Vpn;

/// <summary>Cosa offre la voce VPN del menu (e la Plancia) a seconda di cosa c'è sul PC.</summary>
public enum VpnMenuState
{
    /// <summary>Solo il tunnel integrato (PC non ancora passato a marshmelloVPN): finestra di prima, con «Passa a marshmelloVPN».</summary>
    OldTunnel,
    /// <summary>marshmelloVPN installata (con o senza il vecchio servizio): «Apri marshmelloVPN» e il suo stato.</summary>
    OpenClient,
    /// <summary>Né l'uno né l'altra: «Installa marshmelloVPN…» apre la pagina delle release.</summary>
    InstallClient,
}

/// <summary>
/// marshmelloVPN, il client VPN che ha un repository suo (github.com/niko9090/marshmelloVPN): come capire se c'è, dov'è,
/// se è collegata. Nomi e file sono quelli fissati in docs/contratto-marshmellovpn.md di quel repository (sezione 3).
/// </summary>
public static class MarshmelloVpnInstall
{
    /// <summary>Servizio Windows di marshmelloVPN (nome tecnico invariato dalla 1.x).</summary>
    public const string ServiceName = "RdpManagerVpnClient";
    public const string AppId = "{3B1E6C52-8A4D-4F0B-9D27-5C61A7E0F4B9}";
    /// <summary>Chiave di disinstallazione (HKLM, vista a 64 bit) con <c>InstallLocation</c> e <c>DisplayVersion</c>.</summary>
    public const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + AppId + "_is1";
    public const string ExeName = "RdpManagerVpn.exe";
    public const string ReleasesUrl = "https://github.com/niko9090/marshmelloVPN/releases/latest";
    /// <summary>Margine oltre il quale l'ultimo handshake non conta più (WireGuard lo rinnova circa ogni 2 minuti).</summary>
    public static readonly TimeSpan HandshakeFresh = TimeSpan.FromMinutes(5);

    private static readonly AsyncLocal<string?> TestCommonAppData = new();

    /// <summary>
    /// %ProgramData% (la radice comune, non la sottocartella di RdpManager). Nelle prove una cartella dentro
    /// <see cref="AppPaths.TestRoot"/>: le prove non leggono mai lo stato di marshmelloVPN di questo PC.
    /// </summary>
    public static string CommonAppData =>
        TestCommonAppData.Value
        ?? (AppPaths.TestRoot is { } root
            ? Path.Combine(root, "ProgramData")
            : Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));

    /// <summary>
    /// Prove: una %ProgramData% finta per il flusso che chiama (AsyncLocal: le prove in parallelo non si vedono a vicenda),
    /// finché non si chiude il valore restituito.
    /// </summary>
    internal static IDisposable UseCommonAppData(string path)
    {
        var before = TestCommonAppData.Value;
        TestCommonAppData.Value = path;
        return new Restore(() => TestCommonAppData.Value = before);
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    /// <summary>%ProgramData%\RdpManagerVPN: stato, esito dell'importazione, impostazioni.</summary>
    public static string DataFolder(string commonAppData) => Path.Combine(commonAppData, "RdpManagerVPN");
    /// <summary>Scritto dal servizio ogni 2 secondi mentre il tunnel è acceso, leggibile da tutti; assente = tunnel spento.</summary>
    public static string StatusFile(string commonAppData) => Path.Combine(DataFolder(commonAppData), "stato.txt");
    /// <summary>Esito dell'importazione del tunnel di RdpManager: riuscita (o già configurata).</summary>
    public static string MigratedFile(string commonAppData) => Path.Combine(DataFolder(commonAppData), "migrato.txt");
    /// <summary>Esito dell'importazione: non riuscita, stato di prima ripristinato.</summary>
    public static string MigrationFailedFile(string commonAppData) => Path.Combine(DataFolder(commonAppData), "migrazione-fallita.txt");
    /// <summary>Il profilo del tunnel di marshmelloVPN: lo leggono solo SYSTEM e amministratori, ma che ci sia si vede.</summary>
    public static string ProfileFile(string commonAppData) => Path.Combine(DataFolder(commonAppData), "vpn.conf");

    /// <summary>Il servizio di marshmelloVPN c'è (vero), non c'è (falso) o il gestore dei servizi non risponde (null).</summary>
    public static bool? Detect(IVpnServiceControl control, Action<string>? log = null)
    {
        try
        {
            return control.Exists(ServiceName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            log?.Invoke("Non riesco a capire se marshmelloVPN è installata: " + ex.Message);
            return null;
        }
    }

    /// <summary>Vero se marshmelloVPN è installata (c'è il suo servizio). Nel dubbio sì: meglio non creare un secondo tunnel.</summary>
    public static bool IsInstalled(IVpnServiceControl control, Action<string>? log = null) => Detect(control, log) ?? true;

    /// <summary>marshmelloVPN ha un tunnel suo: il passaggio è riuscito (migrato.txt) o ha il suo profilo (vpn.conf).</summary>
    public static bool HasOwnTunnel(string commonAppData) =>
        File.Exists(MigratedFile(commonAppData)) || File.Exists(ProfileFile(commonAppData));

    /// <summary>
    /// Il passaggio a marshmelloVPN è fallito ed è tornato indietro (c'è «migrazione-fallita.txt», non «migrato.txt»):
    /// marshmelloVPN è installata ma senza tunnel, quello integrato è ancora lì e resta l'unico che funziona.
    /// </summary>
    public static bool ImportFailedAndRolledBack(string commonAppData) =>
        File.Exists(MigrationFailedFile(commonAppData)) && !File.Exists(MigratedFile(commonAppData));

    /// <summary>
    /// marshmelloVPN gestisce davvero la VPN: installata, con un tunnel suo (<see cref="HasOwnTunnel"/>) e non con un
    /// passaggio fallito. Altrimenti (passaggio fallito, o mai arrivato in fondo) il tunnel integrato si deve poter
    /// riaccendere (al riavvio del PC, o se cade) e il passaggio si rifà: il PC non deve restare senza VPN. Se il gestore
    /// dei servizi non risponde vale <paramref name="whenUnknown"/>: sì per non creare un secondo tunnel, no per mettere da
    /// parte il profilo vecchio (<see cref="VpnClientTakeover"/>).
    /// </summary>
    public static bool ManagesTunnel(IVpnServiceControl control, Action<string>? log = null, string? commonAppData = null,
        bool whenUnknown = true)
    {
        if (Detect(control, log) is not { } installed)
            return whenUnknown;
        var data = commonAppData ?? CommonAppData;
        return installed && HasOwnTunnel(data) && !ImportFailedAndRolledBack(data);
    }

    /// <summary>Vero se c'è ancora il servizio del tunnel integrato («RdpManagerVpn»).</summary>
    public static bool OldTunnelExists(IVpnServiceControl control)
    {
        try
        {
            return control.Exists(WireGuardNtTunnel.ServiceName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    public static VpnMenuState MenuState(bool oldTunnelExists, bool clientInstalled) =>
        clientInstalled ? VpnMenuState.OpenClient : oldTunnelExists ? VpnMenuState.OldTunnel : VpnMenuState.InstallClient;

    public static VpnMenuState MenuState(IVpnServiceControl control) => MenuState(OldTunnelExists(control), IsInstalled(control));

    /// <summary>Cartella d'installazione dalla chiave di disinstallazione (scrivibile solo dagli amministratori); null se manca.</summary>
    public static string? InstallLocation()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(UninstallKey);
            return key?.GetValue("InstallLocation") as string is { Length: > 0 } dir ? dir : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// Il programma di marshmelloVPN: dalla cartella della chiave di disinstallazione o, se manca, da quella predefinita
    /// (<c>%ProgramFiles%\RdpManager VPN</c>). Null se non c'è.
    /// </summary>
    public static string? ClientExe(Func<string?>? installLocation = null, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        var dir = (installLocation ?? InstallLocation)();
        if (dir is { Length: > 0 } && exists(Path.Combine(dir, ExeName)))
            return Path.Combine(dir, ExeName);
        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RdpManager VPN", ExeName);
        return exists(fallback) ? fallback : null;
    }

    /// <summary>Legge stato.txt di marshmelloVPN (stesso formato del tunnel integrato); null se manca o è rovinato.</summary>
    public static VpnStatus? ReadStatus(string path)
    {
        try
        {
            return File.Exists(path) ? VpnStatus.Parse(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Lettura consigliata dal contratto: servizio in esecuzione, handshake presente e più recente di 5 minuti.</summary>
    public static bool IsConnected(TunnelState service, VpnStatus? status, DateTime nowUtc) =>
        service == TunnelState.Acceso && status?.LastHandshakeUtc is { } hs && nowUtc - hs < HandshakeFresh;

    private enum Phase { Collegata, Collegamento, NonRisponde, NonDisponibile, Spenta }

    private static Phase PhaseOf(TunnelState service, VpnStatus? status, DateTime nowUtc)
    {
        if (IsConnected(service, status, nowUtc))
            return Phase.Collegata;
        return service switch
        {
            TunnelState.Acceso when status is null || status.LastHandshakeUtc is null && status.StartedUtc is { } s && nowUtc - s < TimeSpan.FromSeconds(30)
                => Phase.Collegamento,
            TunnelState.Acceso => Phase.NonRisponde,
            TunnelState.InAvvio => Phase.Collegamento,
            TunnelState.Errore => Phase.NonDisponibile,
            _ => Phase.Spenta,
        };
    }

    /// <summary>Stato in parole, per il menu.</summary>
    public static string Describe(TunnelState service, VpnStatus? status, DateTime nowUtc) => PhaseOf(service, status, nowUtc) switch
    {
        Phase.Collegata => "collegata",
        Phase.Collegamento => "in collegamento…",
        Phase.NonRisponde => "non collegata: il server non risponde",
        Phase.NonDisponibile => "stato non disponibile",
        _ => "spenta",
    };

    /// <summary>
    /// Lo stato di questo PC nella Plancia, con le stesse parole di marshmelloVPN per Android quando la VPN non è collegata
    /// («VPN spenta», «Mi collego…», «Non collegato: il server non risponde»).
    /// </summary>
    public static string PlanciaText(TunnelState service, VpnStatus? status, DateTime nowUtc) => PhaseOf(service, status, nowUtc) switch
    {
        Phase.Collegata => "VPN collegata",
        Phase.Collegamento => "Mi collego…",
        Phase.NonRisponde => "Non collegato: il server non risponde",
        Phase.NonDisponibile => "Stato della VPN non disponibile",
        _ => "VPN spenta",
    };

    /// <summary>Stato attuale di marshmelloVPN in parole (servizio + stato.txt), per il menu.</summary>
    public static string DescribeNow(IVpnServiceControl control) =>
        Describe(QueryState(control), ReadStatus(StatusFile(CommonAppData)), DateTime.UtcNow);

    /// <summary>Stato attuale di questo PC per la Plancia (<see cref="PlanciaText"/>).</summary>
    public static string PlanciaTextNow(IVpnServiceControl control) =>
        PlanciaText(QueryState(control), ReadStatus(StatusFile(CommonAppData)), DateTime.UtcNow);

    private static TunnelState QueryState(IVpnServiceControl control)
    {
        try
        {
            return control.Query(ServiceName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return TunnelState.Errore;
        }
    }

    /// <summary>Ultimo handshake di marshmelloVPN (null = nessuno, o tunnel spento).</summary>
    public static DateTime? LastHandshakeUtc() => ReadStatus(StatusFile(CommonAppData))?.LastHandshakeUtc;

    /// <summary>Avvia l'icona di marshmelloVPN (ne parte una sola: se c'è già non succede niente). Falso se non c'è il programma.</summary>
    public static bool StartTray(Action<string>? log = null)
    {
        if (ClientExe() is not { } exe)
            return false;
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)! });
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            log?.Invoke("Non riesco ad avviare marshmelloVPN: " + ex.Message);
            return false;
        }
    }

    /// <summary>Passa un file di configurazione a marshmelloVPN (<c>RdpManagerVpn.exe --configura file</c>, contratto §2-3).</summary>
    public static bool Configure(string file, Action<string>? log = null)
    {
        if (ClientExe() is not { } exe)
            return false;
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
            psi.ArgumentList.Add("--configura");
            psi.ArgumentList.Add(Path.GetFullPath(file));
            using var _ = Process.Start(psi);
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            log?.Invoke("Non riesco a passare il file a marshmelloVPN: " + ex.Message);
            return false;
        }
    }
}
