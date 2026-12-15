using System.Security.Cryptography;
using System.Text;

namespace RdpManager.Core;

/// <summary>
/// Lucchetto comune a RdpManager e marshmelloVPN sullo stesso PC: un file in arrivo lo riceve una sola delle due app. È
/// uguale a <c>VpnReceiveLock</c> di marshmelloVPN: le due app devono restare allineate.
/// <list type="bullet">
/// <item>Il lucchetto è il file <c>&lt;cartella&gt;\&lt;id&gt;.lock</c> aperto in esclusiva: OpenOrCreate, FileShare.None,
/// DeleteOnClose. La cartella è <c>%LOCALAPPDATA%\RdpManagerVPN\ricezioni</c> su Windows (quella di marshmelloVPN) e
/// <c>ricezioni</c> nella cartella dei dati dell'app su Linux, dove c'è solo RdpManager.</item>
/// <item>Si tiene per tutta la ricezione: scaricamento, rinomina e <c>done</c> / <c>accept</c>. Si rilascia in pausa e
/// quando la ricezione si ferma.</item>
/// <item>Se il file è già aperto, lo sta ricevendo l'altra app: questo giro si salta, senza errori né avvisi.</item>
/// <item>Se l'app che lo tiene si chiude o si blocca, il sistema lo rilascia.</item>
/// </list>
/// <c>&lt;id&gt;</c> è l'id del server se ha solo lettere ASCII, cifre, «_» e «-»; altrimenti (anche vuoto) è lo SHA-256
/// dei suoi byte UTF-8, in esadecimale minuscolo.
/// </summary>
public sealed class VpnReceiveLock : IDisposable
{
    public const string FolderName = "ricezioni";

    /// <summary>La cartella dei dati di marshmelloVPN in %LOCALAPPDATA%: lì stanno i lucchetti comuni.</summary>
    public const string SharedAppFolder = "RdpManagerVPN";

    private readonly FileStream? _stream;

    private VpnReceiveLock(FileStream? stream) => _stream = stream;

    /// <summary>
    /// La cartella dei lucchetti: Windows <c>%LOCALAPPDATA%\RdpManagerVPN\ricezioni</c>, la stessa di marshmelloVPN; Linux
    /// <c>ricezioni</c> nella cartella dei dati dell'app. Nelle prove (<see cref="AppPaths.TestRoot"/>) sta lì sotto.
    /// </summary>
    public static string DefaultFolder => AppPaths.TestRoot is { } root
        ? Path.Combine(root, "data", SharedAppFolder, FolderName)
        : ResolveFolder(OperatingSystem.IsWindows(), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppPaths.DataFolder);

    internal static string ResolveFolder(bool windows, string localAppData, string dataFolder) =>
        windows ? Path.Combine(localAppData, SharedAppFolder, FolderName) : Path.Combine(dataFolder, FolderName);

    /// <summary>Il nome del file di lucchetto per un id del server (mai un percorso: i caratteri strani diventano l'impronta).</summary>
    public static string FileName(string fileId)
    {
        bool plain = fileId.Length > 0 && fileId.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-');
        return (plain ? fileId : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fileId))).ToLowerInvariant()) + ".lock";
    }

    /// <summary>
    /// Prende il lucchetto del file; null se lo tiene l'altra app. Se il lucchetto non si riesce proprio a creare (cartella
    /// non scrivibile) si riceve lo stesso, senza: meglio una copia in più che un file che non arriva mai.
    /// </summary>
    public static VpnReceiveLock? TryTake(string folder, string fileId)
    {
        var path = Path.Combine(folder, FileName(fileId));
        try
        {
            Directory.CreateDirectory(folder);
            return new VpnReceiveLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1,
                FileOptions.DeleteOnClose));
        }
        catch (IOException ex) when (InUse(ex))
        {
            return null;
        }
        catch (UnauthorizedAccessException) when (File.Exists(path))
        {
            return null; // l'altra app lo sta chiudendo proprio adesso (cancellazione in corso): al giro dopo è libero
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            AppLog.Default?.Info("File: lucchetto della ricezione non disponibile (" + ex.Message + "): ricevo senza.");
            return new VpnReceiveLock(null);
        }
    }

    /// <summary>
    /// ERROR_SHARING_VIOLATION (32) o ERROR_LOCK_VIOLATION (33): il file è aperto da un altro processo. Su Linux .NET
    /// mette FileShare.None con flock, e un lucchetto già preso dà EWOULDBLOCK (11).
    /// </summary>
    private static bool InUse(IOException ex) =>
        (ex.HResult & 0xFFFF) is 32 or 33 || (!OperatingSystem.IsWindows() && ex.HResult is 11 or 35);

    public void Dispose() => _stream?.Dispose();
}
