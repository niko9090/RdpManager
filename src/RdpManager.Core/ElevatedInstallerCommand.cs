using System.Diagnostics;

namespace RdpManager.Core;

/// <summary>
/// «RdpManager.exe --esegui-installer &lt;installer&gt; &lt;argomenti&gt;», avviato con UAC (verbo «runas») per un installer che chiede
/// i diritti di amministratore. Un processo elevato non riceve le variabili d'ambiente di chi lo avvia: TMP e TEMP
/// tornerebbero quelle dell'utente, cioè %TEMP%, dove su alcuni PC eseguire è vietato (vedi <see cref="InstallerTemp"/>).
/// Per questo la cartella temporanea propria la imposta questo processo, già elevato, prima di avviare l'installer, e ne
/// restituisce il codice di uscita. Chi può farlo partire deve comunque passare dal consenso UAC, come per l'installer
/// stesso: non dà più diritti di quanti ne dia avviare l'installer con «runas».
/// </summary>
public static class ElevatedInstallerCommand
{
    public const string Argument = "--esegui-installer";

    /// <summary>Quanto si aspetta l'installer prima di fermarlo (come per gli altri installer avviati da RdpManager).</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(15);

    /// <summary>Codice di uscita con argomenti non validi (ERROR_INVALID_PARAMETER: nessun installer di Inno Setup lo usa).</summary>
    public const int InvalidArguments = 87;

    /// <summary>Codice di uscita se l'installer non c'è (ERROR_FILE_NOT_FOUND).</summary>
    public const int InstallerNotFound = 2;

    /// <summary>Codice di uscita se l'installer non finisce in tempo.</summary>
    public const int TimedOut = -1;

    public static bool IsMode(IReadOnlyList<string> args) =>
        args.Count > 0 && string.Equals(args[0], Argument, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// La riga di comando per avviare questa modalità. Percorso e argomenti vanno ciascuno tra virgolette: non possono
    /// contenerne (un percorso di Windows non ne ha mai) né finire con «\», che altrimenti toglierebbe la virgoletta finale.
    /// </summary>
    public static string BuildArguments(string installerPath, string arguments)
    {
        if (!IsValid(installerPath, arguments))
            throw new ArgumentException("Percorso o argomenti dell'installer non validi per la modalità elevata.");
        return $"{Argument} \"{installerPath}\" \"{arguments}\"";
    }

    /// <summary>L'avvio elevato di <paramref name="selfExe"/> (questo programma) in modalità installer.</summary>
    public static ProcessStartInfo ElevatedStartInfo(string selfExe, string installerPath, string arguments) =>
        new(selfExe, BuildArguments(installerPath, arguments))
        {
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(installerPath))!,
        };

    /// <summary>Legge gli argomenti scritti da <see cref="BuildArguments"/>; falso se non sono esattamente quelli.</summary>
    public static bool TryParse(IReadOnlyList<string> args, out string installerPath, out string arguments)
    {
        installerPath = arguments = "";
        if (args.Count != 3 || !IsMode(args) || !IsValid(args[1], args[2]))
            return false;
        installerPath = args[1];
        arguments = args[2];
        return true;
    }

    /// <summary>Esegue la modalità: avvia l'installer con la sua cartella temporanea accanto e ne restituisce il codice.</summary>
    public static int Run(IReadOnlyList<string> args)
    {
        if (!TryParse(args, out var installer, out var arguments))
            return InvalidArguments;
        if (!File.Exists(installer))
            return InstallerNotFound;
        return InstallerTemp.Run(installer, arguments, Timeout) ?? TimedOut;
    }

    private static bool IsValid(string installerPath, string arguments) =>
        !string.IsNullOrWhiteSpace(installerPath)
        && Path.IsPathFullyQualified(installerPath)
        && installerPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
        && !installerPath.Contains('"')
        && !arguments.Contains('"')
        && !arguments.EndsWith('\\');
}
