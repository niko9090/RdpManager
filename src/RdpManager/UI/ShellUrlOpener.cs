using System.ComponentModel;
using System.Diagnostics;
using RdpManager.Core;

namespace RdpManager.UI;

/// <summary>Apre un indirizzo web nel browser predefinito di Windows (la shell). Solo http e https.</summary>
internal sealed class ShellUrlOpener : IUrlOpener
{
    public bool OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return false;
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
