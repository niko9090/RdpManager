using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RdpManager.Core;

/// <summary>File .rdpm protetto: manca la password del file, oppure è sbagliata.</summary>
public sealed class RdpmPasswordException(string message, bool passwordMissing) : Exception(message)
{
    /// <summary>Vero se il file è cifrato e non è stata indicata nessuna password.</summary>
    public bool PasswordMissing { get; } = passwordMissing;
}

public enum ImportMode
{
    /// <summary>Aggiunge le connessioni nuove; quelle già presenti (stesso Id o stessa destinazione) restano come sono.</summary>
    Merge,
    /// <summary>
    /// Sostituisce tutte le connessioni e le cartelle con quelle del file; impostazioni, profili di credenziali e
    /// testi rapidi restano (quelli del file si aggiungono senza doppioni: le loro password non andrebbero perse).
    /// </summary>
    Replace,
}

/// <param name="Added">Connessioni aggiunte.</param>
/// <param name="Skipped">Doppioni non importati.</param>
/// <param name="Removed">Connessioni tolte (solo in sostituzione).</param>
/// <param name="ProfilesAdded">Profili di credenziali aggiunti.</param>
/// <param name="QuickTextsAdded">Testi rapidi aggiunti.</param>
/// <param name="SettingsApplied">Le impostazioni dell'app contenute nel file sono state applicate.</param>
/// <param name="PasswordsImported">
/// Password arrivate dal file (dalla 1.5.1): delle connessioni e dei profili aggiunti, più quelle date a una
/// connessione o a un profilo già presente che non l'aveva.
/// </param>
/// <param name="ConnectionsLinkedToProfile">Connessioni già presenti, senza password, collegate al profilo del file.</param>
public sealed record ImportResult(int Added, int Skipped, int Removed, int ProfilesAdded = 0, int QuickTextsAdded = 0,
    bool SettingsApplied = false, int PasswordsImported = 0, int ConnectionsLinkedToProfile = 0)
{
    /// <summary>Riepilogo da mostrare dopo l'importazione: connessioni, password e profili importati.</summary>
    public string Summary()
    {
        var parts = new List<string> { Added == 1 ? "Aggiunta 1 connessione" : $"Aggiunte {Added} connessioni" };
        if (Skipped > 0)
            parts.Add($"{Skipped} già presenti");
        if (Removed > 0)
            parts.Add($"{Removed} sostituite");
        var lines = new List<string> { string.Join(", ", parts) + "." };
        lines.Add(PasswordsImported switch
        {
            0 => "Nessuna password importata.",
            1 => "1 password importata.",
            _ => $"{PasswordsImported} password importate.",
        });
        lines.Add(ProfilesAdded switch
        {
            0 => "Nessun profilo di credenziali nuovo.",
            1 => "1 profilo di credenziali importato.",
            _ => $"{ProfilesAdded} profili di credenziali importati.",
        });
        if (ConnectionsLinkedToProfile > 0)
            lines.Add(ConnectionsLinkedToProfile == 1
                ? "1 connessione già presente è stata collegata al suo profilo."
                : $"{ConnectionsLinkedToProfile} connessioni già presenti sono state collegate al loro profilo.");
        if (QuickTextsAdded > 0)
            lines.Add(QuickTextsAdded == 1 ? "1 testo rapido aggiunto." : $"{QuickTextsAdded} testi rapidi aggiunti.");
        if (SettingsApplied)
            lines.Add("Impostazioni dell'app applicate.");
        return string.Join("\n", lines);
    }
}

/// <summary>
/// Esportazione e importazione delle connessioni in un file .rdpm (JSON).
/// Le password non vengono mai scritte in chiaro: si escludono, oppure si cifrano con AES-GCM
/// usando una chiave ricavata dalla password del file con PBKDF2-SHA256.
/// Le password DPAPI di connections.json non si copiano così come sono (valgono solo per l'utente Windows che le ha
/// create): si esportano quelle decifrate in memoria, ricifrate con la password del file.
/// Dalla 1.2 il file contiene anche i profili di credenziali (le loro password seguono le stesse regole) e i testi rapidi;
/// la 1.1 legge questi file ignorando le parti nuove.
/// </summary>
public static class RdpmFile
{
    public const string Extension = ".rdpm";
    public const string DialogFilter = "Connessioni RdpManager (*.rdpm)|*.rdpm|Tutti i file (*.*)|*.*";
    public const string FormatName = "rdpm";
    public const int FormatVersion = 1;
    public const int DefaultIterations = 600_000;

    private const int SaltSize = 16, KeySize = 32, NonceSize = 12, TagSize = 16;
    private const string CheckText = "RdpManager/rdpm/check";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    /// Esporta connessioni, cartelle, profili di credenziali e testi rapidi del documento; con
    /// <paramref name="includeSettings"/> anche le impostazioni dell'app (scorciatoie, tema…), senza ciò che vale
    /// solo per questo PC (monitor, sessioni da riaprire). Le impostazioni non contengono password.
    /// </summary>
    public static string Export(ConnectionsDocument doc, string? filePassword = null, int iterations = DefaultIterations,
        bool includeSettings = false)
    {
        ArgumentNullException.ThrowIfNull(doc);
        return Export(doc.Connections, doc.AllGroups(), filePassword, iterations, doc.CredentialProfiles, doc.QuickTexts,
            includeSettings ? doc.Settings.ForExport() : null, doc.FolderSettings);
    }

    /// <param name="filePassword">null o vuota = password escluse; altrimenti le password vengono cifrate con questa.</param>
    public static string Export(IEnumerable<RdpConnection> connections, IEnumerable<string>? groups = null,
        string? filePassword = null, int iterations = DefaultIterations,
        IEnumerable<CredentialProfile>? profiles = null, IEnumerable<QuickText>? quickTexts = null,
        AppSettings? settings = null, IEnumerable<FolderSettings>? folderSettings = null)
    {
        ArgumentNullException.ThrowIfNull(connections);
        var file = new RdpmDocument
        {
            Format = FormatName,
            Version = FormatVersion,
            ExportedUtc = DateTime.UtcNow,
            App = $"RdpManager {AppInfo.VersionText}",
            Groups = (groups ?? []).Select(RdpConnection.NormalizeGroup).Where(g => g.Length > 0)
                .Distinct(StringComparer.CurrentCultureIgnoreCase).ToList(),
            Settings = settings,
        };

        byte[]? key = null;
        if (!string.IsNullOrEmpty(filePassword))
        {
            var salt = RandomNumberGenerator.GetBytes(SaltSize);
            key = DeriveKey(filePassword, salt, iterations);
            file.Encryption = new RdpmEncryption
            {
                Kdf = "PBKDF2-SHA256",
                Iterations = iterations,
                Salt = Convert.ToBase64String(salt),
                Cipher = "AES-256-GCM",
                Check = Seal(key, Encoding.UTF8.GetBytes(CheckText), "check"),
            };
        }

        try
        {
            foreach (var c in connections)
            {
                var copy = c.Clone();
                copy.Password = null;
                copy.ProtectedPassword = null;
                string? sealedPassword = key is not null && !string.IsNullOrEmpty(c.Password)
                    ? Seal(key, Encoding.UTF8.GetBytes(c.Password), c.Id.ToString())
                    : null;
                file.Connections.Add(new RdpmEntry { Connection = copy, EncryptedPassword = sealedPassword });
            }
            foreach (var p in profiles ?? [])
            {
                var copy = p.Clone();
                copy.Password = null;
                copy.ProtectedPassword = null;
                string? sealedPassword = key is not null && !string.IsNullOrEmpty(p.Password)
                    ? Seal(key, Encoding.UTF8.GetBytes(p.Password), ProfileContext(p.Id))
                    : null;
                file.CredentialProfiles.Add(new RdpmProfileEntry { Profile = copy, EncryptedPassword = sealedPassword });
            }
            file.QuickTexts = (quickTexts ?? []).Select(t => t.Clone()).ToList();
            file.FolderSettings = (folderSettings ?? []).Select(f => f.Clone()).ToList();
        }
        finally
        {
            if (key is not null)
                CryptographicOperations.ZeroMemory(key);
        }
        return JsonSerializer.Serialize(file, JsonOptions);
    }

    /// <summary>
    /// Password che un'esportazione cifrata porta nel file: quelle delle connessioni e dei profili di credenziali
    /// leggibili in memoria (non quelle DPAPI di un altro utente o PC, che restano illeggibili).
    /// </summary>
    public static int CountExportablePasswords(ConnectionsDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        return doc.Connections.Count(c => !string.IsNullOrEmpty(c.Password))
               + doc.CredentialProfiles.Count(p => !string.IsNullOrEmpty(p.Password));
    }

    /// <summary>
    /// Password salvate che questo PC non riesce a leggere (cifrate DPAPI da un altro utente o PC, o ancora sigillate):
    /// non possono entrare nel file e andrebbero reinserite.
    /// </summary>
    public static int CountUnreadablePasswords(ConnectionsDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        return doc.Connections.Count(c => string.IsNullOrEmpty(c.Password) && !string.IsNullOrEmpty(c.ProtectedPassword))
               + doc.CredentialProfiles.Count(p => string.IsNullOrEmpty(p.Password) && !string.IsNullOrEmpty(p.ProtectedPassword));
    }

    /// <summary>Avviso sulle password che non si possono esportare; null = nessuna.</summary>
    public static string? UnreadablePasswordsWarning(ConnectionsDocument doc)
    {
        int n = CountUnreadablePasswords(doc);
        if (n == 0)
            return null;
        var what = n == 1 ? "1 password salvata non si può leggere" : $"{n} password salvate non si possono leggere";
        return $"{what} su questo PC (cifrate da un altro utente Windows o PC) e non entrerà nel file. " +
               "Apri la connessione o il profilo, reinserisci la password e riesporta.";
    }

    /// <summary>
    /// Scelta proposta nell'esportazione (dalla 1.5.1): con le password, cifrate, quando ce n'è almeno una salvata;
    /// senza, se non ce ne sono.
    /// </summary>
    public static bool ProposeWithPasswords(ConnectionsDocument doc) => CountExportablePasswords(doc) > 0;

    /// <summary>Avviso da mostrare se si sceglie di esportare senza password pur avendone; null = nessun avviso.</summary>
    public static string? WithoutPasswordsWarning(ConnectionsDocument doc)
    {
        int n = CountExportablePasswords(doc);
        if (n == 0)
            return null;
        var what = n == 1 ? "c'è 1 password salvata" : $"ci sono {n} password salvate";
        return $"Nelle connessioni e nei profili di credenziali {what}. Senza password il file non le conterrà " +
               "e sull'altro PC andranno reinserite una per una.\n\nEsportare comunque senza password?";
    }

    public static void Save(string path, IEnumerable<RdpConnection> connections, IEnumerable<string>? groups = null,
        string? filePassword = null) =>
        File.WriteAllText(path, Export(connections, groups, filePassword), new UTF8Encoding(false));

    public static void Save(string path, ConnectionsDocument doc, string? filePassword = null, bool includeSettings = false) =>
        File.WriteAllText(path, Export(doc, filePassword, includeSettings: includeSettings), new UTF8Encoding(false));

    /// <summary>Vero se il file contiene password cifrate e quindi serve la password del file.</summary>
    /// <exception cref="InvalidDataException">Il contenuto non è un file .rdpm valido.</exception>
    public static bool IsEncrypted(string json) => ReadDocument(json).Encryption is not null;

    /// <summary>
    /// Toglie a capo e caratteri nulli da una password importata: finirebbero su una riga dello stdin di FreeRDP e
    /// farebbero passare il resto come argomenti (iniezione con /args-from:stdin).
    /// </summary>
    internal static string StripLineBreaks(string password) =>
        string.Concat(password.Where(ch => ch is not ((char)13 or (char)10 or (char)0)));

    /// <summary>Legge un .rdpm; le password decifrate finiscono in <see cref="RdpConnection.Password"/>.</summary>
    /// <exception cref="RdpmPasswordException">File cifrato e password del file mancante o sbagliata.</exception>
    /// <exception cref="InvalidDataException">Il contenuto non è un file .rdpm valido.</exception>
    public static ConnectionsDocument Import(string json, string? filePassword = null)
    {
        var file = ReadDocument(json);
        byte[]? key = null;
        if (file.Encryption is { } enc)
        {
            if (string.IsNullOrEmpty(filePassword))
                throw new RdpmPasswordException("Il file contiene password cifrate: indica la password del file.", passwordMissing: true);
            if (enc.Iterations is < 1000 or > 10_000_000 || !TryBase64(enc.Salt, out var salt) || salt.Length < 8)
                throw new InvalidDataException("Parametri di cifratura del file .rdpm non validi.");
            key = DeriveKey(filePassword, salt, enc.Iterations);
            if (!TryOpen(key, enc.Check, "check", out var check) || Encoding.UTF8.GetString(check) != CheckText)
            {
                CryptographicOperations.ZeroMemory(key);
                throw new RdpmPasswordException("Password del file sbagliata: nessuna connessione è stata importata.", passwordMissing: false);
            }
        }

        try
        {
            var doc = new ConnectionsDocument { Groups = file.Groups ?? [] };
            if (file.Settings is { } settings)
            {
                settings.Normalize();
                doc.Settings = settings;
                doc.SettingsIncluded = true;
            }
            foreach (var entry in file.Connections ?? [])
            {
                if (entry?.Connection is not { } c)
                    continue;
                c.ProtectedPassword = null;
                c.Password = null;
                if (entry.EncryptedPassword is { } sealedPassword && key is not null)
                {
                    if (!TryOpen(key, sealedPassword, c.Id.ToString(), out var plain))
                        throw new InvalidDataException($"La password della connessione «{c.DisplayName}» è danneggiata.");
                    c.Password = StripLineBreaks(Encoding.UTF8.GetString(plain));
                }
                c.Group = RdpConnection.NormalizeGroup(c.Group);
                c.Color = RdpConnection.NormalizeColor(c.Color);
                c.Name ??= "";
                c.Host ??= "";
                c.Username ??= "";
                c.Domain ??= "";
                c.Label ??= "";
                c.MacAddress ??= "";
                c.GatewayHost ??= "";
                doc.Connections.Add(c);
            }
            foreach (var entry in file.CredentialProfiles ?? [])
            {
                if (entry?.Profile is not { } p)
                    continue;
                p.Repair();
                p.ProtectedPassword = null;
                p.Password = null;
                if (entry.EncryptedPassword is { } sealedPassword && key is not null)
                {
                    if (!TryOpen(key, sealedPassword, ProfileContext(p.Id), out var plain))
                        throw new InvalidDataException($"La password del profilo «{p.DisplayName}» è danneggiata.");
                    p.Password = StripLineBreaks(Encoding.UTF8.GetString(plain));
                }
                doc.CredentialProfiles.Add(p);
            }
            foreach (var fs in file.FolderSettings ?? [])
            {
                if (fs is null)
                    continue;
                fs.Repair();
                if (fs.Path.Length > 0 && !fs.IsEmpty)
                    doc.FolderSettings.Add(fs);
            }
            foreach (var t in file.QuickTexts ?? [])
            {
                if (t is null)
                    continue;
                t.Repair();
                doc.QuickTexts.Add(t);
            }
            return doc;
        }
        finally
        {
            if (key is not null)
                CryptographicOperations.ZeroMemory(key);
        }
    }

    public static ConnectionsDocument Load(string path, string? filePassword = null) =>
        Import(File.ReadAllText(path), filePassword);

    /// <summary>
    /// Porta in <paramref name="target"/> le connessioni importate.
    /// In unione salta i doppioni (stesso Id o stessa destinazione host/porta/utente/dominio, anche dentro il file stesso);
    /// in sostituzione rimpiazza connessioni e cartelle.
    /// </summary>
    /// <param name="applySettings">Applica anche le impostazioni dell'app contenute nel file (se ci sono).</param>
    public static ImportResult ApplyImport(ConnectionsDocument target, ConnectionsDocument imported, ImportMode mode,
        bool applySettings = false)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(imported);
        int removed = 0;
        if (mode == ImportMode.Replace)
        {
            removed = target.Connections.Count;
            target.Connections = [];
            target.Groups = [];
            target.FolderSettings = [];
        }

        // Profili: un doppione (stesso Id, o stesso nome/utente/dominio) non si aggiunge e le connessioni importate
        // che lo usavano vengono collegate a quello già presente.
        var profileMap = new Dictionary<Guid, Guid>();
        int profilesAdded = 0, passwords = 0, linked = 0;
        foreach (var p in imported.CredentialProfiles)
        {
            var existing = target.CredentialProfiles.FirstOrDefault(e => e.Id == p.Id)
                           ?? target.CredentialProfiles.FirstOrDefault(e => e.IsSameAs(p));
            if (existing is not null)
            {
                if (!existing.HasPassword && !string.IsNullOrEmpty(p.Password))
                {
                    existing.Password = p.Password;
                    passwords++;
                }
                profileMap[p.Id] = existing.Id;
                continue;
            }
            target.CredentialProfiles.Add(p);
            profileMap[p.Id] = p.Id;
            profilesAdded++;
            if (!string.IsNullOrEmpty(p.Password))
                passwords++;
        }
        // Un riferimento a un profilo che non è nel file resta solo se il profilo esiste già qui.
        Guid? MapProfile(Guid? id) =>
            id is not Guid g ? null
            : profileMap.TryGetValue(g, out var mapped) ? mapped
            : target.FindProfile(g) is not null ? g
            : null;

        int added = 0, skipped = 0;
        foreach (var c in imported.Connections)
        {
            c.CredentialProfileId = MapProfile(c.CredentialProfileId);
            c.GatewayProfileId = MapProfile(c.GatewayProfileId);
            if (c.GatewayCredentials == GatewayCredentialsSource.Profile && c.GatewayProfileId is null)
                c.GatewayCredentials = GatewayCredentialsSource.SameAsConnection;
            var existing = target.Connections.FirstOrDefault(e => e.IsSameTarget(c));
            // Stesso Id ma computer diverso non è un doppione: è un'altra connessione (Id ripetuto per errore), si tiene con un Id nuovo.
            if (existing is null && target.Connections.Any(e => e.Id == c.Id))
                c.Id = Guid.NewGuid();
            if (existing is not null)
            {
                // Il doppione non si aggiunge, ma se a quella esistente manca la password si prende quella del file;
                // se nel file usava un profilo e qui non ne ha, la si collega al profilo, che porta la password.
                if (!existing.HasPassword && !string.IsNullOrEmpty(c.Password))
                {
                    existing.Password = c.Password;
                    passwords++;
                }
                else if (!existing.HasPassword && existing.CredentialProfileId is null
                         && target.FindProfile(c.CredentialProfileId) is not null)
                {
                    existing.CredentialProfileId = c.CredentialProfileId;
                    linked++;
                }
                skipped++;
                continue;
            }
            target.Connections.Add(c);
            added++;
            if (!string.IsNullOrEmpty(c.Password))
                passwords++;
        }
        foreach (var g in imported.Groups)
            target.AddFolder("", g);
        // Impostazioni delle cartelle: quelle già presenti qui restano; le altre si aggiungono (profilo rimappato).
        foreach (var fs in imported.FolderSettings)
        {
            if (target.FindFolderSettings(fs.Path) is not null)
                continue;
            target.SetFolderSettings(fs.Path, MapProfile(fs.CredentialProfileId), fs.Resolution, fs.DesktopWidth, fs.DesktopHeight);
        }

        // Testi rapidi: si aggiungono quelli che mancano (stesso Id o stesso testo); non si tolgono mai.
        int quickTextsAdded = 0;
        foreach (var t in imported.QuickTexts)
        {
            if (target.QuickTexts.Any(e => e.Id == t.Id || e.Text == t.Text))
                continue;
            target.QuickTexts.Add(t);
            quickTextsAdded++;
        }
        bool settingsApplied = applySettings && imported.SettingsIncluded;
        if (settingsApplied)
            target.Settings.ApplyPortable(imported.Settings);
        if (mode == ImportMode.Replace)
            target.Settings.OpenSessions.RemoveAll(id => target.Find(id) is null);
        return new ImportResult(added, skipped, removed, profilesAdded, quickTextsAdded, settingsApplied, passwords, linked);
    }

    /// <summary>Vero se <paramref name="json"/> è un .rdpm di una versione del formato più recente di questa (serve un
    /// RdpManager più nuovo per leggerlo).</summary>
    public static bool IsNewerFormat(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<RdpmDocument>(json, JsonOptions) is { } file
                && string.Equals(file.Format, FormatName, StringComparison.OrdinalIgnoreCase)
                && file.Version > FormatVersion;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static RdpmDocument ReadDocument(string json)
    {
        RdpmDocument? file;
        try
        {
            file = JsonSerializer.Deserialize<RdpmDocument>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Il file non è un'esportazione di RdpManager (.rdpm) valida.", ex);
        }
        if (file is null || !string.Equals(file.Format, FormatName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Il file non è un'esportazione di RdpManager (.rdpm).");
        if (file.Version > FormatVersion)
            throw new InvalidDataException($"Il file .rdpm è di una versione più recente ({file.Version}): aggiorna RdpManager.");
        return file;
    }

    /// <summary>Contesto autenticato della password di un profilo: diverso da quello delle connessioni, così non si scambiano.</summary>
    private static string ProfileContext(Guid id) => "profile:" + id;

    private static byte[] DeriveKey(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, KeySize);

    /// <summary>base64(nonce | testo cifrato | tag); <paramref name="context"/> è autenticato ma non cifrato.</summary>
    private static string Seal(byte[] key, byte[] plain, string context)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];
        using (var aes = new AesGcm(key, TagSize))
            aes.Encrypt(nonce, plain, cipher, tag, Encoding.UTF8.GetBytes(context));
        return Convert.ToBase64String([.. nonce, .. cipher, .. tag]);
    }

    private static bool TryOpen(byte[] key, string? sealedBase64, string context, out byte[] plain)
    {
        plain = [];
        if (!TryBase64(sealedBase64, out var data) || data.Length < NonceSize + TagSize)
            return false;
        var result = new byte[data.Length - NonceSize - TagSize];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(data.AsSpan(0, NonceSize), data.AsSpan(NonceSize, result.Length),
                data.AsSpan(data.Length - TagSize), result, Encoding.UTF8.GetBytes(context));
        }
        catch (CryptographicException)
        {
            return false;
        }
        plain = result;
        return true;
    }

    private static bool TryBase64(string? text, out byte[] data)
    {
        data = [];
        if (string.IsNullOrEmpty(text))
            return false;
        try
        {
            data = Convert.FromBase64String(text);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private sealed class RdpmDocument
    {
        public string Format { get; set; } = "";
        public int Version { get; set; }
        public DateTime? ExportedUtc { get; set; }
        public string? App { get; set; }
        public RdpmEncryption? Encryption { get; set; }
        public List<string> Groups { get; set; } = [];
        public List<RdpmEntry> Connections { get; set; } = [];
        public List<RdpmProfileEntry> CredentialProfiles { get; set; } = [];
        public List<QuickText> QuickTexts { get; set; } = [];
        public List<FolderSettings> FolderSettings { get; set; } = [];
        public AppSettings? Settings { get; set; }
    }

    private sealed class RdpmProfileEntry
    {
        public CredentialProfile? Profile { get; set; }
        public string? EncryptedPassword { get; set; }
    }


    private sealed class RdpmEncryption
    {
        public string Kdf { get; set; } = "";
        public int Iterations { get; set; }
        public string Salt { get; set; } = "";
        public string Cipher { get; set; } = "";
        public string Check { get; set; } = "";
    }

    private sealed class RdpmEntry
    {
        public RdpConnection? Connection { get; set; }
        public string? EncryptedPassword { get; set; }
    }
}
