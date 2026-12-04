using System.Net;
using System.Text;

namespace RdpManager.Core;

/// <summary>
/// Messaggi di testo fra i PC (appunti mandati da marshmelloVPN): viaggiano con lo stesso scambio di file
/// (<c>/v1/vpn/files</c>) come file UTF-8 il cui nome finisce con <see cref="Suffix"/>, al massimo <see cref="MaxBytes"/>.
/// Invece dell'avviso «Accetta / Rifiuta» si scaricano da soli in una cartella temporanea e se ne mostra il testo.
/// Un file più grande resta un file normale (avviso solito).
/// </summary>
public static class VpnTextMessage
{
    public const string Suffix = ".mvpn.txt";
    public const int MaxBytes = 64 * 1024;
    private const int MaxTitleLength = 100;

    /// <summary>Vero se il file in arrivo è un messaggio di testo: nome che finisce con «.mvpn.txt» (maiuscole o minuscole) e al massimo 64 KB.</summary>
    public static bool IsTextMessage(IncomingFile? file) =>
        file is not null && HasSuffix(file.FileName) && file.Size is >= 0 and <= MaxBytes;

    public static bool HasSuffix(string? fileName) => fileName?.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Titolo leggibile dal nome del file: «Appunti ufficio.mvpn.txt» → «Appunti ufficio» (trattini bassi come spazi,
    /// al massimo 100 caratteri). Senza niente prima del suffisso: «Testo».
    /// </summary>
    public static string TitleFromName(string? fileName)
    {
        var s = fileName ?? "";
        if (HasSuffix(s))
            s = s[..^Suffix.Length];
        s = new string(s.Select(c => char.IsControl(c) || c == '_' ? ' ' : c).ToArray());
        s = string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (s.Length > MaxTitleLength)
            s = s[..MaxTitleLength].TrimEnd() + "…";
        return s.Length > 0 ? s : "Testo";
    }

    /// <summary>Titolo della finestra: «Testo da &lt;PC mittente&gt;».</summary>
    public static string WindowTitle(IncomingFile file) =>
        "Testo da " + (string.IsNullOrWhiteSpace(file.From) ? "un altro PC" : file.From.Trim());

    /// <summary>Testo pronto per una casella multilinea di Windows: a capo «\r\n», senza caratteri nulli.</summary>
    public static string ForDisplay(string? text) =>
        (text ?? "").Replace("\0", "").Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");

    /// <summary>Cartella nuova (non ancora creata) sotto %TEMP% dove scaricare un messaggio: si cancella subito dopo la lettura.</summary>
    public static string NewTempFolder() => Path.Combine(Path.GetTempPath(), "RdpManager-testi", Guid.NewGuid().ToString("N"));

    /// <summary>Legge il file scaricato come UTF-8 (con o senza BOM); oltre <see cref="MaxBytes"/> è un errore.</summary>
    /// <exception cref="IOException">File troppo grande o non leggibile.</exception>
    public static async Task<string> ReadAsync(string path, CancellationToken ct = default)
    {
        if (new FileInfo(path).Length > MaxBytes)
            throw new IOException("Il testo è più grande di 64 KB.");
        return await File.ReadAllTextAsync(path, Encoding.UTF8, ct);
    }

    /// <summary>Cancella la cartella temporanea del messaggio (e la cartella «RdpManager-testi» se resta vuota). Mai eccezioni.</summary>
    public static void DeleteTempFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
            var parent = Path.GetDirectoryName(folder);
            if (parent is not null && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                Directory.Delete(parent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Cartella in uso (antivirus) o già tolta da un altro messaggio: resta in %TEMP%, Windows la pulisce.
        }
    }

    /// <summary>Riga di avviso quando il testo non si riesce a scaricare.</summary>
    public static string ReceiveError(IncomingFile file, Exception ex)
    {
        var from = string.IsNullOrWhiteSpace(file.From) ? "un altro PC" : file.From.Trim();
        return ex switch
        {
            SyncUnreachableException => $"Il server non risponde: il testo da {from} arriverà al prossimo controllo.",
            SyncServerException { Code: "not_found" } => $"Il testo da {from} non è più disponibile sul server.",
            SyncServerException { Status: HttpStatusCode.Unauthorized } =>
                "L'accesso all'account non è più valido: rifai l'accesso da «Account e sincronizzazione».",
            _ => $"Testo da {from} non ricevuto: {ex.Message}",
        };
    }
}
