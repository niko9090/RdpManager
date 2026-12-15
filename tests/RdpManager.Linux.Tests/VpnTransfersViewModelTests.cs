using RdpManager.Core;
using RdpManager.Linux.Features;
using RdpManager.Linux.ViewModels;
using RdpManager.Linux.ViewModels.Settings;

namespace RdpManager.Linux.Tests;

/// <summary>«Trasferimenti» nella Plancia di Linux: righe, «Pausa», «Riprendi», «Annulla» e la scelta dei pezzi alla volta.</summary>
public sealed class VpnTransfersViewModelTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(AppPaths.TestRoot!, "trasferimenti-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Server finto: i pezzi oltre il primo aspettano <see cref="Hold"/>.</summary>
    private sealed class FakeServer : IVpnFileServer
    {
        public readonly TaskCompletionSource Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<long> Puts = [];
        public readonly List<string> Deleted = [];
        public bool Completed;

        public Task<VpnUploadInfo> StartUploadAsync(string to, string name, long size, CancellationToken ct) =>
            Task.FromResult(new VpnUploadInfo("u1", 10, (size + 9) / 10));

        public async Task PutPartAsync(string id, long index, ReadOnlyMemory<byte> data, string sha256, Action<long>? progress, CancellationToken ct)
        {
            lock (Puts)
                Puts.Add(index);
            if (index >= 1)
                await Hold.Task.WaitAsync(ct);
        }

        public Task<VpnUploadStatus> GetUploadAsync(string id, CancellationToken ct) =>
            Task.FromResult(new VpnUploadStatus(id, "ufficio", "relazione.pdf", 30, 10, 3, "uploading", [0]));

        public Task CompleteUploadAsync(string id, CancellationToken ct)
        {
            Completed = true;
            return Task.CompletedTask;
        }

        public Task CancelUploadAsync(string id, CancellationToken ct)
        {
            Deleted.Add(id);
            return Task.CompletedTask;
        }

        public Task SendWholeAsync(string to, string name, Stream content, Action<long>? progress, CancellationToken ct) => Task.CompletedTask;
        public Task<string?> ReadRangeAsync(string fileId, long offset, Memory<byte> buffer, Action<long>? progress, CancellationToken ct) =>
            Task.FromResult<string?>(null);
        public Task DoneAsync(string fileId, CancellationToken ct) => Task.CompletedTask;
        public Task RejectAsync(string fileId, CancellationToken ct) => Task.CompletedTask;
        public Task<string> AcceptWholeAsync(IncomingFile file, string folder, Action<long>? progress, CancellationToken ct) =>
            Task.FromResult("");
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
            await Task.Delay(10);
        Assert.True(condition(), "condizione non arrivata in tempo");
    }

    private string NewFile()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "relazione.pdf");
        File.WriteAllBytes(path, new byte[30]);
        return path;
    }

    [Fact]
    public async Task InviaFile_ConITrasferimenti_ComparelaRiga_PausaRiprendiEAnnulla()
    {
        var server = new FakeServer();
        using var manager = new VpnTransferManager(server, Path.Combine(_dir, "stato"), () => 1, log: _ => { });
        var transfers = new VpnTransfersViewModel(manager, now: () => Now);
        var dashboard = new VpnDashboardViewModel(() => true,
            _ => Task.FromResult<IReadOnlyList<VpnDashboardDevice>>([new("ufficio", "10.66.0.3/32", true, Now)]), () => Now,
            pickFile: _ => Task.FromResult<string?>(NewFile()), transfers: transfers);
        await dashboard.RefreshAsync();
        dashboard.Selected = dashboard.Rows[0];
        Assert.True(dashboard.HasTransfersFeature);
        Assert.False(transfers.HasItems);

        await dashboard.SendFileAsync();

        Assert.Equal("Invio di «relazione.pdf» a ufficio cominciato.", dashboard.SendInfoText);
        var item = Assert.Single(transfers.Items);
        Assert.True(transfers.HasItems);
        Assert.Equal("«relazione.pdf» a ufficio", item.Title);
        await Until(() => server.Puts.Contains(1));
        transfers.Tick();
        Assert.True(item.Percent >= 33);
        Assert.True(item.CanPause);
        Assert.True(item.ShowPause);

        item.PauseCommand.Execute(null);
        await Until(() => manager.Transfers.Single().State == VpnTransferState.Paused);
        transfers.Tick();
        Assert.True(item.CanResume);
        Assert.False(item.ShowPause);
        Assert.StartsWith("In pausa", item.StatusText);

        item.CancelCommand.Execute(null);
        await Until(() => manager.Transfers.Count == 0);
        transfers.Tick();
        Assert.Empty(transfers.Items);
        Assert.False(transfers.HasItems);
        Assert.Equal(["u1"], server.Deleted);
        dashboard.Cancel();
    }

    [Fact]
    public async Task Riprendi_ManderaSoloIPezziCheMancano_PoiLaRigaSparisce()
    {
        var server = new FakeServer();
        using var manager = new VpnTransferManager(server, Path.Combine(_dir, "stato"), () => 1, log: _ => { });
        var transfers = new VpnTransfersViewModel(manager, now: () => Now);
        transfers.Send("ufficio", "Ufficio", NewFile());
        await Until(() => server.Puts.Contains(1));
        transfers.Items[0].PauseCommand.Execute(null);
        await Until(() => manager.Transfers.Single().State == VpnTransferState.Paused);
        server.Hold.SetResult();

        transfers.Tick();
        transfers.Items[0].ResumeCommand.Execute(null);
        await Until(() => manager.Transfers.Count == 0);
        transfers.Tick();

        Assert.True(server.Completed);
        Assert.Equal(1, server.Puts.Count(i => i == 0));          // il pezzo 0 il server l'aveva già
        Assert.Empty(transfers.Items);
    }

    [Fact]
    public void Impostazioni_PezziAllaVolta_NellaPaginaGenerale()
    {
        var settings = new AppSettings();
        var vm = new SettingsViewModel(settings, "/x/c.json");
        var general = vm.Pages.OfType<GeneralePageViewModel>().Single();
        Assert.Equal(["1", "2", "3", "4", "5", "6", "7", "8"], general.Files.PartChoices);
        Assert.Equal(4, general.Files.Parts);
        Assert.Contains(general.Files, vm.Sections);

        general.Files.PartsIndex = 1;
        foreach (var section in vm.Sections)
            section.Apply();

        Assert.Equal(2, settings.FileTransferParts);
    }
}
