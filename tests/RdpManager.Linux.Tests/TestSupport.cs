using System.Runtime.CompilerServices;
using RdpManager.Core;
using RdpManager.Linux.Features;
using RdpManager.Linux.Platform;
using RdpManager.Platform.Linux;
using RdpManager.Linux.Services;
using RdpManager.Linux.Sessions;
using RdpManager.Linux.ViewModels;

namespace RdpManager.Linux.Tests;

internal static class TestModuleInit
{
    [ModuleInitializer]
    internal static void Init()
    {
        // Le prove non scrivono mai nei dati veri dell'utente (connessioni, profilo VPN, registro): tutto in una cartella
        // temporanea, tolta a fine esecuzione. Una prova che salvava nel percorso predefinito sostituiva il vpn.json vero.
        var root = Path.Combine(Path.GetTempPath(), "rdpm-linux-tests-" + Guid.NewGuid().ToString("N"));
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
        SecretStore.Current = new FileKeySecretStore(Path.Combine(root, "secret.key"));
        SecretStore.Current.Protect([1], null); // crea subito la chiave, prima che partano i test in parallelo
        KdfSettings.ExportIterations = 1000;
        KdfSettings.PinIterations = 10_000;
        KdfSettings.SyncIterations = 1000;
    }
}

[CollectionDefinition("Globali", DisableParallelization = true)]
public sealed class GlobaliCollection;

/// <summary>Cartella temporanea con il file dei dati di una prova.</summary>
internal sealed class TempData : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rdpm-linux-" + Guid.NewGuid().ToString("N"));

    public TempData() => Directory.CreateDirectory(_dir);

    public string FilePath => Path.Combine(_dir, "connections.json");

    public ConnectionStore Store => new(FilePath);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }
}

internal sealed class FakeDialogs : IDialogService
{
    public bool Confirm { get; set; } = true;
    public string? PromptAnswer { get; set; }
    public Action<ConnectionEditViewModel>? OnEdit { get; set; }
    public List<string> ConfirmMessages { get; } = [];

    public Task<bool> ConfirmAsync(string title, string message)
    {
        ConfirmMessages.Add(message);
        return Task.FromResult(Confirm);
    }

    public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;

    public Task<string?> PromptAsync(string title, string label, string initial) => Task.FromResult(PromptAnswer);

    public Task<bool> EditConnectionAsync(ConnectionEditViewModel editor)
    {
        OnEdit?.Invoke(editor);
        return Task.FromResult(editor.TryCommit());
    }

    public Task ShowProfilesAsync(ProfilesViewModel profiles) => Task.CompletedTask;

    public Task<bool> ShowSettingsAsync(SettingsViewModel settings) => Task.FromResult(false);
}

internal static class Seed
{
    public static void Write(ConnectionStore store, params RdpConnection[] connections)
    {
        var doc = new ConnectionsDocument();
        doc.Connections.AddRange(connections);
        store.Save(doc);
    }

    public static RdpConnection Conn(string name, string host, string group = "") =>
        new() { Name = name, Host = host, Group = group };

    /// <summary>
    /// Finestra principale per le prove: niente servizi veri. Shell finta (niente xdg-open), VPN con processi finti
    /// e .conf nella cartella temporanea, controllo aggiornamenti che risponde subito "non disponibile" (niente rete).
    /// </summary>
    public static MainWindowViewModel Main(TempData data, FakeDialogs? dialogs = null, ISessionHost? host = null, FakeShell? shell = null) =>
        new(data.Store, host ?? new PlaceholderSessionHost(), dialogs ?? new FakeDialogs(), shell ?? new FakeShell())
        {
            Ui = new NullShellUi(),
            VpnFactory = () => new LinuxWireGuard(new RecordingRunner(), Path.Combine(Path.GetDirectoryName(data.FilePath)!, "RdpManager.conf"), LinuxVpnBackend.NetworkManager),
            UpdateCheck = _ => Task.FromResult(UpdateCheckResult.Unavailable),
        };
}
