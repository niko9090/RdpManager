using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace RdpManager.Core;

/// <summary>
/// «Desktop remoto» verso un PC della VPN (dalla plancia di marshmelloVPN o da quella di RdpManager): quale connessione
/// salvata usare, così il PC si apre con le credenziali dell'utente anche se l'aveva salvato col nome e non con l'IP della
/// VPN. Nessuna interfaccia: si prova da sola e il documento non viene mai modificato.
/// </summary>
public static class VpnPcConnection
{
    /// <summary>
    /// La connessione da aprire per il PC <paramref name="pcName"/> con l'indirizzo VPN <paramref name="vpnAddress"/>, o null
    /// se nessuna è sua (allora si apre una connessione temporanea). Candidati, in ordine di preferenza:
    /// (a) della cartella marshmelloVPN con host = indirizzo; (b) host = indirizzo; (c) host = nome DNS del PC nella VPN
    /// («pc-fisso.vpn», <see cref="DnsName"/>); (d) host = nome del PC, anche con un dominio («pc-fisso.lan», ma non
    /// «pc-fisso2»); (e) nome della connessione = nome del PC. Si sceglie il primo con le credenziali, altrimenti il primo.
    /// Una connessione trovata per nome si apre come copia verso l'indirizzo VPN (vedi <see cref="ToVpnAddress"/>).
    /// </summary>
    public static RdpConnection? Find(IReadOnlyList<RdpConnection> connections, string pcName, string vpnAddress)
    {
        var address = VpnDashboardModel.StripMask(vpnAddress ?? "");
        var name = (pcName ?? "").Trim();
        var dns = DnsName(name);

        var candidates = connections
            .Select((c, index) => (Connection: c, Index: index, Rank: Rank(c, name, address, dns)))
            .Where(x => x.Rank >= 0)
            .OrderBy(x => x.Rank).ThenBy(x => x.Index)
            .Select(x => x.Connection)
            .ToList();
        if (candidates.Count == 0)
            return null;
        var chosen = candidates.FirstOrDefault(HasCredentials) ?? candidates[0];
        return address.Length == 0 || chosen.Host.Trim().Equals(address, StringComparison.OrdinalIgnoreCase)
            ? chosen
            : ToVpnAddress(chosen, address);
    }

    /// <summary>Preferenza del candidato (0 = la migliore), -1 se la connessione non è di questo PC.</summary>
    private static int Rank(RdpConnection c, string name, string address, string dns)
    {
        var host = (c.Host ?? "").Trim();
        if (address.Length > 0 && host.Equals(address, StringComparison.OrdinalIgnoreCase))
            return c.AutoVpnDevice is not null ? 0 : 1;
        if (name.Length == 0)
            return -1;
        // Una connessione della cartella marshmelloVPN è di un PC preciso: se è di un altro PC non è questo, anche col suo nome.
        if (c.AutoVpnDevice is { } device && !device.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            return -1;
        if (host.Length > 0 && dns.Length > 0 && host.TrimEnd('.').Equals(dns, StringComparison.OrdinalIgnoreCase))
            return 2;
        if (host.Equals(name, StringComparison.OrdinalIgnoreCase)
            || (host.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase) && !IPAddress.TryParse(host, out _)))
            return 3;
        if (c.DisplayName.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            return 4;
        return -1;
    }

    /// <summary>Ha credenziali utili: un profilo, oppure utente e password.</summary>
    public static bool HasCredentials(RdpConnection c) =>
        c.CredentialProfileId is not null || (c.Username.Trim().Length > 0 && c.HasPassword);

    /// <summary>
    /// Copia della connessione verso l'indirizzo VPN, diretta (senza gateway) e fuori dalla cartella marshmelloVPN: credenziali,
    /// profilo, porta e impostazioni restano. L'Id deriva dall'Id originale e dall'indirizzo (<see cref="CopyId"/>), così la
    /// stessa richiesta dà sempre lo stesso Id (una sola scheda). L'originale non cambia.
    /// </summary>
    public static RdpConnection ToVpnAddress(RdpConnection original, string vpnAddress)
    {
        var address = VpnDashboardModel.StripMask(vpnAddress ?? "");
        var copy = original.Clone();
        copy.Id = CopyId(original.Id, address);
        if (string.IsNullOrWhiteSpace(copy.Name))
            copy.Name = original.DisplayName; // senza nome si vedrebbe l'IP al posto del nome con cui l'utente la conosce
        copy.Host = address;
        copy.UseGateway = false;
        copy.GatewayHost = "";
        copy.AutoVpnDevice = null;
        return copy;
    }

    /// <summary>Id della copia verso la VPN: sempre lo stesso per la stessa connessione e lo stesso indirizzo.</summary>
    public static Guid CopyId(Guid original, string vpnAddress)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"vpn-pc|{original:N}|{(vpnAddress ?? "").Trim().ToLowerInvariant()}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    /// <summary>
    /// Nome DNS del PC nella VPN: il nome ripulito più «.vpn» («PC FISSO» → «pc-fisso.vpn»); vuoto se dal nome non resta niente.
    /// Ripulito = minuscolo, lettere accentate senza accento, solo a-z e 0-9, il resto diventa «-» (senza trattini doppi,
    /// iniziali o finali), al massimo 63 caratteri.
    /// </summary>
    public static string DnsName(string? pcName)
    {
        var label = DnsLabel(pcName);
        return label.Length == 0 ? "" : label + ".vpn";
    }

    private static string DnsLabel(string? pcName)
    {
        var sb = new StringBuilder();
        foreach (var ch in (pcName ?? "").Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue; // l'accento staccato dalla lettera: «è» → «e»
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
                sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-')
                sb.Append('-');
        }
        var label = sb.ToString().Trim('-');
        return label.Length > 63 ? label[..63].TrimEnd('-') : label;
    }
}
