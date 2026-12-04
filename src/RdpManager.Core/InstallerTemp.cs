using System.ComponentModel;
using System.Diagnostics;

namespace RdpManager.Core;

/// <summary>
/// Cartella temporanea propria per un installer di Inno Setup. La prima parte dell'installer (il «loader») estrae il motore
/// dell'installazione (un file .tmp) nella cartella temporanea dell'utente, presa dalle variabili TMP e TEMP, e lo esegue
/// da lì. Su alcuni PC un antivirus o un criterio di sicurezza blocca l'esecuzione dei programmi in %TEMP%, e l'installer
/// si ferma subito con «Impossibile eseguire un file nella cartella temporanea… Errore 5: Accesso negato» (codice 1,
/// nessun log). Accanto all'installer invece eseguire è permesso, perché il loader è appena partito da lì. Per questo
/// l'installer riceve TMP e TEMP che puntano a una cartella nuova accanto a sé, che si cancella alla fine.
/// Inno Setup legge TMP e TEMP solo se non gira come SYSTEM (lì usa C:\Windows\SystemTemp): impostarle non cambia nulla.
/// </summary>
public static class InstallerTemp
{
    /// <summary>Inizio del nome delle cartelle temporanee create accanto all'installer.</summary>
    public const string FolderPrefix = "tmp-installer-";

    /// <summary>Codice di uscita di Inno Setup quando non riesce a partire (per esempio il loader bloccato in %TEMP%).</summary>
    public const int SetupFailedToStart = 1;

    /// <summary>
    /// Crea una cartella temporanea nuova accanto a <paramref name="installerPath"/>, dopo aver tolto quelle lasciate da
    /// installazioni precedenti interrotte.
    /// </summary>
    public static string Create(string installerPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(installerPath))
                  ?? throw new ArgumentException("Percorso dell'installer senza cartella", nameof(installerPath));
        CleanStale(dir);
        var tmp = Path.Combine(dir, FolderPrefix + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(tmp);
        return tmp;
    }

    /// <summary>Fa usare <paramref name="tmp"/> come cartella temporanea al processo (serve UseShellExecute = false).</summary>
    public static void Apply(ProcessStartInfo psi, string tmp)
    {
        ArgumentNullException.ThrowIfNull(psi);
        if (psi.UseShellExecute)
            throw new InvalidOperationException("Le variabili d'ambiente non arrivano a un processo avviato con UseShellExecute.");
        psi.Environment["TMP"] = tmp;
        psi.Environment["TEMP"] = tmp;
    }

    /// <summary>Cancella le cartelle temporanee rimaste in <paramref name="dir"/> (quelle in uso restano dove sono).</summary>
    public static void CleanStale(string dir)
    {
        if (!Directory.Exists(dir))
            return;
        foreach (var old in Directory.GetDirectories(dir, FolderPrefix + "*"))
            Delete(old);
    }

    /// <summary>Cancella la cartella temporanea; se qualcosa la tiene ancora in uso la lascia (la toglie la volta dopo).</summary>
    public static void Delete(string tmp)
    {
        try
        {
            if (Directory.Exists(tmp))
                Directory.Delete(tmp, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Avvia l'installer con la sua cartella temporanea accanto e ne aspetta la fine: codice di uscita, oppure null se non
    /// finisce entro <paramref name="timeout"/> (in quel caso viene fermato).
    /// </summary>
    public static int? Run(string installerPath, string arguments, TimeSpan timeout, bool hideWindow = false)
    {
        var tmp = Create(installerPath);
        try
        {
            var psi = new ProcessStartInfo(installerPath)
            {
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = hideWindow,
                WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(installerPath))!,
            };
            Apply(psi, tmp);
            using var p = Process.Start(psi) ?? throw new IOException("Installer non avviato: " + installerPath);
            if (p.WaitForExit(timeout))
                return p.ExitCode;
            try { p.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            return null;
        }
        finally
        {
            Delete(tmp);
        }
    }
}
