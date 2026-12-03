using System.Runtime.CompilerServices;
using RdpManager.Core;

namespace RdpManager.Tests;

/// <summary>I test usano il nucleo anche senza toccare tipi di RdpManager: si collega a Windows (DPAPI, tasti) prima di tutto.</summary>
internal static class TestModuleInit
{
    [ModuleInitializer]
    internal static void Init()
    {
        PlatformInit.Register();
        IsolateUserData();
    }

    /// <summary>
    /// Le prove non scrivono mai nei dati veri dell'utente (connessioni, profilo VPN, registro): %APPDATA% e %LOCALAPPDATA%
    /// diventano una cartella temporanea, tolta a fine esecuzione.
    /// </summary>
    private static void IsolateUserData()
    {
        var root = Path.Combine(Path.GetTempPath(), "RdpManagerTests-" + Guid.NewGuid().ToString("N"));
        AppPaths.TestRoot = root;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        };
    }
}