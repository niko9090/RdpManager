using System.Security.Cryptography;
using System.Text;

namespace RdpmSync;

/// <summary>Di chi è un codice: l'account del token che l'ha chiesto e il nome del PC (solo per il registro).</summary>
public sealed record WebLinkOwner(long AccountId, string Username, string Device);

/// <summary>
/// Codici monouso per aprire la plancia web dall'app (POST /v1/web/link, poi GET /vpn/entra?c=…). Un codice è fatto di
/// 32 byte casuali in base64url, vale 60 secondi e una volta sola. Sta solo in memoria e solo come SHA-256: dopo un
/// riavvio del server non vale più. Al massimo 5 codici validi per account: il sesto butta il più vecchio.
/// </summary>
public sealed class WebLinks(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);
    public const int MaxPerAccount = 5;

    private sealed record Entry(WebLinkOwner Owner, long Sequence, DateTimeOffset Expires);

    private readonly Dictionary<string, Entry> _codes = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private long _sequence;

    public string Create(long accountId, string username, string device)
    {
        var code = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var now = time.GetUtcNow();
        lock (_lock)
        {
            foreach (var expired in _codes.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToList())
                _codes.Remove(expired);
            var mine = _codes.Where(p => p.Value.Owner.AccountId == accountId).OrderBy(p => p.Value.Sequence).ToList();
            foreach (var old in mine.Take(Math.Max(0, mine.Count - MaxPerAccount + 1)))
                _codes.Remove(old.Key);
            _codes[Hash(code)] = new Entry(new WebLinkOwner(accountId, username, device), ++_sequence, now + Lifetime);
        }
        return code;
    }

    /// <summary>Il proprietario del codice, che da qui non vale più; null se è sbagliato, scaduto o già usato.</summary>
    public WebLinkOwner? Use(string? code)
    {
        // Un codice vero è lungo 43 caratteri: il resto non si guarda neanche.
        if (code is not { Length: > 0 and <= 64 } || !code.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
            return null;
        var key = Hash(code);
        lock (_lock)
        {
            if (!_codes.Remove(key, out var entry))
                return null;
            return entry.Expires > time.GetUtcNow() ? entry.Owner : null;
        }
    }

    private static string Hash(string code) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(code)));
}
