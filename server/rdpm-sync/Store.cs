using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace RdpmSync;

public sealed record Account(long Id, string Username, byte[] Hash, byte[] Salt, int Iterations, bool Disabled,
    bool MustChangePassword = false, long Generation = 1, byte[]? PrevHash = null, byte[]? PrevSalt = null, int? PrevIterations = null);

public sealed record TokenInfo(long TokenId, long AccountId, string Username, DateTimeOffset ExpiresUtc);

/// <summary><paramref name="Generation"/>: generazione dell'account quando il documento è stato scritto.</summary>
public sealed record DocumentInfo(long Version, byte[] Blob, DateTimeOffset UpdatedUtc, long Generation = 1);

public enum PutResult { Ok, Conflict }

public enum PasswordChangeResult { Ok, Conflict, DocumentRequired }

/// <param name="FixedIp">IP fisso, acceso dalla plancia: il PC non scade mai per inattività.</param>
public sealed record VpnDevice(long Id, long AccountId, string Name, string PublicKey, string Address, DateTimeOffset CreatedUtc,
    DateTimeOffset? LastSeenUtc = null, bool FixedIp = false);

/// <summary>File in transito fra due PC dello stesso account.</summary>
/// <param name="CreatedUtc">Inizio del caricamento; per un file pronto, quando è diventato pronto.</param>
/// <param name="State"><see cref="Uploading"/> (il destinatario non lo vede) o <see cref="Ready"/>.</param>
/// <param name="PartSize">Grandezza dei pezzi del caricamento a pezzi; 0 per un file mandato con la rotta vecchia.</param>
/// <param name="Sha256">Impronta di tutto il file (esadecimale minuscolo), calcolata quando diventa pronto.</param>
/// <param name="FromDeviceId">PC che ha cominciato il caricamento: solo lui lo continua, lo completa o lo annulla.</param>
public sealed record TransferInfo(string Id, long AccountId, string FromName, string ToName, string FileName, long Size,
    DateTimeOffset CreatedUtc, string State = TransferInfo.Ready, long PartSize = 0, string? Sha256 = null, long? FromDeviceId = null)
{
    public const string Uploading = "uploading", Ready = "ready";

    /// <summary>Numero dei pezzi: l'ultimo è più corto; un file vuoto non ne ha.</summary>
    public long Parts => PartSize <= 0 ? 0 : Size / PartSize + (Size % PartSize == 0 ? 0 : 1);
}

/// <summary>Database SQLite: account, token (se ne salva solo l'hash) e un documento cifrato per account.</summary>
public sealed class Store
{
    private readonly string _connectionString;
    private readonly TimeProvider _time;

    public Store(string path, TimeProvider time)
    {
        _time = time;
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            ForeignKeys = true,
        }.ToString();
        using var c = Open();
        Exec(c, "PRAGMA journal_mode=WAL");
        Exec(c, """
            CREATE TABLE IF NOT EXISTS accounts(
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              username TEXT NOT NULL UNIQUE COLLATE NOCASE,
              hash BLOB NOT NULL, salt BLOB NOT NULL, iterations INTEGER NOT NULL,
              disabled INTEGER NOT NULL DEFAULT 0,
              created_utc INTEGER NOT NULL,
              must_change_password INTEGER NOT NULL DEFAULT 0,
              generation INTEGER NOT NULL DEFAULT 1,
              prev_hash BLOB, prev_salt BLOB, prev_iterations INTEGER);
            CREATE TABLE IF NOT EXISTS tokens(
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              account_id INTEGER NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
              token_hash TEXT NOT NULL UNIQUE,
              label TEXT,
              created_utc INTEGER NOT NULL, expires_utc INTEGER NOT NULL,
              revoked INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS documents(
              account_id INTEGER PRIMARY KEY REFERENCES accounts(id) ON DELETE CASCADE,
              version INTEGER NOT NULL, blob BLOB NOT NULL, updated_utc INTEGER NOT NULL,
              generation INTEGER NOT NULL DEFAULT 1);
            CREATE TABLE IF NOT EXISTS vpn_devices(
              id INTEGER PRIMARY KEY AUTOINCREMENT,
              account_id INTEGER NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
              name TEXT NOT NULL COLLATE NOCASE,
              public_key TEXT NOT NULL UNIQUE,
              address TEXT NOT NULL UNIQUE,
              created_utc INTEGER NOT NULL,
              last_seen_utc INTEGER,
              fixed_ip INTEGER NOT NULL DEFAULT 0,
              UNIQUE(account_id, name));
            CREATE TABLE IF NOT EXISTS transfers(
              id TEXT PRIMARY KEY,
              account_id INTEGER NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
              from_name TEXT NOT NULL, to_name TEXT NOT NULL COLLATE NOCASE,
              file_name TEXT NOT NULL, size INTEGER NOT NULL,
              created_utc INTEGER NOT NULL,
              state TEXT NOT NULL DEFAULT 'ready',
              part_size INTEGER NOT NULL DEFAULT 0,
              sha256 TEXT,
              from_device INTEGER,
              touched_utc INTEGER);
            CREATE TABLE IF NOT EXISTS transfer_parts(
              transfer_id TEXT NOT NULL REFERENCES transfers(id) ON DELETE CASCADE,
              idx INTEGER NOT NULL,
              PRIMARY KEY(transfer_id, idx)) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS settings(
              name TEXT PRIMARY KEY,
              value TEXT NOT NULL);
            """);
        // Database creati prima: aggiunge le colonne che mancano (ultimo contatto, IP fisso, generazione e segreto precedente).
        AddColumnIfMissing(c, "vpn_devices", "last_seen_utc", "INTEGER");
        if (AddColumnIfMissing(c, "vpn_devices", "fixed_ip", "INTEGER NOT NULL DEFAULT 0"))
        {
            // Primo avvio della 1.4 su questo database (una volta sola): il conto della scadenza riparte da adesso per
            // tutti i PC, così il primo giro non toglie quelli spenti da tempo prima che si possa fissarne l'IP.
            using var start = c.CreateCommand();
            start.CommandText = "UPDATE vpn_devices SET last_seen_utc = $n WHERE last_seen_utc IS NULL OR last_seen_utc < $n";
            start.Parameters.AddWithValue("$n", _time.GetUtcNow().ToUnixTimeSeconds());
            start.ExecuteNonQuery();
        }
        AddColumnIfMissing(c, "accounts", "must_change_password", "INTEGER NOT NULL DEFAULT 0");
        AddColumnIfMissing(c, "accounts", "generation", "INTEGER NOT NULL DEFAULT 1");
        AddColumnIfMissing(c, "accounts", "prev_hash", "BLOB");
        AddColumnIfMissing(c, "accounts", "prev_salt", "BLOB");
        AddColumnIfMissing(c, "accounts", "prev_iterations", "INTEGER");
        using (var tx = c.BeginTransaction())
        {
            // Primo avvio della 1.6 su questo database (una volta sola): gli account che ci sono già tengono la rete di casa,
            // come prima della separazione fra account; quelli creati da qui in poi partono senza. Colonna e permesso in una
            // transazione sola: se il processo si ferma a metà, al riavvio la migrazione si rifà da capo.
            if (AddColumnIfMissing(c, "accounts", "home_lan", "INTEGER NOT NULL DEFAULT 0", tx))
                Exec(c, "UPDATE accounts SET home_lan = 1", tx);
            tx.Commit();
        }
        AddColumnIfMissing(c, "documents", "generation", "INTEGER NOT NULL DEFAULT 1");
        // File a pezzi (1.4): i file già in attesa sono pronti.
        AddColumnIfMissing(c, "transfers", "state", "TEXT NOT NULL DEFAULT 'ready'");
        AddColumnIfMissing(c, "transfers", "part_size", "INTEGER NOT NULL DEFAULT 0");
        AddColumnIfMissing(c, "transfers", "sha256", "TEXT");
        AddColumnIfMissing(c, "transfers", "from_device", "INTEGER");
        AddColumnIfMissing(c, "transfers", "touched_utc", "INTEGER");
    }

    /// <summary>Aggiunge la colonna se manca; vero se l'ha aggiunta adesso.</summary>
    private static bool AddColumnIfMissing(SqliteConnection c, string table, string column, string definition,
        SqliteTransaction? tx = null)
    {
        using var check = c.CreateCommand();
        check.Transaction = tx;
        check.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}'";
        if (Convert.ToInt64(check.ExecuteScalar()) != 0)
            return false;
        Exec(c, $"ALTER TABLE {table} ADD COLUMN {column} {definition}", tx);
        return true;
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }

    private static void Exec(SqliteConnection c, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private long Now => _time.GetUtcNow().ToUnixTimeSeconds();

    public static bool ValidUsername(string? u) =>
        u is { Length: >= 3 and <= 64 } && u.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-' or '@');

    public static string HashToken(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Crea l'account; false se il nome esiste già.</summary>
    public bool CreateAccount(string username, string secret, int iterations)
    {
        var (hash, salt) = PasswordHasher.Hash(secret, iterations);
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO accounts(username, hash, salt, iterations, created_utc) VALUES($u,$h,$s,$i,$t)
            ON CONFLICT(username) DO NOTHING
            """;
        cmd.Parameters.AddWithValue("$u", username);
        cmd.Parameters.AddWithValue("$h", hash);
        cmd.Parameters.AddWithValue("$s", salt);
        cmd.Parameters.AddWithValue("$i", iterations);
        cmd.Parameters.AddWithValue("$t", Now);
        return cmd.ExecuteNonQuery() == 1;
    }

    public Account? FindAccount(string username)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id, username, hash, salt, iterations, disabled, must_change_password, generation, prev_hash, prev_salt, prev_iterations
            FROM accounts WHERE username = $u
            """;
        cmd.Parameters.AddWithValue("$u", username);
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new Account(r.GetInt64(0), r.GetString(1), (byte[])r["hash"], (byte[])r["salt"], r.GetInt32(4), r.GetInt64(5) != 0,
                r.GetInt64(6) != 0, r.GetInt64(7),
                r.IsDBNull(8) ? null : (byte[])r["prev_hash"], r.IsDBNull(9) ? null : (byte[])r["prev_salt"],
                r.IsDBNull(10) ? null : r.GetInt32(10))
            : null;
    }

    public List<(string Username, DateTimeOffset Created, bool Disabled, bool HasDocument)> ListAccounts()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT a.username, a.created_utc, a.disabled, EXISTS(SELECT 1 FROM documents d WHERE d.account_id = a.id)
            FROM accounts a ORDER BY a.username
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<(string, DateTimeOffset, bool, bool)>();
        while (r.Read())
            list.Add((r.GetString(0), DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(1)), r.GetInt64(2) != 0, r.GetInt64(3) != 0));
        return list;
    }

    /// <summary>Gli id degli account col permesso «rete di casa» (i loro PC raggiungono la LAN del server).</summary>
    public IReadOnlySet<long> HomeLanAccountIds()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id FROM accounts WHERE home_lan = 1";
        using var r = cmd.ExecuteReader();
        var ids = new HashSet<long>();
        while (r.Read())
            ids.Add(r.GetInt64(0));
        return ids;
    }

    /// <summary>I nomi degli account col permesso «rete di casa», in ordine.</summary>
    public IReadOnlyList<string> HomeLanUsers()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT username FROM accounts WHERE home_lan = 1 ORDER BY username";
        using var r = cmd.ExecuteReader();
        var users = new List<string>();
        while (r.Read())
            users.Add(r.GetString(0));
        return users;
    }

    /// <summary>Dà o toglie il permesso «rete di casa»; falso se l'account non c'è.</summary>
    public bool SetHomeLan(string username, bool on)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE accounts SET home_lan = $v WHERE username = $u";
        cmd.Parameters.AddWithValue("$v", on ? 1 : 0);
        cmd.Parameters.AddWithValue("$u", username);
        return cmd.ExecuteNonQuery() == 1;
    }

    /// <summary>Elimina l'account con token e documento.</summary>
    public bool DeleteAccount(string username)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM accounts WHERE username = $u";
        cmd.Parameters.AddWithValue("$u", username);
        return cmd.ExecuteNonQuery() == 1;
    }

    public (string Token, DateTimeOffset Expires) IssueToken(long accountId, TimeSpan lifetime, string? label)
    {
        var token = "rdpm_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var expires = _time.GetUtcNow() + lifetime;
        using var c = Open();
        Exec(c, $"DELETE FROM tokens WHERE expires_utc < {Now - 86400}");
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO tokens(account_id, token_hash, label, created_utc, expires_utc) VALUES($a,$h,$l,$c,$e)";
        cmd.Parameters.AddWithValue("$a", accountId);
        cmd.Parameters.AddWithValue("$h", HashToken(token));
        cmd.Parameters.AddWithValue("$l", (object?)label ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$c", Now);
        cmd.Parameters.AddWithValue("$e", expires.ToUnixTimeSeconds());
        cmd.ExecuteNonQuery();
        return (token, DateTimeOffset.FromUnixTimeSeconds(expires.ToUnixTimeSeconds()));
    }

    /// <summary>Token valido: non scaduto, non revocato, account non disattivato.</summary>
    public TokenInfo? ValidateToken(string token)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT t.id, t.account_id, a.username, t.expires_utc FROM tokens t JOIN accounts a ON a.id = t.account_id
            WHERE t.token_hash = $h AND t.revoked = 0 AND t.expires_utc > $now AND a.disabled = 0
            """;
        cmd.Parameters.AddWithValue("$h", HashToken(token));
        cmd.Parameters.AddWithValue("$now", Now);
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new TokenInfo(r.GetInt64(0), r.GetInt64(1), r.GetString(2), DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(3)))
            : null;
    }

    public void RevokeToken(long tokenId) => Run("UPDATE tokens SET revoked = 1 WHERE id = $x", tokenId);

    public int RevokeAllTokens(long accountId) => Run("UPDATE tokens SET revoked = 1 WHERE account_id = $x AND revoked = 0", accountId);

    /// <summary>
    /// Il segreto attuale passa in <c>prev_*</c>, salvo quando l'attuale è una password provvisoria (<c>must_change_password</c>):
    /// allora resta quello di prima della reimpostazione. La provvisoria la conoscono solo l'amministratore e il PC dove è stata
    /// scritta; il segreto salvato da tutti gli altri PC è quello vero, e deve continuare a rispondere <c>password_changed</c>
    /// (senza contare nei limiti) anche dopo la password scelta dall'utente o una seconda reimpostazione.
    /// </summary>
    private const string KeepPrevious = """
        prev_hash = CASE WHEN must_change_password = 1 AND prev_hash IS NOT NULL THEN prev_hash ELSE hash END,
          prev_salt = CASE WHEN must_change_password = 1 AND prev_hash IS NOT NULL THEN prev_salt ELSE salt END,
          prev_iterations = CASE WHEN must_change_password = 1 AND prev_hash IS NOT NULL THEN prev_iterations ELSE iterations END
        """;

    /// <summary>
    /// Cambio password dell'account in un'unica transazione: il segreto attuale passa in <c>prev_*</c> (non una provvisoria: vedi
    /// <see cref="KeepPrevious"/>), l'obbligo di cambiarla si toglie, la generazione sale di uno,
    /// i token tranne <paramref name="keepTokenId"/> si revocano. Non controlla né limiti né segreto attuale: lo fa chi chiama.
    /// Un documento della generazione attuale impone <paramref name="document"/> (cifrato con la password nuova) e la versione attesa.
    /// </summary>
    public PasswordChangeResult ChangePassword(long accountId, string newSecret, int iterations, byte[]? document, long? expectedVersion,
        long keepTokenId, out long generation, out long? documentVersion)
    {
        generation = 0;
        documentVersion = null;
        var (hash, salt) = PasswordHasher.Hash(newSecret, iterations);
        using var c = Open();
        using var tx = c.BeginTransaction(deferred: false);
        var current = ReadGeneration(c, tx, accountId);
        if (current is null)
            throw new InvalidOperationException("Account inesistente.");
        var newGeneration = current.Value + 1;

        long? oldVersion = null;
        long? docGeneration = null;
        using (var get = c.CreateCommand())
        {
            get.Transaction = tx;
            get.CommandText = "SELECT version, generation FROM documents WHERE account_id = $a";
            get.Parameters.AddWithValue("$a", accountId);
            using var r = get.ExecuteReader();
            if (r.Read())
            {
                oldVersion = r.GetInt64(0);
                docGeneration = r.GetInt64(1);
            }
        }
        var currentDoc = oldVersion is not null && docGeneration == current;
        if (currentDoc && document is null)
            return PasswordChangeResult.DocumentRequired;
        if (currentDoc && document is not null && expectedVersion != oldVersion)
            return PasswordChangeResult.Conflict;

        using (var upd = c.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = $"""
                UPDATE accounts SET {KeepPrevious},
                  hash = $h, salt = $s, iterations = $i, must_change_password = 0, generation = $g
                WHERE id = $a
                """;
            upd.Parameters.AddWithValue("$h", hash);
            upd.Parameters.AddWithValue("$s", salt);
            upd.Parameters.AddWithValue("$i", iterations);
            upd.Parameters.AddWithValue("$g", newGeneration);
            upd.Parameters.AddWithValue("$a", accountId);
            upd.ExecuteNonQuery();
        }
        using (var rev = c.CreateCommand())
        {
            rev.Transaction = tx;
            rev.CommandText = "UPDATE tokens SET revoked = 1 WHERE account_id = $a AND revoked = 0 AND id != $k";
            rev.Parameters.AddWithValue("$a", accountId);
            rev.Parameters.AddWithValue("$k", keepTokenId);
            rev.ExecuteNonQuery();
        }
        if (document is not null)
        {
            var version = (oldVersion ?? 0) + 1;
            using var put = c.CreateCommand();
            put.Transaction = tx;
            put.CommandText = """
                INSERT INTO documents(account_id, version, blob, updated_utc, generation) VALUES($a, $v, $b, $t, $g)
                ON CONFLICT(account_id) DO UPDATE SET version = $v, blob = $b, updated_utc = $t, generation = $g
                """;
            put.Parameters.AddWithValue("$a", accountId);
            put.Parameters.AddWithValue("$v", version);
            put.Parameters.AddWithValue("$b", document);
            put.Parameters.AddWithValue("$t", Now);
            put.Parameters.AddWithValue("$g", newGeneration);
            put.ExecuteNonQuery();
            documentVersion = version;
        }
        tx.Commit();
        generation = newGeneration;
        return PasswordChangeResult.Ok;
    }

    /// <summary>
    /// Reimpostazione della password (password provvisoria): stesso passaggio in <c>prev_*</c> (una seconda reimpostazione di fila
    /// tiene il segreto di prima della prima) e generazione + 1, ma l'account deve
    /// cambiarla, tutti i token si revocano e l'eventuale documento resta com'è con la versione + 1 (così i PC lo riscaricano).
    /// False se l'account non esiste.
    /// </summary>
    public bool ResetPassword(long accountId, string newSecret, int iterations, out long generation)
    {
        generation = 0;
        var (hash, salt) = PasswordHasher.Hash(newSecret, iterations);
        using var c = Open();
        using var tx = c.BeginTransaction(deferred: false);
        var current = ReadGeneration(c, tx, accountId);
        if (current is null)
            return false;
        var newGeneration = current.Value + 1;
        using (var upd = c.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = $"""
                UPDATE accounts SET {KeepPrevious},
                  hash = $h, salt = $s, iterations = $i, must_change_password = 1, generation = $g
                WHERE id = $a
                """;
            upd.Parameters.AddWithValue("$h", hash);
            upd.Parameters.AddWithValue("$s", salt);
            upd.Parameters.AddWithValue("$i", iterations);
            upd.Parameters.AddWithValue("$g", newGeneration);
            upd.Parameters.AddWithValue("$a", accountId);
            upd.ExecuteNonQuery();
        }
        Exec(tx, c, "UPDATE tokens SET revoked = 1 WHERE account_id = $a AND revoked = 0", accountId);
        Exec(tx, c, "UPDATE documents SET version = version + 1, updated_utc = $t WHERE account_id = $a", accountId, Now);
        tx.Commit();
        generation = newGeneration;
        return true;
    }

    private static long? ReadGeneration(SqliteConnection c, SqliteTransaction tx, long accountId)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT generation FROM accounts WHERE id = $a";
        cmd.Parameters.AddWithValue("$a", accountId);
        return cmd.ExecuteScalar() is long g ? g : null;
    }

    private static void Exec(SqliteTransaction tx, SqliteConnection c, string sql, long accountId, long? now = null)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$a", accountId);
        if (now is { } t)
            cmd.Parameters.AddWithValue("$t", t);
        cmd.ExecuteNonQuery();
    }

    private int Run(string sql, long arg)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$x", arg);
        return cmd.ExecuteNonQuery();
    }

    public DocumentInfo? GetDocument(long accountId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT version, blob, updated_utc, generation FROM documents WHERE account_id = $a";
        cmd.Parameters.AddWithValue("$a", accountId);
        using var r = cmd.ExecuteReader();
        return r.Read()
            ? new DocumentInfo(r.GetInt64(0), (byte[])r["blob"], DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(2)), r.GetInt64(3))
            : null;
    }

    /// <summary>
    /// Scrive il documento solo se la versione attuale è <paramref name="expectedVersion"/> (0 = non esiste ancora):
    /// un'unica istruzione SQL, quindi due scritture insieme non si sovrascrivono.
    /// </summary>
    public PutResult PutDocument(long accountId, long expectedVersion, byte[] blob, out long newVersion) =>
        PutDocument(accountId, expectedVersion, blob, out newVersion, out _);

    /// <param name="generation">Generazione con cui il documento è stato scritto (quella dell'account in quel momento).</param>
    public PutResult PutDocument(long accountId, long expectedVersion, byte[] blob, out long newVersion, out long generation)
    {
        newVersion = expectedVersion + 1;
        generation = 0;
        using var c = Open();
        using var cmd = c.CreateCommand();
        if (expectedVersion == 0)
            cmd.CommandText = """
                INSERT INTO documents(account_id, version, blob, updated_utc, generation)
                SELECT id, 1, $b, $t, generation FROM accounts WHERE id = $a
                ON CONFLICT(account_id) DO NOTHING
                RETURNING generation
                """;
        else
        {
            cmd.CommandText = """
                UPDATE documents SET version = $v + 1, blob = $b, updated_utc = $t,
                  generation = (SELECT generation FROM accounts WHERE id = $a)
                WHERE account_id = $a AND version = $v
                RETURNING generation
                """;
            cmd.Parameters.AddWithValue("$v", expectedVersion);
        }
        cmd.Parameters.AddWithValue("$a", accountId);
        cmd.Parameters.AddWithValue("$b", blob);
        cmd.Parameters.AddWithValue("$t", Now);
        if (cmd.ExecuteScalar() is not long written)
            return PutResult.Conflict;
        generation = written;
        return PutResult.Ok;
    }

    // ---------- VPN: dispositivi (peer WireGuard) ----------

    private static VpnDevice ReadDevice(SqliteDataReader r) =>
        new(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(5)),
            r.IsDBNull(6) ? null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(6)), r.GetInt64(7) != 0);

    private const string DeviceColumns = "id, account_id, name, public_key, address, created_utc, last_seen_utc, fixed_ip";

    /// <summary>Registra un contatto del PC col server (nuova registrazione o richiesta ripetuta).</summary>
    public void TouchDevice(long deviceId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE vpn_devices SET last_seen_utc = $t WHERE id = $i";
        cmd.Parameters.AddWithValue("$t", Now);
        cmd.Parameters.AddWithValue("$i", deviceId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Dispositivi con il nome dell'account proprietario, per la plancia.</summary>
    public List<(VpnDevice Device, string Owner)> ListDevicesWithOwner()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT d.id, d.account_id, d.name, d.public_key, d.address, d.created_utc, d.last_seen_utc, d.fixed_ip, a.username
            FROM vpn_devices d JOIN accounts a ON a.id = d.account_id ORDER BY d.id
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<(VpnDevice, string)>();
        while (r.Read())
            list.Add((ReadDevice(r), r.GetString(8)));
        return list;
    }

    /// <summary>
    /// Porta l'ultimo contatto dei PC all'ultimo handshake WireGuard, solo se è più recente di quello salvato (gli handshake si
    /// perdono quando il tunnel riparte, il database no). Restituisce quanti PC sono cambiati.
    /// </summary>
    public int SaveHandshakes(IReadOnlyDictionary<string, DateTimeOffset> handshakes)
    {
        if (handshakes.Count == 0)
            return 0;
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE vpn_devices SET last_seen_utc = $t WHERE public_key = $k AND (last_seen_utc IS NULL OR last_seen_utc < $t)";
        var key = cmd.Parameters.Add("$k", SqliteType.Text);
        var at = cmd.Parameters.Add("$t", SqliteType.Integer);
        int changed = 0;
        foreach (var (publicKey, when) in handshakes)
        {
            key.Value = publicKey;
            at.Value = when.ToUnixTimeSeconds();
            changed += cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return changed;
    }

    /// <summary>Un dispositivo con il nome dell'account proprietario; null se non esiste.</summary>
    public (VpnDevice Device, string Owner)? GetDeviceWithOwner(long deviceId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT d.id, d.account_id, d.name, d.public_key, d.address, d.created_utc, d.last_seen_utc, d.fixed_ip, a.username
            FROM vpn_devices d JOIN accounts a ON a.id = d.account_id WHERE d.id = $i
            """;
        cmd.Parameters.AddWithValue("$i", deviceId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? (ReadDevice(r), r.GetString(8)) : null;
    }

    public VpnDevice? GetDevice(long deviceId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {DeviceColumns} FROM vpn_devices WHERE id = $i";
        cmd.Parameters.AddWithValue("$i", deviceId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadDevice(r) : null;
    }

    public List<VpnDevice> ListDevices(long? accountId = null)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {DeviceColumns} FROM vpn_devices WHERE $a IS NULL OR account_id = $a ORDER BY id";
        cmd.Parameters.AddWithValue("$a", (object?)accountId ?? DBNull.Value);
        using var r = cmd.ExecuteReader();
        var list = new List<VpnDevice>();
        while (r.Read())
            list.Add(ReadDevice(r));
        return list;
    }

    public VpnDevice? FindDevice(long accountId, string name)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {DeviceColumns} FROM vpn_devices WHERE account_id = $a AND name = $n";
        cmd.Parameters.AddWithValue("$a", accountId);
        cmd.Parameters.AddWithValue("$n", name);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadDevice(r) : null;
    }

    public VpnDevice? FindDeviceByKey(string publicKey)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {DeviceColumns} FROM vpn_devices WHERE public_key = $k";
        cmd.Parameters.AddWithValue("$k", publicKey);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadDevice(r) : null;
    }

    public void InsertDevice(long accountId, string name, string publicKey, string address)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO vpn_devices(account_id, name, public_key, address, created_utc) VALUES($a,$n,$k,$ad,$t)";
        cmd.Parameters.AddWithValue("$a", accountId);
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$k", publicKey);
        cmd.Parameters.AddWithValue("$ad", address);
        cmd.Parameters.AddWithValue("$t", Now);
        cmd.ExecuteNonQuery();
    }

    public void ReplaceDeviceKey(long deviceId, string publicKey)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE vpn_devices SET public_key = $k WHERE id = $i";
        cmd.Parameters.AddWithValue("$k", publicKey);
        cmd.Parameters.AddWithValue("$i", deviceId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Cambia il nome del dispositivo e, nella stessa transazione, porta al nome nuovo i file in attesa destinati a lui
    /// (stesso account; il vecchio nome nell'account era solo suo). False se il dispositivo non esiste.
    /// Chi chiama controlla prima che il nome sia valido e libero nell'account.
    /// </summary>
    public bool RenameDevice(long deviceId, string newName)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        long accountId;
        string oldName;
        using (var get = c.CreateCommand())
        {
            get.Transaction = tx;
            get.CommandText = "SELECT account_id, name FROM vpn_devices WHERE id = $i";
            get.Parameters.AddWithValue("$i", deviceId);
            using var r = get.ExecuteReader();
            if (!r.Read())
                return false;
            accountId = r.GetInt64(0);
            oldName = r.GetString(1);
        }
        using (var dev = c.CreateCommand())
        {
            dev.Transaction = tx;
            dev.CommandText = "UPDATE vpn_devices SET name = $n WHERE id = $i";
            dev.Parameters.AddWithValue("$n", newName);
            dev.Parameters.AddWithValue("$i", deviceId);
            dev.ExecuteNonQuery();
        }
        using (var files = c.CreateCommand())
        {
            files.Transaction = tx;
            files.CommandText = "UPDATE transfers SET to_name = $n WHERE account_id = $a AND to_name = $o";
            files.Parameters.AddWithValue("$n", newName);
            files.Parameters.AddWithValue("$a", accountId);
            files.Parameters.AddWithValue("$o", oldName);
            files.ExecuteNonQuery();
        }
        tx.Commit();
        return true;
    }

    /// <summary>
    /// Passa il PC a un altro account: cambia solo <c>account_id</c> (stessa chiave, stesso indirizzo). Chi chiama controlla prima
    /// che il nome sia libero nell'account di arrivo; false se il PC non esiste o il nome è già preso.
    /// </summary>
    public bool MoveDevice(long deviceId, long toAccountId)
    {
        try
        {
            return Run2("UPDATE vpn_devices SET account_id = $y WHERE id = $x", deviceId, toAccountId) == 1;
        }
        catch (SqliteException e) when (e.SqliteErrorCode == 19)
        {
            return false;
        }
    }

    private int Run2(string sql, long x, long y)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$x", x);
        cmd.Parameters.AddWithValue("$y", y);
        return cmd.ExecuteNonQuery();
    }

    public bool DeleteDevice(long deviceId) => Run("DELETE FROM vpn_devices WHERE id = $x", deviceId) == 1;

    /// <summary>
    /// Modifica dalla plancia: account, nome, indirizzo e IP fisso in una transazione. Se il PC resta nello stesso account e
    /// cambia nome, i file in attesa destinati a lui passano al nome nuovo (come nella rinomina); se cambia account restano
    /// dove sono, nell'account di prima (non passano ad altri). Chi chiama controlla prima nome e indirizzo; false se il PC
    /// non esiste o se nome o indirizzo sono già presi (vincoli del database).
    /// </summary>
    public bool UpdateDevice(long deviceId, long accountId, string name, string address, bool fixedIp)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        long oldAccount;
        string oldName;
        using (var get = c.CreateCommand())
        {
            get.Transaction = tx;
            get.CommandText = "SELECT account_id, name FROM vpn_devices WHERE id = $i";
            get.Parameters.AddWithValue("$i", deviceId);
            using var r = get.ExecuteReader();
            if (!r.Read())
                return false;
            oldAccount = r.GetInt64(0);
            oldName = r.GetString(1);
        }
        try
        {
            using (var dev = c.CreateCommand())
            {
                dev.Transaction = tx;
                dev.CommandText = "UPDATE vpn_devices SET account_id = $a, name = $n, address = $ad, fixed_ip = $f WHERE id = $i";
                dev.Parameters.AddWithValue("$a", accountId);
                dev.Parameters.AddWithValue("$n", name);
                dev.Parameters.AddWithValue("$ad", address);
                dev.Parameters.AddWithValue("$f", fixedIp ? 1 : 0);
                dev.Parameters.AddWithValue("$i", deviceId);
                dev.ExecuteNonQuery();
            }
        }
        catch (SqliteException e) when (e.SqliteErrorCode == 19)
        {
            return false;
        }
        if (accountId == oldAccount && name != oldName)
        {
            using var files = c.CreateCommand();
            files.Transaction = tx;
            files.CommandText = "UPDATE transfers SET to_name = $n WHERE account_id = $a AND to_name = $o";
            files.Parameters.AddWithValue("$n", name);
            files.Parameters.AddWithValue("$a", accountId);
            files.Parameters.AddWithValue("$o", oldName);
            files.ExecuteNonQuery();
        }
        tx.Commit();
        return true;
    }

    // ---------- impostazioni cambiate dalla plancia (valgono più delle variabili d'ambiente) ----------

    public string? GetSetting(string name)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE name = $n";
        cmd.Parameters.AddWithValue("$n", name);
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>Salva un'impostazione; null la toglie (torna a valere la variabile d'ambiente).</summary>
    public void SetSetting(string name, string? value)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = value is null
            ? "DELETE FROM settings WHERE name = $n"
            : "INSERT INTO settings(name, value) VALUES($n, $v) ON CONFLICT(name) DO UPDATE SET value = excluded.value";
        cmd.Parameters.AddWithValue("$n", name);
        if (value is not null)
            cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    // ---------- VPN: file in transito fra i PC dello stesso account ----------

    private const string TransferColumns =
        "id, account_id, from_name, to_name, file_name, size, created_utc, state, part_size, sha256, from_device";

    private static TransferInfo ReadTransfer(SqliteDataReader r) =>
        new(r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5),
            DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(6)), r.GetString(7), r.GetInt64(8),
            r.IsDBNull(9) ? null : r.GetString(9), r.IsDBNull(10) ? null : r.GetInt64(10));

    public void InsertTransfer(TransferInfo t)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"INSERT INTO transfers({TransferColumns}, touched_utc) VALUES($i,$a,$f,$t,$n,$s,$c,$st,$p,$h,$d,$c)";
        cmd.Parameters.AddWithValue("$i", t.Id);
        cmd.Parameters.AddWithValue("$a", t.AccountId);
        cmd.Parameters.AddWithValue("$f", t.FromName);
        cmd.Parameters.AddWithValue("$t", t.ToName);
        cmd.Parameters.AddWithValue("$n", t.FileName);
        cmd.Parameters.AddWithValue("$s", t.Size);
        cmd.Parameters.AddWithValue("$c", t.CreatedUtc.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$st", t.State);
        cmd.Parameters.AddWithValue("$p", t.PartSize);
        cmd.Parameters.AddWithValue("$h", (object?)t.Sha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$d", (object?)t.FromDeviceId ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private List<TransferInfo> QueryTransfers(string where, params (string Name, object Value)[] args)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {TransferColumns} FROM transfers WHERE {where} ORDER BY created_utc, id";
        foreach (var (n, v) in args)
            cmd.Parameters.AddWithValue(n, v);
        using var r = cmd.ExecuteReader();
        var list = new List<TransferInfo>();
        while (r.Read())
            list.Add(ReadTransfer(r));
        return list;
    }

    /// <summary>File pronti per un PC (quelli in caricamento il destinatario non li vede).</summary>
    public List<TransferInfo> ListTransfersFor(long accountId, string toName) =>
        QueryTransfers("account_id = $a AND to_name = $t AND state = 'ready'", ("$a", accountId), ("$t", toName));

    /// <summary>File in attesa nell'account, compresi i caricamenti non finiti.</summary>
    public int CountTransfers(long accountId) =>
        QueryTransfers("account_id = $a", ("$a", accountId)).Count;

    /// <summary>Un file pronto per il PC <paramref name="toName"/>.</summary>
    public TransferInfo? FindTransfer(long accountId, string toName, string id) =>
        QueryTransfers("id = $i AND account_id = $a AND to_name = $t AND state = 'ready'",
            ("$i", id), ("$a", accountId), ("$t", toName)).FirstOrDefault();

    /// <summary>File e caricamenti non toccati da prima di <paramref name="cutoff"/> (un file pronto: da quando lo è).</summary>
    public List<TransferInfo> ListTransfersOlderThan(DateTimeOffset cutoff) =>
        QueryTransfers("COALESCE(touched_utc, created_utc) < $c", ("$c", cutoff.ToUnixTimeSeconds()));

    public bool DeleteTransfer(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM transfers WHERE id = $i"; // i pezzi se ne vanno con la riga (ON DELETE CASCADE)
        cmd.Parameters.AddWithValue("$i", id);
        return cmd.ExecuteNonQuery() == 1;
    }

    // ---------- caricamenti a pezzi ----------

    /// <summary>Un caricamento (in corso o già pronto) cominciato dal PC <paramref name="fromDevice"/>.</summary>
    public TransferInfo? FindUpload(long accountId, long fromDevice, string id) =>
        QueryTransfers("id = $i AND account_id = $a AND from_device = $d", ("$i", id), ("$a", accountId), ("$d", fromDevice))
            .FirstOrDefault();

    /// <summary>I caricamenti non finiti del PC <paramref name="fromDevice"/>.</summary>
    public List<TransferInfo> ListUploads(long accountId, long fromDevice) =>
        QueryTransfers("account_id = $a AND from_device = $d AND state = 'uploading'", ("$a", accountId), ("$d", fromDevice));

    /// <summary>I numeri dei pezzi arrivati, in ordine.</summary>
    public List<long> ReceivedParts(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT idx FROM transfer_parts WHERE transfer_id = $i ORDER BY idx";
        cmd.Parameters.AddWithValue("$i", id);
        using var r = cmd.ExecuteReader();
        var list = new List<long>();
        while (r.Read())
            list.Add(r.GetInt64(0));
        return list;
    }

    /// <summary>
    /// Segna il pezzo <paramref name="idx"/> come arrivato e il caricamento come toccato adesso. Falso se il caricamento non
    /// è più in corso (completato, annullato o scaduto nel frattempo): allora non si segna niente.
    /// </summary>
    public bool MarkPart(string id, long idx, DateTimeOffset now)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var touch = c.CreateCommand();
        touch.Transaction = tx;
        touch.CommandText = "UPDATE transfers SET touched_utc = $t WHERE id = $i AND state = 'uploading'";
        touch.Parameters.AddWithValue("$i", id);
        touch.Parameters.AddWithValue("$t", now.ToUnixTimeSeconds());
        if (touch.ExecuteNonQuery() != 1)
            return false;
        using var mark = c.CreateCommand();
        mark.Transaction = tx;
        mark.CommandText = "INSERT OR IGNORE INTO transfer_parts(transfer_id, idx) VALUES($i, $n)";
        mark.Parameters.AddWithValue("$i", id);
        mark.Parameters.AddWithValue("$n", idx);
        mark.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    /// <summary>
    /// Il caricamento diventa un file pronto, con la sua impronta; i giorni di conservazione contano da adesso. Falso se
    /// non era più in corso.
    /// </summary>
    public bool CompleteUpload(string id, string sha256, DateTimeOffset now)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var done = c.CreateCommand();
        done.Transaction = tx;
        done.CommandText = """
            UPDATE transfers SET state = 'ready', sha256 = $h, created_utc = $t, touched_utc = $t
            WHERE id = $i AND state = 'uploading'
            """;
        done.Parameters.AddWithValue("$i", id);
        done.Parameters.AddWithValue("$h", sha256);
        done.Parameters.AddWithValue("$t", now.ToUnixTimeSeconds());
        if (done.ExecuteNonQuery() != 1)
            return false;
        using var parts = c.CreateCommand();
        parts.Transaction = tx;
        parts.CommandText = "DELETE FROM transfer_parts WHERE transfer_id = $i";
        parts.Parameters.AddWithValue("$i", id);
        parts.ExecuteNonQuery();
        tx.Commit();
        return true;
    }

    /// <summary>
    /// Byte che i caricamenti non finiti devono ancora scrivere: lo spazio che hanno chiesto all'inizio e che il disco non
    /// mostra ancora come occupato.
    /// </summary>
    public long PendingUploadBytes()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE(SUM(MAX(0, t.size - t.part_size * (SELECT COUNT(*) FROM transfer_parts p WHERE p.transfer_id = t.id))), 0)
            FROM transfers t WHERE t.state = 'uploading'
            """;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
}
