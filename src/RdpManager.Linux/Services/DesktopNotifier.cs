using System.ComponentModel;
using System.Diagnostics;

namespace RdpManager.Linux.Services;

/// <summary>
/// Notifiche del desktop con <c>notify-send</c> (libnotify, c'è su GNOME, KDE, Xfce, Cinnamon…). Con un'azione al clic si
/// prova prima <c>--action</c> con <c>--wait</c> (libnotify 0.7.10 e successive): quando l'utente clicca la notifica,
/// notify-send scrive il nome dell'azione e finisce. Se non conosce quelle opzioni, la notifica parte senza clic.
/// </summary>
public static class DesktopNotifier
{
    private const string App = "RdpManager";
    private const string ClickAction = "default";

    /// <summary>Falso se <c>notify-send</c> non c'è: chi chiama dice la stessa cosa nella barra di stato.</summary>
    public static bool Show(string title, string body, Action? onClick)
    {
        if (FindOnPath("notify-send") is not { } exe)
            return false;
        _ = Task.Run(() => RunAsync(exe, title, body, onClick));
        return true;
    }

    private static async Task RunAsync(string exe, string title, string body, Action? onClick)
    {
        try
        {
            if (onClick is not null)
            {
                using var p = Start(exe, title, body, withAction: true);
                if (p is null)
                    return;
                var line = await p.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                await p.WaitForExitAsync().ConfigureAwait(false);
                if (line?.Trim() == ClickAction)
                {
                    onClick();
                    return;
                }
                if (p.ExitCode == 0)
                    return; // chiusa senza clic
                // notify-send vecchio: non conosce --action o --wait, e non ha mostrato niente
            }
            using var plain = Start(exe, title, body, withAction: false);
            if (plain is not null)
                await plain.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            RdpManager.Core.AppLog.Default?.Info("Notifica del desktop non riuscita: " + ex.Message);
        }
    }

    private static Process? Start(string exe, string title, string body, bool withAction)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = withAction,
            RedirectStandardError = true, // nessuno la legge a schermo; un errore di opzioni non sporca il terminale
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("--app-name=" + App);
        psi.ArgumentList.Add("--icon=folder-download");
        if (withAction)
        {
            psi.ArgumentList.Add("--action=" + ClickAction + "=Apri la cartella");
            psi.ArgumentList.Add("--wait");
        }
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(title);
        psi.ArgumentList.Add(body);
        var p = Process.Start(psi);
        if (p is not null)
            _ = p.StandardError.ReadToEndAsync(); // svuota il pipe, così il processo non si blocca
        return p;
    }

    private static string? FindOnPath(string name)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir, name);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }
}
