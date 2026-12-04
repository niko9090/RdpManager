using System.Text.Json;

namespace RdpManager.Core;

/// <summary>Un PC da aprire in desktop remoto, chiesto da fuori (plancia di marshmelloVPN): nome da mostrare e indirizzo.</summary>
public sealed record OpenPcRequest(string Name, string Address);

/// <summary>
/// «RdpManager.exe --apri-pc &lt;nome&gt; &lt;indirizzo&gt;»: la plancia di marshmelloVPN chiede di aprire il desktop remoto di un PC
/// della VPN (per esempio <c>--apri-pc "PC-FISSO" 10.66.0.3</c>). Qui solo la lettura e il controllo degli argomenti,
/// senza interfaccia: l'indirizzo è un IPv4 o un nome host semplice, il nome al massimo <see cref="MaxNameLength"/> caratteri.
/// </summary>
public static class OpenPcCommand
{
    public const string Argument = "--apri-pc";
    public const int MaxNameLength = 200;
    public const int MaxAddressLength = 253;

    /// <summary>Vero se fra gli argomenti c'è «--apri-pc» (anche con nome o indirizzo sbagliati).</summary>
    public static bool IsPresent(IReadOnlyList<string> args) => IndexOf(args) >= 0;

    /// <summary>
    /// Legge «--apri-pc &lt;nome&gt; &lt;indirizzo&gt;» in qualsiasi posizione fra gli argomenti. Falso se manca, se mancano i due
    /// valori o se non sono validi (vedi <see cref="TryValidate"/>).
    /// </summary>
    public static bool TryParse(IReadOnlyList<string>? args, out string name, out string address)
    {
        name = address = "";
        if (args is null)
            return false;
        int i = IndexOf(args);
        if (i < 0 || i + 2 >= args.Count)
            return false;
        return TryValidate(args[i + 1], args[i + 2], out name, out address);
    }

    /// <summary>
    /// Controlla nome e indirizzo (stesse regole per la riga di comando e per la pipe dei comandi). Il nome perde spazi in
    /// testa e in coda e i caratteri di controllo; vuoto diventa l'indirizzo; oltre <see cref="MaxNameLength"/> caratteri
    /// è rifiutato.
    /// </summary>
    public static bool TryValidate(string? rawName, string? rawAddress, out string name, out string address)
    {
        name = address = "";
        var a = (rawAddress ?? "").Trim();
        if (!IsValidAddress(a))
            return false;
        var n = new string((rawName ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        if (n.Length > MaxNameLength)
            return false;
        name = n.Length > 0 ? n : a;
        address = a;
        return true;
    }

    /// <summary>IPv4 scritto per intero (quattro numeri da 0 a 255, senza zeri davanti) o nome host semplice (lettere, cifre, trattini e punti).</summary>
    public static bool IsValidAddress(string? address)
    {
        if (string.IsNullOrEmpty(address) || address.Length > MaxAddressLength)
            return false;
        if (address.All(c => char.IsAsciiDigit(c) || c == '.'))
            return IsIPv4(address);
        return IsSimpleHostName(address);
    }

    private static bool IsIPv4(string s)
    {
        var parts = s.Split('.');
        if (parts.Length != 4)
            return false;
        foreach (var p in parts)
        {
            if (p.Length is 0 or > 3 || (p.Length > 1 && p[0] == '0') || int.Parse(p, System.Globalization.CultureInfo.InvariantCulture) > 255)
                return false;
        }
        return true;
    }

    private static bool IsSimpleHostName(string s)
    {
        var labels = s.Split('.');
        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
                return false;
            if (!label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                return false;
        }
        // L'ultima parte tutta di cifre sarebbe un IPv4 sbagliato («10.66.0.300» no, «pc-1» sì).
        return !labels[^1].All(char.IsAsciiDigit);
    }

    private static int IndexOf(IReadOnlyList<string> args)
    {
        for (int i = 0; i < args.Count; i++)
            if (string.Equals(args[i], Argument, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }
}

/// <summary>
/// Messaggi della pipe dei comandi fra due RdpManager dello stesso utente nella stessa sessione di Windows: chi parte con
/// «--apri-pc» li manda all'istanza già aperta. Una riga JSON (UTF-8, finisce con «\n») per richiesta, una riga di risposta
/// («ok» o «errore»). Nessun trasporto qui: solo nome della pipe, scrittura e lettura controllata.
/// </summary>
public static class CommandPipeMessage
{
    public const string OpenPcCommandName = "apri-pc";
    /// <summary>Lunghezza massima di una riga (richiesta o risposta), in byte UTF-8 senza il «\n».</summary>
    public const int MaxLineBytes = 4096;
    public const string ReplyOk = "ok";
    public const string ReplyError = "errore";

    /// <summary>Nome della pipe per un utente (SID) in una sessione di Windows: due utenti o due sessioni non si parlano.</summary>
    public static string PipeName(string userSid, int sessionId) => $"RdpManager.Comandi.{userSid}.{sessionId}";

    /// <summary>La riga JSON della richiesta, senza «\n»: <c>{"comando":"apri-pc","nome":"…","indirizzo":"…"}</c>.</summary>
    public static string Serialize(OpenPcRequest request)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("comando", OpenPcCommandName);
            w.WriteString("nome", request.Name);
            w.WriteString("indirizzo", request.Address);
            w.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// Legge una riga ricevuta: JSON con «comando» = «apri-pc», «nome» e «indirizzo» testi validi (stesse regole della riga
    /// di comando). Qualsiasi altra cosa (troppo lunga, JSON rotto, comando sconosciuto, campi mancanti) è rifiutata.
    /// </summary>
    public static bool TryParse(string? line, out OpenPcRequest request)
    {
        request = new OpenPcRequest("", "");
        if (string.IsNullOrWhiteSpace(line) || System.Text.Encoding.UTF8.GetByteCount(line) > MaxLineBytes)
            return false;
        try
        {
            using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 4 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryGetString(root, "comando", out var command) || command != OpenPcCommandName
                || !TryGetString(root, "nome", out var rawName) || !TryGetString(root, "indirizzo", out var rawAddress))
                return false;
            if (!OpenPcCommand.TryValidate(rawName, rawAddress, out var name, out var address))
                return false;
            request = new OpenPcRequest(name, address);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetString(JsonElement root, string property, out string value)
    {
        value = "";
        if (!root.TryGetProperty(property, out var e) || e.ValueKind != JsonValueKind.String)
            return false;
        value = e.GetString() ?? "";
        return true;
    }
}
