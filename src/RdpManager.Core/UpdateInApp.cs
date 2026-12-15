using System.Drawing;
using System.Globalization;

namespace RdpManager.Core;

/// <summary>
/// Aspetto della finestra principale appena chiusa per «Aggiorna ora» (o «Alla chiusura»): il programma di aggiornamento
/// apre la sua finestra senza bordi esattamente lì, con gli stessi colori, così sembra lo stesso programma che continua.
/// Passa con l'argomento facoltativo <see cref="Argument"/> (dalla 1.23.0); senza, o con un valore rovinato, la finestra
/// va al centro dello schermo con il tema chiaro: l'aspetto non deve mai fermare l'aggiornamento.
/// </summary>
/// <param name="X">Bordo sinistro della parte visibile della finestra, in pixel dello schermo (anche negativo: secondo monitor a sinistra).</param>
/// <param name="Y">Bordo superiore.</param>
/// <param name="Width">Larghezza in pixel.</param>
/// <param name="Height">Altezza in pixel.</param>
/// <param name="Dark">Tema scuro (altrimenti chiaro).</param>
public sealed record UpdateWindowLook(int X, int Y, int Width, int Height, bool Dark)
{
    public const string Argument = "--finestra";

    /// <summary>Lato massimo accettato: oltre è un valore rovinato, non una finestra.</summary>
    public const int MaxSide = 32_000;

    public Rectangle Bounds => new(X, Y, Width, Height);

    /// <summary>«X,Y,L,A,scuro|chiaro», con i numeri scritti senza separatori delle migliaia.</summary>
    public string ToArgument() => string.Join(",",
        X.ToString(CultureInfo.InvariantCulture), Y.ToString(CultureInfo.InvariantCulture),
        Width.ToString(CultureInfo.InvariantCulture), Height.ToString(CultureInfo.InvariantCulture), Dark ? "scuro" : "chiaro");

    /// <summary>Legge <see cref="ToArgument"/>; null se manca o non è valido.</summary>
    public static UpdateWindowLook? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 5)
            return null;
        var numbers = new int[4];
        for (int i = 0; i < 4; i++)
            if (!int.TryParse(parts[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out numbers[i]) || Math.Abs(numbers[i]) > MaxSide)
                return null;
        bool? dark = parts[4].ToLowerInvariant() switch { "scuro" => true, "chiaro" => false, _ => null };
        if (dark is null || numbers[2] <= 0 || numbers[3] <= 0)
            return null;
        return new UpdateWindowLook(numbers[0], numbers[1], numbers[2], numbers[3], dark.Value);
    }
}

/// <summary>Dove mettere la finestra del programma di aggiornamento (la parte di calcolo, senza Windows Forms).</summary>
public static class UpdateWindowPlacement
{
    /// <summary>Misura senza aspetto (o con una posizione che non si vede più): al centro dello schermo principale.</summary>
    public static readonly Size DefaultSize = new(640, 400);

    /// <summary>Sotto questa misura il logo e il testo non ci stanno: la finestra si allarga intorno al suo centro.</summary>
    public static readonly Size MinimumSize = new(420, 260);

    /// <param name="look">Aspetto della finestra principale (null = argomento assente o non valido).</param>
    /// <param name="screens">Aree degli schermi collegati adesso.</param>
    /// <param name="primary">Area di lavoro dello schermo principale.</param>
    public static Rectangle Resolve(UpdateWindowLook? look, IReadOnlyList<Rectangle> screens, Rectangle primary)
    {
        if (look is null)
            return Centered(DefaultSize, primary);
        var r = look.Bounds;
        // Lo schermo dove se ne vede di più: se è quasi tutta fuori (monitor scollegato), al centro dello schermo principale.
        var best = screens.Select(s => (Screen: s, Seen: Rectangle.Intersect(s, r)))
            .OrderByDescending(x => (long)x.Seen.Width * x.Seen.Height).FirstOrDefault();
        if (best.Seen.Width < MinimumSize.Width / 2 || best.Seen.Height < MinimumSize.Height / 2)
            return Centered(DefaultSize, primary);
        var s = best.Screen;
        bool mostlySeen = (long)best.Seen.Width * best.Seen.Height * 10 >= (long)r.Width * r.Height * 6;
        if (mostlySeen && r.Width >= MinimumSize.Width && r.Height >= MinimumSize.Height)
            return r; // proprio dove era la finestra principale
        // Troppo piccola o in buona parte fuori dallo schermo: almeno la misura minima, al massimo lo schermo, tutta dentro
        // (il testo al centro deve vedersi).
        var grown = new Size(Math.Clamp(r.Width, MinimumSize.Width, Math.Max(MinimumSize.Width, s.Width)),
            Math.Clamp(r.Height, MinimumSize.Height, Math.Max(MinimumSize.Height, s.Height)));
        var center = new Point(r.X + r.Width / 2, r.Y + r.Height / 2);
        var g = new Rectangle(center.X - grown.Width / 2, center.Y - grown.Height / 2, grown.Width, grown.Height);
        int x = Math.Clamp(g.X, s.X, Math.Max(s.X, s.Right - g.Width));
        int y = Math.Clamp(g.Y, s.Y, Math.Max(s.Y, s.Bottom - g.Height));
        return new Rectangle(x, y, g.Width, g.Height);
    }

    private static Rectangle Centered(Size size, Rectangle area)
    {
        var w = Math.Min(size.Width, area.Width);
        var h = Math.Min(size.Height, area.Height);
        return new Rectangle(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h);
    }
}

/// <summary>Passi del programma di aggiornamento, per la sua finestra (vedi <see cref="UpdateRunner.Run"/>).</summary>
public enum UpdateRunStep
{
    /// <summary>Aspetta che RdpManager si chiuda.</summary>
    WaitingForApp,
    /// <summary>RdpManager è chiuso: verifica e installazione.</summary>
    Installing,
    /// <summary>Qualcosa non è andato: rimette la versione di prima dalla copia di riserva.</summary>
    RollingBack,
    /// <summary>Riapre RdpManager (la versione nuova, o quella di prima con il messaggio dell'errore).</summary>
    Reopening,
    /// <summary>Installata e verificata, senza riaprire («Alla chiusura»).</summary>
    Installed,
}

/// <summary>Passi dell'aggiornamento mostrati nella striscia della finestra principale, prima che si chiuda.</summary>
public enum UpdateAppStep
{
    /// <summary>Copia di riserva della versione in uso (è anche il programma di aggiornamento).</summary>
    Preparing,
    /// <summary>Disconnessione delle sessioni aperte.</summary>
    ClosingSessions,
    /// <summary>La finestra si chiude e parte l'installazione.</summary>
    Closing,
}

/// <summary>I testi dell'aggiornamento dentro il programma: striscia della finestra principale e finestra di installazione.</summary>
public static class UpdateTexts
{
    public const string WhatsNew = "Cosa c'è di nuovo";

    public const string TamperedInstaller =
        "L'installer scaricato non corrisponde più allo SHA256 verificato ed è stato cancellato: non viene avviato nulla.";

    /// <summary>La striscia quando l'aggiornamento è scaricato e verificato.</summary>
    public static string Offer(Version available) => $"RdpManager {available.ToString(3)} è pronto";

    /// <summary>Nella barra di stato, con gli aggiornamenti automatici (dalla 1.25): nessuna domanda, si installa da solo.</summary>
    public static string AutomaticReady(Version available) =>
        $"RdpManager {available.ToString(3)} è pronto: si installa da solo quando non ci sono sessioni aperte";

    /// <summary>La conferma prima di chiudere le sessioni aperte (si riaprono dopo l'aggiornamento).</summary>
    public static string ConfirmSessions(int open) => open == 1
        ? "La sessione aperta verrà chiusa e, dopo l'aggiornamento, riaperta. Aggiornare ora RdpManager?"
        : $"Le {open} sessioni aperte verranno chiuse e, dopo l'aggiornamento, riaperte. Aggiornare ora RdpManager?";

    public static string AppStep(UpdateAppStep step, Version target) => step switch
    {
        UpdateAppStep.Preparing => "Preparo l'aggiornamento…",
        UpdateAppStep.ClosingSessions => "Chiudo le sessioni…",
        _ => $"Chiudo e installo RdpManager {target.ToString(3)}: si riapre da solo.",
    };

    public static string BackupFailed(string reason) =>
        "Non riesco a preparare la copia di riserva della versione in uso, quindi l'aggiornamento non parte: " + reason;

    // Finita la copia di riserva (in sottofondo, qualche secondo) si guarda di nuovo: se nel frattempo è cambiato qualcosa
    // RdpManager non si chiude e la striscia torna all'offerta con il motivo.

    /// <summary>Un dialogo aperto durante la preparazione (impostazioni, modifica di una connessione…).</summary>
    public const string NotClosedDialogOpen =
        "Non l'ho installato perché c'è una finestra aperta in RdpManager: chiudila e premi di nuovo «Aggiorna ora».";

    /// <summary>RdpManager bloccato con il PIN durante la preparazione.</summary>
    public const string NotClosedLocked =
        "Non l'ho installato perché RdpManager si è bloccato: dopo lo sblocco premi di nuovo «Aggiorna ora».";

    /// <summary>Durante la preparazione è stata scaricata un'altra versione.</summary>
    public const string NotClosedOtherVersion =
        "Nel frattempo è pronta un'altra versione: premi di nuovo «Aggiorna ora» per installare questa.";

    /// <summary>Avviso in basso quando la versione pronta è sparita durante la preparazione.</summary>
    public const string UpdateGone = "Aggiornamento annullato: la versione scaricata non è più disponibile.";

    /// <summary>Errore imprevisto prima di chiudere per aggiornare.</summary>
    public static string Unexpected(string reason) => "L'aggiornamento non è partito per un errore imprevisto: " + reason;

    /// <summary>La copia di riserva non è finita entro il tempo massimo: la preparazione si lascia perdere.</summary>
    public const string BackupTooSlow =
        "Non l'ho installato perché la copia di riserva della versione in uso non è finita in tempo (disco lento o antivirus): premi di nuovo «Aggiorna ora» per riprovare.";

    /// <summary>Avviso in basso quando si chiude la finestra mentre si prepara l'aggiornamento (la seconda volta si esce).</summary>
    public const string ClosesWhenReady =
        "RdpManager si chiude da solo appena l'aggiornamento è pronto. Per uscire subito senza aggiornare, chiudi di nuovo.";

    /// <summary>Il testo grande della finestra di installazione.</summary>
    public static string RunnerStep(UpdateRunStep step, Version target, Version previous) => step switch
    {
        UpdateRunStep.Reopening => "Riapro RdpManager…",
        UpdateRunStep.RollingBack => $"Qualcosa non ha funzionato: rimetto la versione {previous.ToString(3)}…",
        UpdateRunStep.Installed => $"RdpManager {target.ToString(3)} è installato.",
        _ => $"Installo RdpManager {target.ToString(3)}…",
    };

    /// <summary>La riga piccola sotto il testo grande della finestra di installazione.</summary>
    public static string RunnerHint(bool relaunch) => relaunch
        ? "Al termine RdpManager si riapre da solo, con le sessioni di prima."
        : "Al termine questa finestra si chiude da sola.";

    /// <summary>La striscia verde dopo la riapertura.</summary>
    public static string JustUpdated(Version current) => $"Fatto! RdpManager è aggiornato alla {current.ToString(3)}.";

    /// <summary>Pagina della release di una versione (le novità).</summary>
    public static string ReleasePage(Version version) => $"{AppInfo.ReleasesUrl}/tag/v{version.ToString(3)}";
}

/// <summary>
/// «Appena aggiornata?» dalla versione dell'ultimo avvio salvata nelle impostazioni
/// (<see cref="AppSettings.LastLaunchedVersion"/>). Serve quando non arriva <see cref="UpdateJob.SucceededArgument"/>:
/// aggiornamento fatto dal programma di aggiornamento di una versione che non lo passa (per esempio 1.22.x → 1.23.0)
/// o con l'installer lanciato a mano.
/// </summary>
public static class LaunchedVersion
{
    /// <param name="stored">Versione salvata all'ultimo avvio (null o vuota nei dati di prima della 1.23.0).</param>
    /// <param name="dataFromBefore">Il file dei dati c'era già e si è letto: l'ha scritto un avvio precedente.</param>
    /// <param name="running">Versione in uso.</param>
    /// <returns>
    /// Vero se la versione salvata è più vecchia di quella in uso; senza versione salvata, vero se i dati c'erano già
    /// (scritti da una versione di prima, che la versione non la salvava). Installazione nuova, stessa versione, versione
    /// più nuova (tornati indietro) o testo che non è una versione: falso.
    /// </returns>
    public static bool WasJustUpdated(string? stored, bool dataFromBefore, Version running)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return dataFromBefore;
        return Version.TryParse(stored.Trim(), out var last) && Three(last) < Three(running);
    }

    /// <summary>Come si salva: tre numeri («1.23.0»).</summary>
    public static string Format(Version version) => Three(version).ToString(3);

    private static Version Three(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));
}
