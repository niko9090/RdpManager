using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace RdpManager.Core;

/// <summary>Da dove viene l'indirizzo del server: va nella riga del registro.</summary>
public enum VpnAddressSource
{
    /// <summary>Il DNS del sistema, sulla rete del PC.</summary>
    Network,
    /// <summary>DNS-over-HTTPS verso 1.1.1.1 e 8.8.8.8.</summary>
    DnsOverHttps,
    /// <summary>L'ultimo indirizzo con cui il tunnel ha risposto.</summary>
    Saved,
}

/// <summary>Il nome del server e l'indirizzo IPv4 trovato, con la fonte.</summary>
public sealed record VpnResolvedAddress(string Host, IPAddress Address, VpnAddressSource Source)
{
    /// <summary>«rete», «DNS-over-HTTPS» o «IP salvato».</summary>
    public string SourceText => Source switch
    {
        VpnAddressSource.Network => "rete",
        VpnAddressSource.DnsOverHttps => "DNS-over-HTTPS",
        _ => "IP salvato",
    };

    /// <summary>La riga del registro con la fonte.</summary>
    public string LogLine => $"VPN: indirizzo del server {Host}: {Address} (fonte: {SourceText}).";
}

/// <summary>Trova l'indirizzo del server per il tunnel (prove: un finto).</summary>
public interface IVpnEndpointResolver
{
    /// <summary>
    /// L'indirizzo IPv4 di <paramref name="host"/>: dal DNS del sistema (se <paramref name="tryNetwork"/>), poi con
    /// DNS-over-HTTPS, poi l'ultimo salvato. Null se non c'è niente. Lancia solo se <paramref name="ct"/> è annullato.
    /// </summary>
    Task<VpnResolvedAddress?> ResolveAsync(string host, bool tryNetwork, CancellationToken ct = default);

    /// <summary>Il tunnel ha risposto passando da questo indirizzo: è quello buono da salvare per il nome. Non lancia mai.</summary>
    void Confirm(string host, IPAddress address);
}

/// <summary>
/// Il nome del server della VPN non deve spegnere la VPN quando il DNS non risponde (rete aziendale che filtra il nome,
/// richiesta finita nel tunnel morto). La regola, uguale a marshmelloVPN per Windows e Android:
/// <list type="number">
/// <item>il nome si risolve qui, sulla rete del PC, e a WireGuard si passa l'endpoint con l'IP: né NetworkManager né
/// wg-quick lo devono risolvere da sé, magari col DNS del tunnel. Dal DNS del sistema vale anche un indirizzo privato (i DNS
/// interni esistono), ma solo per quella volta: non si salva;</item>
/// <item>se il DNS del sistema non risponde (al massimo <see cref="NetworkTimeout"/>), o risponde 0.0.0.0, 127.x e simili
/// (certi DNS filtrano così): DNS-over-HTTPS verso <c>https://1.1.1.1/dns-query</c> e <c>https://8.8.8.8/resolve</c>,
/// tutti e due insieme, al massimo <see cref="DohTimeout"/>, solo record A pubblici (indirizzi fissi, niente DNS per
/// raggiungerli, fuori dalle reti del tunnel); risposta al massimo <see cref="MaxResponseBytes"/>, nessun reindirizzamento;</item>
/// <item>se non risponde neanche quello: l'ultimo indirizzo buono salvato per quel nome, cioè l'ultimo indirizzo pubblico con
/// cui il tunnel ha risposto (<see cref="Confirm"/>): né un indirizzo sbagliato dato da un DNS che filtra né il portale di
/// un albergo prendono il suo posto;</item>
/// <item>se non c'è niente: null. Chi accende il tunnel lo lascia com'è e riprova dopo <see cref="RetryDelay"/> e a ogni
/// cambio di rete, oppure prova il collegamento via HTTPS.</item>
/// </list>
/// Nessuna eccezione fa saltare un gradino: un nome non valido o lunghissimo, una risposta strana o un file rovinato portano
/// al gradino dopo. Nel registro va una riga con la fonte (<see cref="VpnResolvedAddress.LogLine"/>).
/// </summary>
public sealed class VpnEndpointResolver : IVpnEndpointResolver
{
    /// <summary>Il DNS del sistema aspetta al massimo così (poi si passa a DNS-over-HTTPS).</summary>
    public static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Le due richieste DNS-over-HTTPS insieme aspettano al massimo così.</summary>
    public static readonly TimeSpan DohTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Tutta la ricerca di un giro (i nomi insieme, rete, DNS-over-HTTPS e IP salvato, relay compreso) al massimo così: i due
    /// tempi più un margine.
    /// </summary>
    public static readonly TimeSpan LookupBudget = NetworkTimeout + DohTimeout + TimeSpan.FromSeconds(1);

    /// <summary>Senza nessun indirizzo si riprova dopo così (e a ogni cambio di rete).</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    /// <summary>Le richieste DNS-over-HTTPS (JSON), col nome al posto di {0}: Cloudflare e Google, per IP.</summary>
    public static readonly IReadOnlyList<string> DohQueries =
    [
        "https://1.1.1.1/dns-query?name={0}&type=A",
        "https://8.8.8.8/resolve?name={0}&type=A",
    ];

    /// <summary>Il file degli indirizzi buoni, nella cartella «vpn» dei dati: una riga «nome indirizzo» per server.</summary>
    public const string SavedFileName = "indirizzi-server.txt";

    /// <summary>Una risposta DNS-over-HTTPS più grande di così non si legge (una vera è di poche centinaia di byte).</summary>
    public const int MaxResponseBytes = 64 * 1024;

    /// <summary>Un file degli indirizzi salvati più grande di così vale come vuoto.</summary>
    public const int MaxSavedFileBytes = 64 * 1024;

    /// <summary>Un nome DNS non è mai più lungo di così: uno più lungo va diretto all'IP salvato.</summary>
    public const int MaxNameLength = 253;

    private const int MaxSaved = 20;
    private static readonly object FileGate = new();
    private static readonly HttpClient DohClient = CreateDohClient(CreateDohHandler());

    private readonly string _savedFile;
    private VpnResolvedAddress? _lastConfirmed; // il tunnel lo conferma a ogni controllo: il file si riscrive solo se cambia
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _network;
    private readonly Func<Uri, CancellationToken, Task<string>> _fetch;

    /// <param name="savedFile">Il file degli indirizzi buoni (<see cref="SavedFile"/>).</param>
    /// <param name="network">Il DNS del sistema (prove: un finto); predefinito <see cref="Dns.GetHostAddressesAsync(string, AddressFamily, CancellationToken)"/> in IPv4.</param>
    /// <param name="fetch">
    /// Una richiesta GET che restituisce il testo della risposta (prove: un finto); predefinita <see cref="FetchAsync"/> col
    /// client di <see cref="CreateDohClient"/>.
    /// </param>
    public VpnEndpointResolver(string savedFile, Func<string, CancellationToken, Task<IPAddress[]>>? network = null,
        Func<Uri, CancellationToken, Task<string>>? fetch = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(savedFile);
        _savedFile = savedFile;
        _network = network ?? ((host, ct) => Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct));
        _fetch = fetch ?? ((query, ct) => FetchAsync(DohClient, query, ct));
    }

    /// <summary>Quanto aspettare il DNS del sistema (prove: meno).</summary>
    public TimeSpan NetworkLimit { get; init; } = NetworkTimeout;

    /// <summary>Quanto aspettare DNS-over-HTTPS (prove: meno).</summary>
    public TimeSpan DohLimit { get; init; } = DohTimeout;

    /// <summary>Il file degli indirizzi buoni nella cartella dei dati del programma.</summary>
    public static string SavedFile(string dataFolder) => Path.Combine(dataFolder, "vpn", SavedFileName);

    /// <summary>
    /// Il gestore delle richieste DNS-over-HTTPS: proxy di sistema e certificato controllato come sempre (1.1.1.1 e 8.8.8.8
    /// hanno certificati validi per il loro indirizzo), e nessun reindirizzamento: la risposta deve venire da loro.
    /// </summary>
    public static SocketsHttpHandler CreateDohHandler() => new()
    {
        ConnectTimeout = DohTimeout,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        AllowAutoRedirect = false,
    };

    /// <summary>Il client delle richieste DNS-over-HTTPS: risposta al massimo <see cref="MaxResponseBytes"/>, il tempo lo danno i token.</summary>
    public static HttpClient CreateDohClient(HttpMessageHandler handler) => new(handler)
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = MaxResponseBytes,
    };

    /// <summary>Una richiesta DNS-over-HTTPS JSON (<c>accept: application/dns-json</c>); lancia se la risposta non è 2xx.</summary>
    public static async Task<string> FetchAsync(HttpClient client, Uri query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        using var request = new HttpRequestMessage(HttpMethod.Get, query);
        request.Headers.Accept.ParseAdd("application/dns-json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode(); // un 3xx (reindirizzamento) non vale
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Il nome da risolvere in un endpoint «nome:porta»; null se l'endpoint ha già un indirizzo IP (o non si legge): allora
    /// non c'è niente da risolvere.
    /// </summary>
    public static string? NameIn(string? endpoint)
    {
        if (!WireGuardConfig.TryParseEndpoint(endpoint, out var host, out _))
            return null;
        return host.StartsWith('[') || IPAddress.TryParse(host, out _) ? null : host;
    }

    /// <summary>L'endpoint con l'indirizzo al posto del nome: «203.0.113.7:51820».</summary>
    public static string WithAddress(string endpoint, IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!WireGuardConfig.TryParseEndpoint(endpoint, out _, out var port))
            throw new ArgumentException("Endpoint non valido: " + endpoint, nameof(endpoint));
        return address + ":" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task<VpnResolvedAddress?> ResolveAsync(string host, bool tryNetwork = true, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(host))
            return null;
        var name = Normalize(host);
        if (name.Length is > 0 and <= MaxNameLength)
        {
            if (tryNetwork && await FromNetworkAsync(name, ct).ConfigureAwait(false) is { } fromNetwork)
                return new VpnResolvedAddress(name, fromNetwork, VpnAddressSource.Network);
            if (await FromDohAsync(name, ct).ConfigureAwait(false) is { } fromDoh)
                return new VpnResolvedAddress(name, fromDoh, VpnAddressSource.DnsOverHttps);
        }
        ct.ThrowIfCancellationRequested();
        return Saved(name) is { } saved ? new VpnResolvedAddress(name, saved, VpnAddressSource.Saved) : null;
    }

    /// <summary>L'ultimo indirizzo buono (pubblico) salvato per il nome; null se non c'è. Non lancia mai.</summary>
    public IPAddress? Saved(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return null;
        lock (FileGate)
            return ReadSaved().TryGetValue(Normalize(host), out var address) ? address : null;
    }

    public void Confirm(string host, IPAddress address)
    {
        if (string.IsNullOrWhiteSpace(host) || address is null || !IsPublic(address) || IPAddress.TryParse(host, out _))
            return; // un indirizzo privato (DNS interno, portale di un albergo) vale solo per quella volta
        var name = Normalize(host);
        if (!Savable(name))
            return; // un nome lunghissimo o con spazi rovinerebbe il file
        lock (FileGate)
        {
            if (_lastConfirmed is { } last && last.Host == name && last.Address.Equals(address))
                return;
            var saved = ReadSaved();
            if (saved.TryGetValue(name, out var known) && known.Equals(address))
            {
                _lastConfirmed = new VpnResolvedAddress(name, address, VpnAddressSource.Saved);
                return;
            }
            saved.Remove(name);
            var text = new StringBuilder().Append(name).Append(' ').Append(address).Append('\n'); // il più recente per primo
            foreach (var (otherName, otherAddress) in saved.Take(MaxSaved - 1))
                text.Append(otherName).Append(' ').Append(otherAddress).Append('\n');
            if (WriteAtomically(_savedFile, text.ToString()))
                _lastConfirmed = new VpnResolvedAddress(name, address, VpnAddressSource.Saved);
        }
    }

    /// <summary>
    /// Scrive il file in un colpo solo: un temporaneo col suo nome unico accanto, scritto fino al disco, poi al suo posto
    /// (rinomina). Su Linux il file è 0600, solo del proprietario; su Windows sta nella cartella dei dati dell'utente. Nessun
    /// temporaneo resta. Falso se non si è potuto scrivere: non lancia mai.
    /// </summary>
    internal static bool WriteAtomically(string path, string text)
    {
        string? temp = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options))
            {
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite); // anche con un umask strano
                stream.Write(new UTF8Encoding(false).GetBytes(text));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // è un aiuto per la prossima volta: un file che non si scrive non deve fermare la VPN
            if (temp is not null)
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception cleanup) when (cleanup is not OutOfMemoryException)
                {
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Gli indirizzi salvati, nell'ordine del file (il più recente per primo): solo righe «nome indirizzo» con un IPv4
    /// pubblico. Un file mancante, illeggibile, troppo grande o rovinato vale come vuoto. Non lancia mai.
    /// </summary>
    private Dictionary<string, IPAddress> ReadSaved()
    {
        var result = new Dictionary<string, IPAddress>(StringComparer.Ordinal);
        string text;
        try
        {
            if (!File.Exists(_savedFile))
                return result;
            using var stream = new FileStream(_savedFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaxSavedFileBytes)
                return result;
            using var reader = new StreamReader(stream, new UTF8Encoding(false));
            text = reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return result;
        }
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && Savable(parts[0]) && ParseIPv4(parts[1]) is { } ip && IsPublic(ip))
                result.TryAdd(Normalize(parts[0]), ip);
        }
        return result;
    }

    private async Task<IPAddress?> FromNetworkAsync(string name, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(NetworkLimit);
        try
        {
            // WaitAsync: il DNS del sistema non sempre ascolta il token, e il limite deve valere lo stesso.
            var found = await _network(name, limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);
            return found?.FirstOrDefault(IsUsable); // 0.0.0.0 e 127.x valgono come «non risolto»; un privato va bene
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            return null; // nome non valido, DNS che non risponde, qualsiasi errore: si passa a DNS-over-HTTPS
        }
    }

    /// <summary>Le due richieste insieme: vale la prima che dà un record A pubblico; le altre si annullano.</summary>
    private async Task<IPAddress?> FromDohAsync(string name, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(DohLimit);
        var pending = DohQueries.Select(q => AskAsync(q, name, limit.Token)).ToList();
        try
        {
            while (pending.Count > 0)
            {
                var done = await Task.WhenAny(pending).ConfigureAwait(false);
                pending.Remove(done);
                if (await done.ConfigureAwait(false) is { } address)
                    return address;
            }
            return null;
        }
        finally
        {
            limit.Cancel(); // la richiesta più lenta non serve più
        }
    }

    private async Task<IPAddress?> AskAsync(string query, string name, CancellationToken ct)
    {
        try
        {
            // Anche l'indirizzo della richiesta dentro il try: un nome che non ci sta (UriFormatException) non salta l'IP salvato.
            var uri = new Uri(string.Format(System.Globalization.CultureInfo.InvariantCulture, query, Uri.EscapeDataString(name)));
            var json = await _fetch(uri, ct).WaitAsync(ct).ConfigureAwait(false);
            return FirstARecord(json);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null; // rete, certificato, risposta troppo grande, reindirizzamento, nome strano: niente da qui
        }
    }

    /// <summary>
    /// Il primo record A pubblico di una risposta JSON di DNS-over-HTTPS (<c>{"Status":0,"Answer":[{"type":1,"data":"…"}]}</c>);
    /// null se la risposta non è NOERROR, non ha record A pubblici o non si legge. I CNAME si saltano. Numeri strani
    /// (<c>1.5</c>, <c>1e20</c>, <c>"0"</c>) valgono come risposta sbagliata. Non lancia mai.
    /// </summary>
    public static IPAddress? FirstARecord(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("Status", out var status) || status.ValueKind != JsonValueKind.Number
                || !status.TryGetInt32(out var code) || code != 0
                || !root.TryGetProperty("Answer", out var answers) || answers.ValueKind != JsonValueKind.Array)
                return null;
            foreach (var answer in answers.EnumerateArray())
            {
                if (answer.ValueKind == JsonValueKind.Object
                    && answer.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Number
                    && type.TryGetInt32(out var kind) && kind == 1
                    && answer.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String
                    && ParseIPv4(data.GetString()) is { } ip && IsPublic(ip))
                    return ip;
            }
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// Un IPv4 che può essere il server: niente 0.0.0.0/8, 127.0.0.0/8, 224.0.0.0/4 (multicast) e 240.0.0.0/4 (riservati,
    /// broadcast compreso), le risposte tipiche di un DNS che blocca il nome. Un indirizzo privato va bene (DNS interni).
    /// </summary>
    public static bool IsUsable(IPAddress ip)
    {
        if (ip is null || ip.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var b = ip.GetAddressBytes();
        return b[0] != 0 && b[0] != 127 && b[0] < 224;
    }

    /// <summary>
    /// Un IPv4 pubblico: <see cref="IsUsable"/> e non 10.0.0.0/8, 100.64.0.0/10, 169.254.0.0/16, 172.16.0.0/12 o
    /// 192.168.0.0/16. Solo questi si accettano da DNS-over-HTTPS e dal file, e solo questi si salvano.
    /// </summary>
    public static bool IsPublic(IPAddress ip)
    {
        if (!IsUsable(ip))
            return false;
        var b = ip.GetAddressBytes();
        return !(b[0] == 10
                 || (b[0] == 100 && (b[1] & 0xC0) == 64)
                 || (b[0] == 169 && b[1] == 254)
                 || (b[0] == 172 && (b[1] & 0xF0) == 16)
                 || (b[0] == 192 && b[1] == 168));
    }

    /// <summary>
    /// Un IPv4 scritto per intero, «203.0.113.8»: niente forme corte («203.0.113» sarebbe 203.0.0.113), ottali o
    /// esadecimali, spazi. Null se non è così.
    /// </summary>
    private static IPAddress? ParseIPv4(string? text)
        => text is not null && IPAddress.TryParse(text, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork
           && ip.ToString() == text ? ip : null;

    /// <summary>Un nome che si può scrivere nel file: al massimo <see cref="MaxNameLength"/> caratteri, niente spazi né caratteri di controllo.</summary>
    private static bool Savable(string name)
        => name.Length is > 0 and <= MaxNameLength && !name.Any(c => char.IsWhiteSpace(c) || char.IsControl(c));

    private static string Normalize(string host) => host.Trim().TrimEnd('.').ToLowerInvariant();
}
