namespace RdpManager.Linux.Dialogs;

/// <summary>
/// Ordine delle sezioni della finestra «Modifica connessione». Larga: due colonne, a sinistra connessione e accesso, a
/// destra «Schermi» in cima e poi immagine e risorse. Stretta (schermi piccoli): una colonna sola con «Schermi» come
/// seconda sezione, subito dopo il nome e l'indirizzo. I nomi sono quelli delle sezioni in ConnectionEditWindow.axaml.
/// </summary>
public static class ConnectionEditLayout
{
    /// <summary>Larghezza (pixel logici) da cui la finestra usa due colonne.</summary>
    public const double TwoColumnsMinWidth = 820;

    /// <summary>Larghezza massima della colonna unica, perché le caselle non diventino lunghissime.</summary>
    public const double SingleColumnMaxWidth = 620;

    public static readonly IReadOnlyList<string> WideLeft = ["SecConnessione", "SecAccesso", "SecGateway", "SecElenco"];

    public static readonly IReadOnlyList<string> WideRight = ["SecSchermi", "SecImmagine", "SecRisorse", "SecRiconnessione"];

    public static readonly IReadOnlyList<string> Narrow =
        ["SecConnessione", "SecSchermi", "SecAccesso", "SecGateway", "SecImmagine", "SecRisorse", "SecRiconnessione", "SecElenco"];

    public static bool UseTwoColumns(double width) => width >= TwoColumnsMinWidth;

    /// <summary>Le sezioni della colonna sinistra e di quella destra (vuota se la finestra è stretta).</summary>
    public static (IReadOnlyList<string> Left, IReadOnlyList<string> Right) Arrange(double width) =>
        UseTwoColumns(width) ? (WideLeft, WideRight) : (Narrow, []);
}
