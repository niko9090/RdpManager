using RdpManager.Core;
using RdpManager.Linux.Features;
using RdpManager.Linux.ViewModels;
using RdpManager.Platform.Linux;

namespace RdpManager.Linux.Tests;

/// <summary>
/// Aggiornamento automatico senza domande su Linux (dalla 1.25): l'AppImage si sostituisce da sola e il programma si
/// riapre solo senza sessioni aperte; .deb e .rpm, che chiedono la password, restano a mano con una riga nella barra di
/// stato; se qualcosa non va, una riga nel registro e un tentativo al giorno. Mai finestre, mai sessioni chiuse.
/// Nella raccolta «Globali»: usa il registro globale (AppLog.Default), come le altre prove che lo cambiano.
/// </summary>
[Collection("Globali")]
public sealed class LinuxAutoUpdateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rdpm-auto-" + Guid.NewGuid().ToString("N"));

    public LinuxAutoUpdateTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        AppLog.Default = null;
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static ReleaseInfo Release(params string[] names) =>
        new("v99.0.0", new Version(99, 0, 0), "https://example.com/releases/tag/v99.0.0", "99")
        {
            Assets = [.. names.Select(n => new ReleaseAsset(n, "https://example.com/" + n, 10)), new ReleaseAsset("SHA256SUMS.txt", "https://example.com/s", 10)],
        };

    private string AttemptsFile => Path.Combine(_dir, "aggiornamento-automatico.json");

    private (MainWindowViewModel Vm, NullShellUi Ui, UpdateRunner Runner, UpdateSystem Sys, TempData Data) Make(ReleaseInfo release)
    {
        var data = new TempData();
        Seed.Write(data.Store, Seed.Conn("Uno", "uno.example.com"));
        var vm = Seed.Main(data);
        var ui = new NullShellUi { OfferAnswer = true };
        vm.Ui = ui;
        var runner = new UpdateRunner();
        var sys = new UpdateSystem { ProcessPath = "/tmp/.mount_x/usr/bin/RdpManager.Linux" };
        vm.Updater = new LinuxUpdater(runner, sys);
        vm.UpdateCheck = _ => Task.FromResult(new UpdateCheckResult(UpdateCheckStatus.NewerAvailable, release));
        vm.AutoInstallAttempts = new AutoInstallAttempts(AttemptsFile);
        vm.RelaunchQuietTime = TimeSpan.Zero;
        vm.RelaunchCheckInterval = TimeSpan.FromHours(1); // nelle prove si guarda a mano
        Assert.Equal(UpdateMode.AutomaticWithConfirmation, vm.Document.Settings.UpdateMode);
        return (vm, ui, runner, sys, data);
    }

    /// <summary>Un AppImage vero in una cartella temporanea (si sostituisce con un rename).</summary>
    private string FakeAppImage(UpdateSystem sys)
    {
        var path = Path.Combine(_dir, "RdpManager.AppImage");
        File.WriteAllText(path, "vecchia");
        sys.Env["APPIMAGE"] = path;
        sys.Files.Add(path);
        return path;
    }

    private string Downloaded(string text)
    {
        var path = Path.Combine(_dir, "scaricato-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public async Task AppImage_si_sostituisce_da_sola_senza_finestre_e_si_riapre_solo_senza_sessioni()
    {
        var release = Release("RdpManager-99.0.0-x86_64.AppImage");
        var (vm, ui, _, sys, data) = Make(release);
        using var _ = data;
        var appImage = FakeAppImage(sys);
        var file = Downloaded("nuova");
        vm.UpdateDownload = (_, _, _, _) => Task.FromResult(new UpdateDownloadResult(UpdateDownloadStatus.Verified, file, "ok", new string('a', 64)));
        bool exited = false;
        vm.ExitRequested += (_, _) => exited = true;
        vm.Connect(vm.Document.Connections[0]);
        Assert.Single(vm.Tabs);

        await vm.CheckUpdatesAsync(manual: false);

        Assert.Empty(ui.Offers);            // nessuna domanda
        Assert.Empty(ui.Progresses);        // nessuna finestra di avanzamento
        Assert.Empty(ui.UpdateMessages);    // nessun messaggio da chiudere
        Assert.Equal("nuova", File.ReadAllText(appImage));
        Assert.True(vm.RelaunchPending);
        Assert.Contains("si riapre da solo", vm.StatusMessage);

        // Con una sessione aperta non si chiude niente.
        Assert.False(vm.TryRelaunchAfterUpdate());
        Assert.False(exited);
        Assert.Null(sys.Relaunched);

        vm.CloseCurrentTabCommand.Execute(null);
        Assert.Empty(vm.Tabs);
        ui.InUse = true; // la finestra è quella attiva: si aspetta che l'utente vada altrove
        Assert.False(vm.TryRelaunchAfterUpdate());
        ui.InUse = false;
        Assert.True(vm.TryRelaunchAfterUpdate());
        Assert.Equal(appImage, sys.Relaunched);
        Assert.True(exited);
        Assert.False(vm.RelaunchPending);

        // Alla riapertura con la versione nuova: «Fatto!» una volta (qui la versione in uso fa da «nuova»).
        var reopened = new AutoInstallAttempts(AttemptsFile);
        Assert.Equal("99.0.0", reopened.Last!.Version);
        Assert.True(reopened.ConsumeSucceeded(new Version(99, 0, 0)));
    }

    [Fact]
    public async Task Deb_e_rpm_chiedono_la_password_quindi_solo_una_riga_nella_barra_di_stato()
    {
        var release = Release("rdpmanager_99.0.0_amd64.deb");
        var (vm, ui, runner, sys, data) = Make(release);
        using var _ = data;
        sys.ProcessPath = "/opt/rdpmanager/RdpManager.Linux";
        runner.Script = (f, a) => new ProcessResult(0, "", "");
        bool downloaded = false;
        vm.UpdateDownload = (_, _, _, _) => { downloaded = true; return Task.FromResult(new UpdateDownloadResult(UpdateDownloadStatus.Failed, null, "no")); };

        await vm.CheckUpdatesAsync(manual: false);

        Assert.Empty(ui.Offers);
        Assert.Empty(ui.UpdateMessages);
        Assert.False(downloaded);
        Assert.DoesNotContain(runner.Calls, c => c.File == "pkexec");
        Assert.Contains("password di amministratore", vm.StatusMessage);
        Assert.Contains("Controlla aggiornamenti", vm.StatusMessage);
        Assert.Null(new AutoInstallAttempts(AttemptsFile).Last);
    }

    [Fact]
    public async Task Installazione_non_riconosciuta_solo_la_riga_con_la_pagina()
    {
        var release = Release("RdpManager-99.0.0-x86_64.AppImage");
        var (vm, ui, _, sys, data) = Make(release);
        using var _ = data;
        sys.ProcessPath = "/home/u/build/RdpManager.Linux";
        await vm.CheckUpdatesAsync(manual: false);
        Assert.Empty(ui.Offers);
        Assert.Empty(ui.OpenedUrls);
        Assert.Contains(release.PageUrl, vm.StatusMessage);
    }

    [Fact]
    public async Task Se_non_riesce_una_riga_nel_registro_nessuna_finestra_e_un_tentativo_al_giorno()
    {
        AppLog.Default = new AppLog(Path.Combine(_dir, "logs"));
        var release = Release("RdpManager-99.0.0-x86_64.AppImage");
        var (vm, ui, _, sys, data) = Make(release);
        using var _ = data;
        var appImage = FakeAppImage(sys);
        int downloads = 0;
        vm.UpdateDownload = (_, _, _, _) =>
        {
            downloads++;
            return Task.FromResult(new UpdateDownloadResult(UpdateDownloadStatus.HashMismatch, null, "SHA256 diverso."));
        };

        await vm.CheckUpdatesAsync(manual: false);

        Assert.Equal(1, downloads);
        Assert.Empty(ui.Offers);
        Assert.Empty(ui.UpdateMessages);
        Assert.Empty(ui.OpenedUrls);
        Assert.Equal("vecchia", File.ReadAllText(appImage));
        Assert.False(vm.RelaunchPending);
        var line = Assert.Single(File.ReadAllLines(Path.Combine(_dir, "logs", AppLog.FileName)), l => l.Contains("non riuscito", StringComparison.Ordinal));
        Assert.Contains("Aggiornamento automatico a 99.0.0 non riuscito: scaricamento non riuscito: SHA256 diverso.", line);
        Assert.Contains("riprovo fra 24 ore", line);

        // Un altro avvio lo stesso giorno: niente secondo tentativo.
        var (again, againUi, _, againSys, againData) = Make(release);
        using var __ = againData;
        againSys.Env["APPIMAGE"] = appImage;
        againSys.Files.Add(appImage);
        again.UpdateDownload = vm.UpdateDownload;
        await again.CheckUpdatesAsync(manual: false);
        Assert.Equal(1, downloads);
        Assert.Empty(againUi.Offers);
    }

    [Fact]
    public async Task A_mano_con_sessioni_aperte_installa_ma_non_le_chiude()
    {
        var release = Release("rdpmanager_99.0.0_amd64.deb");
        var (vm, ui, runner, sys, data) = Make(release);
        using var _ = data;
        sys.ProcessPath = "/opt/rdpmanager/RdpManager.Linux";
        vm.UpdateDownload = (_, asset, _, _) =>
            Task.FromResult(new UpdateDownloadResult(UpdateDownloadStatus.Verified, "/tmp/" + asset.Name, "ok", new string('a', 64)));
        bool exited = false;
        vm.ExitRequested += (_, _) => exited = true;
        vm.Connect(vm.Document.Connections[0]);

        await vm.CheckUpdatesAsync(manual: true);

        Assert.Contains(runner.Calls, c => c.File == "pkexec");
        Assert.False(exited);
        Assert.Null(sys.Relaunched);
        Assert.Single(vm.Tabs);
        Assert.Contains("Le sessioni aperte restano", Assert.Single(ui.UpdateMessages).Message);
        Assert.True(vm.RelaunchPending);

        vm.CloseCurrentTabCommand.Execute(null);
        Assert.True(vm.TryRelaunchAfterUpdate());
        Assert.Equal("/usr/bin/rdpmanager", sys.Relaunched);
        Assert.True(exited);
    }
}
