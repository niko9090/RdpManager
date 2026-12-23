using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace RdpmSync;

/// <summary>Un PC gestito, per le regole della separazione: l'account e l'indirizzo 10.66.0.N.</summary>
public sealed record VpnIsolationDevice(long AccountId, string Address);

/// <summary>Una scheda di rete di rdpm-sync: nome, IPv4 e lunghezza del prefisso (172.18.0.2 e 16 per 172.18.0.2/16).</summary>
public sealed record VpnServerInterface(string Name, string Address, int Prefix);

/// <summary>
/// Separazione di rete fra account (dalla 1.6). rdpm-sync non ha capability e non tocca iptables: a ogni cambio dei PC
/// scrive le regole per <c>iptables-legacy-restore --noflush</c> in un file della cartella condivisa col contenitore
/// wireguard (<see cref="VpnIsolationFiles"/>); là <c>scripts/isola-account.sh</c> le applica e mette, una volta sola, in
/// cima a FORWARD il salto <c>-i wg0 -j RDPM-ISOLA</c>. La catena, rifatta da capo a ogni scrittura:
/// <list type="number">
/// <item>risposte di connessioni già aperte: passano;</item>
/// <item>fra PC dello stesso account: passano;</item>
/// <item>peer messi a mano in wg0.conf (non sono di nessun account): da loro e verso di loro passa tutto, come prima;</item>
/// <item>DNS della VPN che sta nella rete di casa: la porta 53 passa per tutti, se no senza permesso non si risolvono i nomi;</item>
/// <item>verso la rete di casa: solo per gli account col permesso «rete di casa»;</item>
/// <item>fra PC della VPN, negli altri casi: fermi;</item>
/// <item>verso la rete di casa senza permesso: fermi.</item>
/// </list>
/// Il resto (Internet, «uscita da casa») torna a FORWARD com'era. Il traffico per 10.66.0.1 (il server) è INPUT e non
/// passa di qui.
/// </summary>
public static partial class VpnIsolation
{
    public const string Chain = "RDPM-ISOLA";

    /// <summary>Le regole per <c>iptables-legacy-restore --noflush</c>: sempre uguali per gli stessi dati, in qualunque ordine.</summary>
    /// <param name="enabled">Falso = catena vuota: il salto torna subito a FORWARD e tutto passa come prima della 1.6.</param>
    public static string Build(IEnumerable<VpnIsolationDevice> devices, IReadOnlySet<long> homeLanAccounts,
        IEnumerable<string> homeNetworks, IEnumerable<string> manualAddresses, string iface = "wg0", bool enabled = true,
        IEnumerable<string>? dnsServers = null)
    {
        if (!InterfaceRegex().IsMatch(iface))
            throw new ArgumentException($"Nome dell'interfaccia non valido: «{iface}».", nameof(iface));
        var sb = new StringBuilder();
        sb.Append("# rdpm-sync: separazione di rete fra account (catena ").Append(Chain)
          .Append("). La riscrive rdpm-sync a ogni cambio dei PC: non modificarla a mano.\n");
        sb.Append("*filter\n:").Append(Chain).Append(" - [0:0]\n");
        void A(string rule) => sb.Append("-A ").Append(Chain).Append(' ').Append(rule).Append('\n');
        if (enabled)
        {
            var nets = Normalize(homeNetworks);
            var accounts = devices
                .Select(d => (d.AccountId, Address: VpnEndpoints.NormalizeAddress(d.Address)))
                .Where(d => d.Address is not null)
                .GroupBy(d => d.AccountId)
                .OrderBy(g => g.Key)
                .Select(g => (Account: g.Key, Addresses: SortAddresses(g.Select(d => d.Address!))))
                .ToList();

            A("-m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT");
            foreach (var (_, addresses) in accounts)
                foreach (var from in addresses)
                    foreach (var to in addresses.Where(a => a != from))
                        A($"-s {from}/32 -d {to}/32 -j ACCEPT");
            foreach (var m in SortAddresses(manualAddresses.Select(VpnEndpoints.NormalizeAddress).OfType<string>()))
            {
                A($"-s {m}/32 -j ACCEPT");
                A($"-d {m}/32 -j ACCEPT");
            }
            foreach (var dns in SortAddresses((dnsServers ?? []).Where(d => IPAddress.TryParse(d, out var ip)
                         && ip.AddressFamily == AddressFamily.InterNetwork && ip.ToString() == d && nets.Any(n => Contains(n, ip)))))
            {
                A($"-d {dns}/32 -p udp --dport 53 -j ACCEPT");
                A($"-d {dns}/32 -p tcp --dport 53 -j ACCEPT");
            }
            foreach (var (account, addresses) in accounts.Where(a => homeLanAccounts.Contains(a.Account)))
                foreach (var from in addresses)
                    foreach (var net in nets)
                        A($"-s {from}/32 -d {net} -j ACCEPT");
            A($"-o {iface} -j DROP");
            foreach (var net in nets)
                A($"-d {net} -j DROP");
        }
        sb.Append("COMMIT\n");
        return sb.ToString();
    }

    /// <summary>
    /// Le reti di casa scritte a mano (RDPM_VPN_HOME_NET: «192.0.2.0/24», più reti separate da virgola), controllate: solo
    /// IPv4, prefisso da /8 a /32, niente che tocchi la rete della VPN. Le altre si scartano.
    /// </summary>
    public static IReadOnlyList<string> ParseNetworks(string? text) => Normalize(SplitNetworks(text));

    /// <summary>Le reti di RDPM_VPN_HOME_NET come sono scritte, senza controlli.</summary>
    public static IReadOnlyList<string> SplitNetworks(string? text) =>
        (text ?? "").Split([',', ';', ' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Le reti valide che toccano la rete della VPN (10.66.0.0/24), per dirlo chiaro: con <c>-d 10.0.0.0/8 -j ACCEPT</c> per
    /// la rete di casa si aprirebbero i PC degli altri account, quindi non si usano. Una rete così si divide a mano nelle
    /// sottoreti vere.
    /// </summary>
    public static IReadOnlyList<string> VpnOverlaps(IEnumerable<string> networks) =>
        networks.Select(TryNetwork).Where(n => n.HasValue).Select(n => n!.Value)
            .Where(n => Overlaps(n, (Ip(10, 66, 0, 0), 24)))
            .Distinct()
            .OrderBy(n => n.Address).ThenBy(n => n.Prefix)
            .Select(n => $"{Text(n.Address)}/{n.Prefix.ToString(CultureInfo.InvariantCulture)}")
            .ToList();

    /// <summary>
    /// Le sottoreti delle schede di rdpm-sync da fermare per chi non ha il permesso «rete di casa»: tutte tranne quella
    /// della VPN (<paramref name="vpnInterface"/>) e lo, controllate come le reti di casa.
    /// </summary>
    public static IReadOnlyList<string> ServerNetworks(IEnumerable<VpnServerInterface> interfaces, string vpnInterface) =>
        Normalize(ServerNetworkCandidates(interfaces, vpnInterface));

    /// <summary>Le sottoreti delle schede (tranne VPN e lo) come sono, senza controlli.</summary>
    public static IReadOnlyList<string> ServerNetworkCandidates(IEnumerable<VpnServerInterface> interfaces, string vpnInterface) =>
        interfaces.Where(i => i.Name != vpnInterface && i.Name != "lo"
                              && !(IPAddress.TryParse(i.Address, out var ip) && IPAddress.IsLoopback(ip)))
            .Select(i => $"{i.Address}/{i.Prefix.ToString(CultureInfo.InvariantCulture)}")
            .ToList();

    /// <summary>Le schede di questo server con un IPv4: accese, o senza stato (come wg0); mai quelle di loopback.</summary>
    public static IReadOnlyList<VpnServerInterface> LocalInterfaces()
    {
        var list = new List<VpnServerInterface>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback
                    || nic.OperationalStatus is not (OperationalStatus.Up or OperationalStatus.Unknown))
                    continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                        list.Add(new VpnServerInterface(nic.Name, ua.Address.ToString(), ua.PrefixLength));
            }
        }
        catch (NetworkInformationException)
        {
            // schede non leggibili: restano le reti di casa
        }
        return list;
    }

    /// <summary>
    /// Le reti di casa come le vede wg0.conf: le destinazioni (<c>-d</c>) del MASQUERADE verso la LAN nelle righe PostUp
    /// (quello di wg0.conf.modello, <c>-s 10.66.0.0/24 -d __RETE_LAN__ -o eth0 -j MASQUERADE</c>). Il MASQUERADE senza
    /// <c>-d</c> dell'uscita da casa non conta.
    /// </summary>
    public static IReadOnlyList<string> HomeNetworksFromConf(string conf) => Normalize(HomeNetworkCandidatesFromConf(conf));

    /// <summary>Le destinazioni del MASQUERADE verso la LAN in wg0.conf come sono scritte, senza controlli.</summary>
    public static IReadOnlyList<string> HomeNetworkCandidatesFromConf(string conf)
    {
        var found = new List<string>();
        foreach (var line in conf.Split('\n'))
        {
            var m = PostUpRegex().Match(line);
            if (!m.Success)
                continue;
            foreach (var command in m.Groups[1].Value.Split(';'))
            {
                if (!command.Contains("POSTROUTING", StringComparison.Ordinal) || !command.Contains("MASQUERADE", StringComparison.Ordinal))
                    continue;
                if (DestinationRegex().Match(command) is { Success: true } d)
                    found.Add(d.Groups[1].Value);
            }
        }
        return found;
    }

    /// <summary>Le reti usabili: IPv4, prefisso da /8 a /32, niente che tocchi la rete della VPN; in ordine, senza doppioni.</summary>
    public static IReadOnlyList<string> Normalize(IEnumerable<string> networks) =>
        networks.Select(TryNetwork).Where(n => n.HasValue).Select(n => n!.Value)
            .Where(n => !Overlaps(n, (Ip(10, 66, 0, 0), 24)))
            .Distinct()
            .OrderBy(n => n.Address).ThenBy(n => n.Prefix)
            .Select(n => $"{Text(n.Address)}/{n.Prefix.ToString(CultureInfo.InvariantCulture)}")
            .ToList();

    private static (uint Address, int Prefix)? TryNetwork(string text)
    {
        var parts = text.Trim().Split('/');
        if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var ip) || ip.AddressFamily != AddressFamily.InterNetwork
            || ip.ToString() != parts[0])
            return null;
        var prefix = 32;
        if (parts.Length == 2 && (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out prefix) || prefix is < 8 or > 32))
            return null;
        return (Value(ip) & Mask(prefix), prefix);
    }

    private static bool Contains(string network, IPAddress ip) =>
        TryNetwork(network) is { } n && (Value(ip) & Mask(n.Prefix)) == n.Address;

    private static bool Overlaps((uint Address, int Prefix) a, (uint Address, int Prefix) b)
    {
        var mask = Mask(Math.Min(a.Prefix, b.Prefix));
        return (a.Address & mask) == (b.Address & mask);
    }

    private static List<string> SortAddresses(IEnumerable<string> addresses) =>
        addresses.Distinct().OrderBy(a => Value(IPAddress.Parse(a))).ToList();

    private static uint Mask(int prefix) => prefix == 0 ? 0 : uint.MaxValue << (32 - prefix);

    private static uint Ip(byte a, byte b, byte c, byte d) => (uint)(a << 24 | b << 16 | c << 8 | d);

    private static uint Value(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return Ip(b[0], b[1], b[2], b[3]);
    }

    private static string Text(uint v) =>
        string.Join('.', new[] { v >> 24, (v >> 16) & 255, (v >> 8) & 255, v & 255 }.Select(x => x.ToString(CultureInfo.InvariantCulture)));

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,15}$")]
    private static partial Regex InterfaceRegex();

    [GeneratedRegex(@"^\s*PostUp\s*=\s*(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex PostUpRegex();

    [GeneratedRegex(@"(?:^|\s)-d\s+(\S+)")]
    private static partial Regex DestinationRegex();
}

/// <summary>Come sta la separazione: per /health.</summary>
/// <param name="Applied">Il contenitore wireguard ha applicato le regole (l'ultima volta senza errori).</param>
/// <param name="Current">Quelle applicate sono le ultime scritte da rdpm-sync.</param>
public sealed record VpnIsolationStatus(bool Applied, bool Current, DateTimeOffset? AppliedUtc, string Text);

/// <summary>
/// I due file della separazione nella cartella condivisa col contenitore wireguard: le regole, scritte da rdpm-sync in un
/// colpo solo (file temporaneo e poi rinomina), e «applicato», scritto dal ciclo del contenitore con l'impronta SHA-256
/// del file che ha applicato, l'ora e l'esito.
/// </summary>
public sealed class VpnIsolationFiles(string directory)
{
    public const string RulesFile = "rdpm-isola.regole";
    public const string AppliedFile = "rdpm-isola.applicato";

    public string Directory => directory;

    /// <summary>Scrive le regole (UTF-8 senza BOM) e ne dà l'impronta SHA-256 in esadecimale minuscolo, come <c>sha256sum</c>.</summary>
    public string Write(string rules)
    {
        var bytes = new UTF8Encoding(false).GetBytes(rules);
        var path = Path.Combine(directory, RulesFile);
        var temp = Path.Combine(directory, "." + RulesFile + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var f = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                f.Write(bytes);
                f.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* resta un .tmp nascosto */ }
            throw;
        }
        return Fingerprint(bytes);
    }

    public static string Fingerprint(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public const string NotApplied = "separazione non applicata";

    public VpnIsolationStatus Status()
    {
        string? current = null;
        try { current = Fingerprint(File.ReadAllBytes(Path.Combine(directory, RulesFile))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* nessuna regola scritta */ }

        Dictionary<string, string> applied;
        try { applied = Fields(File.ReadAllText(Path.Combine(directory, AppliedFile))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(false, false, null, current is null
                ? NotApplied + ": rdpm-sync non ha ancora scritto le regole"
                : NotApplied + ": il contenitore wireguard non le ha ancora applicate (manca il ciclo isola-account.sh: va ricostruita l'immagine)");
        }

        DateTimeOffset? at = applied.TryGetValue("ora", out var o)
            && DateTimeOffset.TryParse(o, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
        if (!applied.TryGetValue("esito", out var outcome) || outcome != "ok")
        {
            var message = applied.TryGetValue("messaggio", out var m) && m.Length > 0 ? m : "errore sconosciuto";
            if (message.Length > 200)
                message = message[..200];
            return new(false, false, at, NotApplied + ": il contenitore wireguard non riesce ad applicare le regole (" + message + ")");
        }
        var isCurrent = current is not null && applied.TryGetValue("impronta", out var fp) && fp == current;
        return new(true, isCurrent, at, isCurrent
            ? "separazione applicata"
            : "separazione applicata, ma non l'ultima versione delle regole: il contenitore wireguard la applica entro pochi secondi");
    }

    private static Dictionary<string, string> Fields(string text)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            var eq = line.IndexOf('=');
            if (eq > 0)
                fields[line[..eq].Trim()] = new string(line[(eq + 1)..].Trim().Where(c => !char.IsControl(c)).ToArray());
        }
        return fields;
    }
}
