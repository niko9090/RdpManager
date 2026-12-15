using System.Net;
using System.Net.Sockets;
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
    /// DNS-over-HTTPS, poi l'ultimo salvato. Null se non c'è niente.
    /// </summary>
    Task<VpnResolvedAddress?> ResolveAsync(string host, bool tryNetwork, CancellationToken ct = default);

    /// <summary>Il tunnel ha risposto passando da questo indirizzo: è quello buono da salvare per il nome.</summary>
    void Confirm(string host, IPAddress address);
}

/// <summary>
/// Il nome del server della VPN non deve spegnere la VPN quando il DNS non risponde (rete aziendale che filtra il nome,
/// richiesta finita nel tunnel morto). La regola, uguale a marshmelloVPN per Windows e Android:
/// <list type="number">
/// <item>il nome si risolve qui, sulla rete del PC, e a WireGuard si passa l'endpoint con l'IP: né NetworkManager né
/// wg-quick lo devono risolvere da sé, magari col DNS del tunnel;</item>
/// <item>se il DNS del sistema non risponde: DNS-over-HTTPS verso <c>https://1.1.1.1/dns-query</c> e
/// <c>https://8.8.8.8/resolve</c>, tutti e due insieme, al massimo <see cref="DohTimeout"/>, solo record A (indirizzi
/// fissi, niente DNS per raggiungerli, fuori dalle reti del tunnel);</item>
/// <item>se non risponde neanche quello: l'ultimo indirizzo buono salvato per quel nome, cioè l'ultimo con cui il tunnel ha
/// risposto (<see cref="Confirm"/>), così un indirizzo sbagliato dato da un DNS che filtra non si salva mai;</item>
/// <item>se non c'è niente: null. Chi accende il tunnel lo lascia com'è e riprova dopo <see cref="RetryDelay"/> e a ogni
/// cambio di rete, oppure prova il collegamento via HTTPS.</item>
/// </list>
/// Nel registro va una riga con la fonte (<see cref="VpnResolvedAddress.LogLine"/>).
/// </summary>
public sealed class VpnEndpointResolver : IVpnEndpointResolver
{
    /// <summary>Il DNS del sistema aspetta al massimo così (poi si passa a DNS-over-HTTPS).</summary>
    public static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Le due richieste DNS-over-HTTPS insieme aspettano al massimo così.</summary>
    public static readonly TimeSpan DohTimeout = TimeSpan.FromSeconds(3);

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

    private const int MaxSaved = 20;
    private static readonly object FileGate = new();

    private static readonly HttpClient DohClient = new(new SocketsHttpHandler
    {
        ConnectTimeout = DohTimeout,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan, // il limite lo danno i token
    };

    private readonly string _savedFile;
    private VpnResolvedAddress? _lastConfirmed; // il tunnel lo conferma a ogni controllo: il file si riscrive solo se cambia
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _network;
    private readonly Func<Uri, CancellationToken, Task<string>> _fetch;

    /// <param name="savedFile">Il file degli indirizzi buoni (<see cref="SavedFile"/>).</param>
    /// <param name="network">Il DNS del sistema (prove: un finto); predefinito <see cref="Dns.GetHostAddressesAsync(string, AddressFamily, CancellationToken)"/> in IPv4.</param>
    /// <param name="fetch">Una richiesta GET che restituisce il testo della risposta (prove: un finto).</param>
    public VpnEndpointResolver(string savedFile, Func<string, CancellationToken, Task<IPAddress[]>>? network = null,
        Func<Uri, CancellationToken, Task<string>>? fetch = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(savedFile);
        _savedFile = savedFile;
        _network = network ?? ((host, ct) => Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct));
        _fetch = fetch ?? FetchAsync;
    }

    /// <summary>Quanto aspettare il DNS del sistema (prove: meno).</summary>
    public TimeSpan NetworkLimit { get; init; } = NetworkTimeout;

    /// <summary>Quanto aspettare DNS-over-HTTPS (prove: meno).</summary>
    public TimeSpan DohLimit { get; init; } = DohTimeout;

    /// <summary>Il file degli indirizzi buoni nella cartella dei dati del programma.</summary>
    public static string SavedFile(string dataFolder) => Path.Combine(dataFolder, "vpn", SavedFileName);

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
        ArgumentException.ThrowIfNullOrEmpty(host);
        var name = Normalize(host);
        if (tryNetwork && await FromNetworkAsync(name, ct).ConfigureAwait(false) is { } fromNetwork)
            return new VpnResolvedAddress(name, fromNetwork, VpnAddressSource.Network);
        if (await FromDohAsync(name, ct).ConfigureAwait(false) is { } fromDoh)
            return new VpnResolvedAddress(name, fromDoh, VpnAddressSource.DnsOverHttps);
        ct.ThrowIfCancellationRequested();
        return Saved(name) is { } saved ? new VpnResolvedAddress(name, saved, VpnAddressSource.Saved) : null;
    }

    /// <summary>L'ultimo indirizzo buono salvato per il nome; null se non c'è.</summary>
    public IPAddress? Saved(string host)
    {
        var name = Normalize(host);
        return ReadSaved().TryGetValue(name, out var address) ? address : null;
    }

    public void Confirm(string host, IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (string.IsNullOrWhiteSpace(host) || !IsUsable(address))
            return;
        var name = Normalize(host);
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
            var lines = new List<string> { name + " " + address };
            lines.AddRange(saved.Take(MaxSaved - 1).Select(p => p.Key + " " + p.Value)); // il più recente per primo
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_savedFile)!);
                var temp = _savedFile + ".tmp";
                File.WriteAllLines(temp, lines);
                File.Move(temp, _savedFile, overwrite: true);
                _lastConfirmed = new VpnResolvedAddress(name, address, VpnAddressSource.Saved);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Non salvarlo costa solo il terzo passo della regola: il tunnel va lo stesso.
            }
        }
    }

    /// <summary>Gli indirizzi salvati, nell'ordine del file (il più recente per primo).</summary>
    private Dictionary<string, IPAddress> ReadSaved()
    {
        var result = new Dictionary<string, IPAddress>(StringComparer.Ordinal);
        string[] lines;
        try
        {
            if (!File.Exists(_savedFile))
                return result;
            lines = File.ReadAllLines(_savedFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result;
        }
        foreach (var line in lines)
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && IPAddress.TryParse(parts[1], out var ip) && IsUsable(ip))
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
            return found.FirstOrDefault(IsUsable);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
                                   && ex is SocketException or OperationCanceledException or ArgumentException or IOException)
        {
            return null;
        }
    }

    /// <summary>Le due richieste insieme: vale la prima che dà un record A; le altre si annullano.</summary>
    private async Task<IPAddress?> FromDohAsync(string name, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(DohLimit);
        var pending = DohQueries
            .Select(q => AskAsync(new Uri(string.Format(System.Globalization.CultureInfo.InvariantCulture, q, Uri.EscapeDataString(name))), limit.Token))
            .ToList();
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

    private async Task<IPAddress?> AskAsync(Uri query, CancellationToken ct)
    {
        try
        {
            var json = await _fetch(query, ct).WaitAsync(ct).ConfigureAwait(false);
            return FirstARecord(json);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or SocketException
                                       or System.Security.Authentication.AuthenticationException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Il primo record A di una risposta JSON di DNS-over-HTTPS (<c>{"Status":0,"Answer":[{"type":1,"data":"…"}]}</c>);
    /// null se la risposta non è NOERROR, non ha record A o non si legge. I CNAME si saltano.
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
                || !root.TryGetProperty("Status", out var status) || status.ValueKind != JsonValueKind.Number || status.GetInt32() != 0
                || !root.TryGetProperty("Answer", out var answers) || answers.ValueKind != JsonValueKind.Array)
                return null;
            foreach (var answer in answers.EnumerateArray())
            {
                if (answer.ValueKind == JsonValueKind.Object
                    && answer.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Number && type.GetInt32() == 1
                    && answer.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String
                    && IPAddress.TryParse(data.GetString(), out var ip) && ip.AddressFamily == AddressFamily.InterNetwork && IsUsable(ip))
                    return ip;
            }
            return null;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Un IPv4 a cui ha senso mandare WireGuard: niente 0.0.0.0, loopback, broadcast o multicast (le risposte tipiche di un
    /// DNS che blocca il nome).
    /// </summary>
    public static bool IsUsable(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip))
            return false;
        var b = ip.GetAddressBytes();
        return b[0] != 0 && b[0] < 224;
    }

    private static string Normalize(string host) => host.Trim().TrimEnd('.').ToLowerInvariant();

    private static async Task<string> FetchAsync(Uri query, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, query);
        request.Headers.Accept.ParseAdd("application/dns-json");
        using var response = await DohClient.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }
}
