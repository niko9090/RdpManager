using System.Globalization;
using System.Text.Json;

namespace RdpManager.Core;

/// <summary>
/// L'ultimo tentativo di installare da solo un aggiornamento (dalla 1.25): uno al giorno, così un aggiornamento che non
/// riesce non si ripete a ogni avvio o a ogni chiusura. Sta in un file locale, <see cref="DefaultPath"/>, e non nelle
/// impostazioni, che si sincronizzano fra i PC. Se il file non si scrive, il tentativo resta ricordato in memoria; senza
/// file (<c>null</c>, le finestre delle prove) si ricorda solo in memoria.
/// </summary>
public sealed class AutoInstallAttempts(string? path)
{
    /// <summary>Quanto si aspetta dopo un tentativo prima del successivo.</summary>
    public static readonly TimeSpan RetryInterval = TimeSpan.FromHours(24);

    /// <summary>%LOCALAPPDATA%\RdpManager\aggiornamento-automatico.json (su Linux ~/.local/share/RdpManager).</summary>
    public static string DefaultPath => Path.Combine(AppPaths.DataFolder, "aggiornamento-automatico.json");

    /// <param name="Version">Versione che si è provato a installare (tre numeri).</param>
    /// <param name="Utc">Quando.</param>
    public sealed record Attempt(string Version, DateTime Utc);

    private Attempt? _memory;

    public string? FilePath { get; } = path;

    /// <summary>L'ultimo tentativo (null se non ce n'è uno, o se il file è rovinato).</summary>
    public Attempt? Last => _memory ?? Read();

    /// <summary>
    /// Vero se adesso si può provare: nessun tentativo, l'ultimo era per una versione che è già quella in uso (quindi è
    /// riuscito) o più vecchia, oppure sono passate 24 ore. Se l'orologio è tornato indietro rispetto al tentativo, si può.
    /// </summary>
    public bool CanTry(Version running, DateTime utcNow)
    {
        if (Last is not { } last)
            return true;
        if (!System.Version.TryParse(last.Version, out var tried) || AppInfo.Normalize(tried) <= AppInfo.Normalize(running))
            return true;
        return utcNow < last.Utc || utcNow - last.Utc >= RetryInterval;
    }

    /// <summary>Ricorda il tentativo di installare <paramref name="target"/> (prima di cominciare: anche un'uscita a metà conta).</summary>
    public void Record(Version target, DateTime utcNow)
    {
        _memory = new Attempt(AppInfo.Normalize(target).ToString(3), DateTime.SpecifyKind(utcNow, DateTimeKind.Utc));
        if (FilePath is null)
            return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new Dto
            {
                Version = _memory.Version,
                Utc = _memory.Utc.ToString("O", CultureInfo.InvariantCulture),
            }));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Default?.Warning("Tentativo dell'aggiornamento automatico non salvato: " + ex.Message);
        }
    }

    /// <summary>
    /// Vero una volta sola dopo un aggiornamento automatico riuscito: l'ultimo tentativo era proprio la versione in uso.
    /// Il tentativo si dimentica (serve a Linux per dire «Fatto!», dove non c'è un argomento di riapertura).
    /// </summary>
    public bool ConsumeSucceeded(Version running)
    {
        if (Last is not { } last || !System.Version.TryParse(last.Version, out var tried)
            || AppInfo.Normalize(tried) != AppInfo.Normalize(running))
            return false;
        _memory = null;
        if (FilePath is null)
            return true;
        try
        {
            File.Delete(FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Default?.Warning("Tentativo dell'aggiornamento automatico non cancellato: " + ex.Message);
        }
        return true;
    }

    private Attempt? Read()
    {
        if (FilePath is null)
            return null;
        try
        {
            if (!File.Exists(FilePath))
                return null;
            var dto = JsonSerializer.Deserialize<Dto>(File.ReadAllText(FilePath));
            if (dto?.Version is not { Length: > 0 } version
                || !DateTime.TryParse(dto.Utc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc))
                return null;
            return new Attempt(version, utc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private sealed class Dto
    {
        public string? Version { get; set; }
        public string? Utc { get; set; }
    }
}

/// <summary>Perché l'aggiornamento automatico non si installa adesso (<see cref="None"/>: si può).</summary>
public enum AutoInstallWait
{
    None,
    /// <summary>Nessun aggiornamento pronto, o aggiornamenti non automatici.</summary>
    NothingReady,
    /// <summary>Già provato nelle ultime 24 ore.</summary>
    TriedToday,
    /// <summary>L'utente ha scelto «Più tardi» o «Alla chiusura» nella striscia.</summary>
    Postponed,
    /// <summary>Un'altra operazione in corso (chiusura, aggiornamento a mano, copia di riserva).</summary>
    Busy,
    /// <summary>Ci sono sessioni aperte (anche solo una scheda): mai chiuderle.</summary>
    SessionsOpen,
    /// <summary>C'è un'altra finestra di RdpManager aperta (impostazioni, plancia, un dialogo).</summary>
    OtherWindowOpen,
    /// <summary>Non è passato abbastanza tempo dall'ultima sessione chiusa (o dall'avvio).</summary>
    NotQuietYet,
    /// <summary>La finestra è davanti e l'utente la sta usando.</summary>
    WindowInUse,
    /// <summary>La VPN integrata è accesa e chiudere RdpManager la spegnerebbe.</summary>
    VpnOn,
    /// <summary>Un altro RdpManager gira dalla stessa cartella: l'installer lo chiuderebbe.</summary>
    OtherInstance,
}

/// <summary>Lo stato che decide l'aggiornamento automatico (lo raccolgono la finestra di Windows e il modello di Linux).</summary>
/// <param name="OpenSessions">Sessioni aperte (schede e finestre staccate, connesse o no).</param>
/// <param name="QuietFor">Da quanto non ci sono sessioni, finestre o lavori in corso.</param>
/// <param name="WindowInFront">La finestra di RdpManager è quella in primo piano.</param>
/// <param name="UserIdle">Da quanto l'utente non tocca tastiera e mouse.</param>
public readonly record struct AutoInstallState(
    bool CanTry,
    bool Postponed,
    bool Busy,
    int OpenSessions,
    bool OtherWindowOpen,
    TimeSpan QuietFor,
    bool WindowInFront,
    TimeSpan UserIdle);

/// <summary>
/// Quando l'aggiornamento automatico (dalla 1.25) può chiudere RdpManager, installare e riaprirlo senza chiedere niente:
/// nessuna sessione aperta da almeno <see cref="QuietTime"/>, nessun'altra finestra, e la finestra non in uso.
/// Con sessioni aperte non si chiude mai niente: si installa quando si chiude l'ultima, o alla chiusura del programma.
/// </summary>
public static class AutoInstallPolicy
{
    /// <summary>
    /// Quanto deve restare senza sessioni prima di installare: copre le sessioni riaperte all'avvio, una riconnessione,
    /// il passaggio da un PC all'altro.
    /// </summary>
    public static readonly TimeSpan QuietTime = TimeSpan.FromMinutes(1);

    /// <summary>Con la finestra in primo piano, quanto deve restare fermo l'utente: non si chiude sotto le mani di chi la usa.</summary>
    public static readonly TimeSpan UserAway = TimeSpan.FromMinutes(2);

    public static AutoInstallWait Check(AutoInstallState s, TimeSpan quietTime)
    {
        if (!s.CanTry)
            return AutoInstallWait.TriedToday;
        if (s.Postponed)
            return AutoInstallWait.Postponed;
        if (s.Busy)
            return AutoInstallWait.Busy;
        if (s.OpenSessions > 0)
            return AutoInstallWait.SessionsOpen;
        if (s.OtherWindowOpen)
            return AutoInstallWait.OtherWindowOpen;
        if (s.QuietFor < quietTime)
            return AutoInstallWait.NotQuietYet;
        if (s.WindowInFront && s.UserIdle < UserAway)
            return AutoInstallWait.WindowInUse;
        return AutoInstallWait.None;
    }
}
