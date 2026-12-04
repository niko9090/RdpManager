using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using RdpManager.Core;
using RdpManager.UI;
using RdpManager.Vpn;

namespace RdpManager.Tests;

/// <summary>Prova con un installer di Inno Setup vero (compilato al momento, installa un file in una cartella di prova): serve ISCC.</summary>
public sealed class InnoSetupFactAttribute : FactAttribute
{
    public InnoSetupFactAttribute()
    {
        if (DummyInnoInstaller.FindIscc() is null)
            Skip = "Prova con un installer di Inno Setup vero: serve Inno Setup 6 (ISCC.exe).";
    }
}

/// <summary>
/// Come <see cref="InnoSetupFactAttribute"/>, ma solo senza diritti di amministratore, come sui PC dove l'installer si
/// bloccava. Da amministratore (le macchine di GitHub) Inno Setup crea una cartella temporanea «protetta», con permessi
/// propri, e il blocco simulato con i permessi della cartella non la raggiunge: la prova non direbbe nulla.
/// </summary>
public sealed class InnoSetupNotElevatedFactAttribute : FactAttribute
{
    public InnoSetupNotElevatedFactAttribute()
    {
        if (DummyInnoInstaller.FindIscc() is null)
            Skip = "Prova con un installer di Inno Setup vero: serve Inno Setup 6 (ISCC.exe).";
        else if (DummyInnoInstaller.IsElevated)
            Skip = "Da amministratore Inno Setup protegge la sua cartella temporanea: il blocco si prova solo da utente normale.";
    }
}

/// <summary>
/// Un installer minimo di Inno Setup, compilato una volta per classe: nessun registro, nessun disinstallatore, copia solo
/// un file di testo nella cartella indicata con /DIR (o in <see cref="DefaultDir"/>).
/// </summary>
public sealed class DummyInnoInstaller : IDisposable
{
    public string Folder { get; } = Path.Combine(Path.GetTempPath(), "RdpManagerInno-" + Guid.NewGuid().ToString("N"));
    public string SetupPath => Path.Combine(Folder, "setup", "ProvaTemp-Setup.exe");
    public string DefaultDir => Path.Combine(Folder, "predefinita");
    public const string PayloadName = "prova.txt";

    /// <summary>Vero se le prove girano da amministratore con i diritti attivi (sulle macchine di GitHub sempre).</summary>
    public static bool IsElevated
    {
        get
        {
            using var me = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    /// <summary>
    /// Il registro dell'installer dice dove ha messo la sua cartella temporanea: «Created temporary directory: …», oppure
    /// «Created protected temporary directory: …» quando gira da amministratore.
    /// </summary>
    public static void AssertTempDirectoryUnder(string logText, string expectedPrefix)
        => Assert.Matches(@"Created (protected )?temporary directory: " + System.Text.RegularExpressions.Regex.Escape(expectedPrefix), logText);

    public static string? FindIscc()
    {
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
        {
            var path = Path.Combine(root, "Inno Setup 6", "ISCC.exe");
            if (File.Exists(path))
                return path;
        }
        return null;
    }

    public DummyInnoInstaller()
    {
        if (FindIscc() is not { } iscc)
            return;
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, PayloadName), "prova della cartella temporanea");
        var script = Path.Combine(Folder, "prova.iss");
        File.WriteAllText(script, $"""
            [Setup]
            AppId=RdpManagerProvaCartellaTemporanea
            AppName=RdpManagerProvaTemp
            AppVersion=1.0
            PrivilegesRequired=lowest
            DefaultDirName={DefaultDir}
            DisableDirPage=yes
            DisableProgramGroupPage=yes
            Uninstallable=no
            OutputDir=setup
            OutputBaseFilename=ProvaTemp-Setup
            [Files]
            Source: "{PayloadName}"; DestDir: "{"{app}"}"
            """);
        var psi = new ProcessStartInfo(iscc) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("/Q");
        psi.ArgumentList.Add(script);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEndAsync();
        var errors = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0 || !File.Exists(SetupPath))
            throw new InvalidOperationException($"ISCC non ha compilato l'installer di prova ({p.ExitCode}): {output.Result} {errors}");
    }

    /// <summary>Una cartella dove i file creati dentro non si possono eseguire, come %TEMP% sui PC con l'antivirus che la blocca.</summary>
    public string CreateNoExecuteFolder()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Folder, "temp-bloccata-" + Guid.NewGuid().ToString("N")[..6]));
        var acl = dir.GetAccessControl();
        using var me = WindowsIdentity.GetCurrent();
        acl.AddAccessRule(new FileSystemAccessRule(me.User!, FileSystemRights.ExecuteFile,
            InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly, AccessControlType.Deny));
        dir.SetAccessControl(acl);
        return dir.FullName;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Folder))
                Directory.Delete(Folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// «In alcuni PC l'installazione sulla cartella temporanea dà accesso negato e va in errore»: il loader di Inno Setup estrae il
/// suo motore in %TEMP% e lo esegue da lì; dove un antivirus lo vieta si ferma con «Errore 5: Accesso negato». Ora ogni
/// installer avviato da RdpManager riceve una cartella temporanea propria accanto a sé.
/// </summary>
public sealed class InstallerTempTests : IClassFixture<DummyInnoInstaller>, IDisposable
{
    private readonly DummyInnoInstaller _inno;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "RdpManagerInstTmp-" + Guid.NewGuid().ToString("N"));

    public InstallerTempTests(DummyInnoInstaller inno)
    {
        _inno = inno;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private string[] TempFolders(string dir) => Directory.GetDirectories(dir, InstallerTemp.FolderPrefix + "*");

    [Fact]
    public void Cartella_NuovaAccantoAllInstaller_ETolteQuelleRimaste()
    {
        var setup = Path.Combine(_dir, "Setup.exe");
        var leftover = Directory.CreateDirectory(Path.Combine(_dir, InstallerTemp.FolderPrefix + "vecchia")).FullName;
        File.WriteAllText(Path.Combine(leftover, "x.tmp"), "x");
        var other = Directory.CreateDirectory(Path.Combine(_dir, "altro")).FullName;

        var tmp = InstallerTemp.Create(setup);

        Assert.Equal(_dir, Path.GetDirectoryName(tmp));
        Assert.StartsWith(InstallerTemp.FolderPrefix, Path.GetFileName(tmp));
        Assert.True(Directory.Exists(tmp));
        Assert.False(Directory.Exists(leftover)); // resti di un'installazione interrotta
        Assert.True(Directory.Exists(other));     // il resto della cartella non si tocca
        InstallerTemp.Delete(tmp);
        Assert.False(Directory.Exists(tmp));
        InstallerTemp.Delete(tmp); // già tolta: nessun errore
    }

    [Fact]
    public void Variabili_TmpETemp_PuntanoAllaCartella_SoloSenzaShellExecute()
    {
        var psi = new ProcessStartInfo("setup.exe") { UseShellExecute = false };
        psi.Environment["TMP"] = @"C:\Users\x\AppData\Local\Temp";
        InstallerTemp.Apply(psi, @"D:\cartella\tmp-installer-1");
        Assert.Equal(@"D:\cartella\tmp-installer-1", psi.Environment["TMP"]);
        Assert.Equal(@"D:\cartella\tmp-installer-1", psi.Environment["TEMP"]);
        // Con ShellExecute (UAC) le variabili non arriverebbero: meglio un errore che un installer di nuovo in %TEMP%.
        Assert.Throws<InvalidOperationException>(() => InstallerTemp.Apply(new ProcessStartInfo("setup.exe") { UseShellExecute = true }, @"D:\t"));
    }

    [Theory]
    [InlineData(@"2026-12-04 10:12:01.120   Created temporary directory: C:\Users\x\AppData\Local\{0}\tmp-installer-a1b2c3d4e5f6\is-ABCDEFGHIJ.tmp")] // utente normale
    [InlineData(@"2026-12-04 11:13:52.706   Created protected temporary directory: C:\Users\x\AppData\Local\{0}\tmp-installer-a1b2c3d4e5f6\is-6JJJOL7D6I.tmp")] // amministratore (GitHub)
    public void RegistroInno_CartellaTemporanea_SiRiconosceDaUtenteEDaAmministratore(string lineFormat)
    {
        var folder = @"C:\Users\x\AppData\Local\App (prova)\tmp-installer-";
        DummyInnoInstaller.AssertTempDirectoryUnder(string.Format(lineFormat, "App (prova)"), folder);
        Assert.ThrowsAny<Exception>(() => DummyInnoInstaller.AssertTempDirectoryUnder(string.Format(lineFormat, "Altra"), folder));
    }

    [InnoSetupNotElevatedFact]
    public void InnoVero_ConTempBloccata_SiFermaComeSuiPcDelProblema()
    {
        // Controprova: riproduce il difetto (codice 1, nessun log) avviando l'installer come prima, con TMP e TEMP dell'utente.
        var blocked = _inno.CreateNoExecuteFolder();
        var log = Path.Combine(_dir, "bloccata.log");
        var psi = new ProcessStartInfo(_inno.SetupPath, $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR=\"{Path.Combine(_dir, "a")}\" /LOG=\"{log}\"")
        {
            UseShellExecute = false,
        };
        psi.Environment["TMP"] = blocked;
        psi.Environment["TEMP"] = blocked;
        using var p = Process.Start(psi)!;
        Assert.True(p.WaitForExit(60_000));
        Assert.Equal(InstallerTemp.SetupFailedToStart, p.ExitCode);
        Assert.False(File.Exists(log)); // non è nemmeno partito
        Assert.False(File.Exists(Path.Combine(_dir, "a", DummyInnoInstaller.PayloadName)));
    }

    [InnoSetupFact]
    public void InnoVero_ConLaCartellaPropria_InstallaEUsaQuellaAlPostoDiTemp()
    {
        var setup = Path.Combine(_dir, "updates", "ProvaTemp-Setup.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(setup)!);
        File.Copy(_inno.SetupPath, setup);
        var target = Path.Combine(_dir, "installata");
        var log = Path.Combine(_dir, "setup.log");

        var code = InstallerTemp.Run(setup, $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR=\"{target}\" /LOG=\"{log}\"", TimeSpan.FromMinutes(2));

        Assert.Equal(0, code);
        Assert.True(File.Exists(Path.Combine(target, DummyInnoInstaller.PayloadName)));
        var text = File.ReadAllText(log);
        DummyInnoInstaller.AssertTempDirectoryUnder(text, Path.Combine(_dir, "updates", InstallerTemp.FolderPrefix));
        Assert.Empty(TempFolders(Path.GetDirectoryName(setup)!)); // tolta alla fine
    }

    [InnoSetupFact]
    public void InnoVero_ProgrammaDiAggiornamento_UsaLaCartellaPropria()
    {
        var setup = Path.Combine(_dir, "updates", "ProvaTemp-Setup.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(setup)!);
        File.Copy(_inno.SetupPath, setup);
        var log = Path.Combine(_dir, "setup.log");

        var code = new SystemUpdateEnvironment().RunInstaller(setup,
            $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR=\"{Path.Combine(_dir, "agg")}\" /LOG=\"{log}\"", TimeSpan.FromMinutes(2));

        Assert.Equal(0, code);
        DummyInnoInstaller.AssertTempDirectoryUnder(File.ReadAllText(log), Path.Combine(_dir, "updates", InstallerTemp.FolderPrefix));
    }

    [InnoSetupFact]
    public void InnoVero_PassaggioAMarshmello_SenzaUac_UsaLaCartellaPropria()
    {
        var setup = Path.Combine(_dir, "migra", "ProvaTemp-Setup.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(setup)!);
        File.Copy(_inno.SetupPath, setup);
        var log = Path.Combine(_dir, "migra.log");

        var code = new ProcessMigraRunner(elevate: false).RunInstaller(setup,
            $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR=\"{Path.Combine(_dir, "m")}\" /LOG=\"{log}\"");

        Assert.Equal(0, code);
        DummyInnoInstaller.AssertTempDirectoryUnder(File.ReadAllText(log), Path.Combine(_dir, "migra", InstallerTemp.FolderPrefix));
        Assert.Empty(TempFolders(Path.GetDirectoryName(setup)!));
    }

    [InnoSetupFact]
    public void InnoVero_ModalitaElevata_EsegueLInstallerConLaCartellaPropria()
    {
        // La modalità che RdpManager esegue dopo l'UAC (qui senza UAC: l'elevazione la fa chi la avvia).
        var setup = Path.Combine(_dir, "installa", "ProvaTemp-Setup.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(setup)!);
        File.Copy(_inno.SetupPath, setup);

        var code = ElevatedInstallerCommand.Run([ElevatedInstallerCommand.Argument, setup, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART"]);

        Assert.Equal(0, code);
        Assert.True(File.Exists(Path.Combine(_inno.DefaultDir, DummyInnoInstaller.PayloadName)));
        Assert.Empty(TempFolders(Path.GetDirectoryName(setup)!));
    }

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CommandLineToArgvW(string cmdLine, out int numArgs);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);

    /// <summary>Come Windows divide la riga di comando negli argomenti di Main.</summary>
    private static string[] SplitLikeWindows(string arguments)
    {
        var argv = CommandLineToArgvW("RdpManager.exe " + arguments, out var n);
        try
        {
            return Enumerable.Range(1, n - 1).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))!).ToArray();
        }
        finally
        {
            LocalFree(argv);
        }
    }

    [Theory]
    [InlineData(@"C:\Users\Mario Rossi\AppData\Local\RdpManager\vpn\installa\RdpManagerVPN-Setup.exe", "/SILENT /SUPPRESSMSGBOXES /NORESTART")]
    [InlineData(@"C:\Users\x\AppData\Local\RdpManager\vpn\migra\RdpManagerVPN-Setup.exe", "/SILENT /SUPPRESSMSGBOXES /NORESTART /MIGRA=1")]
    [InlineData(@"D:\a\Setup.exe", "")]
    public void ModalitaElevata_ArgomentiArrivanoUgualiDopoLUac(string setup, string arguments)
    {
        var line = ElevatedInstallerCommand.BuildArguments(setup, arguments);
        var args = SplitLikeWindows(line);
        Assert.True(ElevatedInstallerCommand.IsMode(args));
        Assert.True(ElevatedInstallerCommand.TryParse(args, out var parsedSetup, out var parsedArgs));
        Assert.Equal(setup, parsedSetup);
        Assert.Equal(arguments, parsedArgs);
    }

    [Theory]
    [InlineData("relativo\\Setup.exe", "/SILENT")]
    [InlineData(@"C:\a\Setup.msi", "/SILENT")]
    [InlineData(@"C:\a\Set""up.exe", "/SILENT")]
    [InlineData(@"C:\a\Setup.exe", "/LOG=\"C:\\x.log\"")]
    [InlineData(@"C:\a\Setup.exe", "/DIR=C:\\x\\")]
    public void ModalitaElevata_PercorsiOArgomentiStrani_SiRifiutano(string setup, string arguments)
    {
        Assert.Throws<ArgumentException>(() => ElevatedInstallerCommand.BuildArguments(setup, arguments));
        Assert.False(ElevatedInstallerCommand.TryParse([ElevatedInstallerCommand.Argument, setup, arguments], out _, out _));
        Assert.Equal(ElevatedInstallerCommand.InvalidArguments, ElevatedInstallerCommand.Run([ElevatedInstallerCommand.Argument, setup, arguments]));
    }

    [Fact]
    public void ModalitaElevata_SoloEsattamenteTreArgomenti_ELInstallerDeveEsserci()
    {
        var missing = Path.Combine(_dir, "manca", "Setup.exe");
        Assert.False(ElevatedInstallerCommand.TryParse([ElevatedInstallerCommand.Argument, missing], out _, out _));
        Assert.False(ElevatedInstallerCommand.TryParse([ElevatedInstallerCommand.Argument, missing, "/SILENT", "x"], out _, out _));
        Assert.False(ElevatedInstallerCommand.IsMode(["--aggiorna", missing, "/SILENT"]));
        Assert.Equal(ElevatedInstallerCommand.InstallerNotFound, ElevatedInstallerCommand.Run([ElevatedInstallerCommand.Argument, missing, "/SILENT"]));
    }

    [Fact]
    public void ModalitaElevata_AvvioConUac_DiRdpManagerStesso()
    {
        var psi = ElevatedInstallerCommand.ElevatedStartInfo(@"C:\Programs\RdpManager\RdpManager.exe", @"C:\d\vpn\installa\Setup.exe", "/SILENT");
        Assert.Equal(@"C:\Programs\RdpManager\RdpManager.exe", psi.FileName);
        Assert.True(psi.UseShellExecute);
        Assert.Equal("runas", psi.Verb);
        Assert.Equal(@"C:\d\vpn\installa", psi.WorkingDirectory);
        Assert.StartsWith(ElevatedInstallerCommand.Argument + " ", psi.Arguments);
    }

    [Fact]
    public void ScaricaEInstallaMarshmello_NonScaricaPiuInTemp()
    {
        // Sotto la cartella dati dell'app (%LOCALAPPDATA%\RdpManager), che fuori dalle prove non è mai dentro %TEMP%.
        Assert.Equal(Path.Combine(AppPaths.DataFolder, "vpn", "installa"), MainForm.MarshmelloVpnInstallFolder);
        var realData = AppPaths.ResolveData(true, _ => null, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        Assert.False(InstallLocation.IsSameOrInside(realData, Path.GetTempPath()));
    }
}
