using System.Text;
using RdpManager.Core;

namespace RdpManager.Linux.Features;

/// <summary>
/// «Avvia all'accesso» su Linux: una voce in ~/.config/autostart (specifica «Desktop Application Autostart») che apre
/// RdpManager nascosto nell'area di notifica (<see cref="HiddenArgument"/>), così la VPN automatica riparte da sola dopo un
/// riavvio. C'è con l'impostazione accesa (lo è di base) e con la connessione automatica della VPN attiva, o col ruolo
/// «Gestore marshmelloVPN»; altrimenti si toglie. Si tocca solo la voce scritta da qui (riga <see cref="Marker"/>).
/// </summary>
public static class LinuxAutostart
{
    public const string FileName = "rdpmanager.desktop";

    /// <summary>L'argomento dell'avvio all'accesso: la finestra parte nascosta nell'area di notifica (o ridotta a icona).</summary>
    public const string HiddenArgument = "--nascosto";

    /// <summary>La riga che distingue la voce scritta da RdpManager da una dell'utente con lo stesso nome.</summary>
    public const string Marker = "X-RdpManager-Autostart=true";

    /// <summary>$XDG_CONFIG_HOME/autostart, se no ~/.config/autostart. Nelle prove: dentro <see cref="AppPaths.TestRoot"/>.</summary>
    public static string DefaultFolder(Func<string, string?>? env = null)
    {
        if (AppPaths.TestRoot is { } root)
            return Path.Combine(root, "autostart");
        env ??= Environment.GetEnvironmentVariable;
        var config = env("XDG_CONFIG_HOME") is { Length: > 0 } xdg && Path.IsPathRooted(xdg)
            ? xdg
            : Path.Combine(env("HOME") is { Length: > 0 } home ? home : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(config, "autostart");
    }

    /// <summary>La voce serve: impostazione accesa e connessione automatica della VPN attiva, o ruolo «Gestore marshmelloVPN».</summary>
    public static bool Wanted(bool setting, VpnProfile profile, AppRole role)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return setting && (VpnProvisioning.ShouldAutoConnect(profile) || role == AppRole.VpnManager);
    }

    /// <summary>
    /// Il programma da avviare: l'AppImage se si gira da lì (il percorso dentro l'AppImage cambia a ogni avvio), se no
    /// questo eseguibile. Null se non si sa.
    /// </summary>
    public static string? ExecPath(Func<string, string?> env, string? processPath)
    {
        ArgumentNullException.ThrowIfNull(env);
        return env("APPIMAGE") is { Length: > 0 } appImage && Path.IsPathRooted(appImage) ? appImage : processPath;
    }

    public static string EntryText(string exec) =>
        "[Desktop Entry]\n"
        + "Type=Application\n"
        + "Name=RdpManager\n"
        + "Comment=Desktop remoto e marshmelloVPN, nell'area di notifica\n"
        + "Exec=" + QuoteExec(exec) + " " + HiddenArgument + "\n"
        + "Terminal=false\n"
        + "X-GNOME-Autostart-enabled=true\n"
        + Marker + "\n";

    /// <summary>
    /// Mette la voce se <paramref name="wanted"/> (e <paramref name="exec"/> c'è), la toglie se no. Restituisce una riga per il
    /// registro quando cambia qualcosa ("" = niente). Una voce con lo stesso nome non scritta da qui non si tocca.
    /// </summary>
    public static string Apply(bool wanted, string folder, string? exec)
    {
        var path = Path.Combine(folder, FileName);
        var existing = File.Exists(path) ? File.ReadAllText(path) : null;
        if (existing is not null && !existing.Contains(Marker, StringComparison.Ordinal))
            return "";
        if (!wanted || string.IsNullOrEmpty(exec))
        {
            if (existing is null)
                return "";
            File.Delete(path);
            return "Avvio all'accesso: voce tolta (" + path + ").";
        }
        var text = EntryText(exec);
        if (existing == text)
            return "";
        Directory.CreateDirectory(folder);
        var temp = path + ".tmp";
        File.WriteAllText(temp, text, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
        return "Avvio all'accesso: voce " + (existing is null ? "creata" : "aggiornata") + " (" + path + ").";
    }

    /// <summary>
    /// Il programma per la riga Exec: % raddoppiato; fra virgolette se ha spazi o caratteri riservati, con \ davanti a
    /// " ` $ \ e poi ogni \ raddoppiato (la regola delle stringhe del file vale prima di quella delle virgolette).
    /// </summary>
    internal static string QuoteExec(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var text = path.Replace("%", "%%", StringComparison.Ordinal);
        if (text.IndexOfAny([' ', '\t', '"', '\'', '\\', '>', '<', '~', '|', '&', ';', '$', '*', '?', '#', '(', ')', '`']) < 0)
            return text;
        var quoted = new StringBuilder();
        foreach (var c in text)
        {
            if (c is '"' or '`' or '$' or '\\')
                quoted.Append('\\');
            quoted.Append(c);
        }
        return "\"" + quoted.ToString().Replace("\\", "\\\\", StringComparison.Ordinal) + "\"";
    }
}
