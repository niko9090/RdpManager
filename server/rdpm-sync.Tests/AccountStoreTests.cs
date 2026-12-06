using Microsoft.Data.Sqlite;
using RdpmSync;

namespace RdpmSync.Tests;

/// <summary>Archivio: generazione dell'account, segreto precedente, documento della generazione.</summary>
public class AccountStoreTests : IDisposable
{
    private const int Iter = 1000;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rdpm-store-" + Guid.NewGuid().ToString("N"));
    private string Db => Path.Combine(_dir, "t.db");

    public AccountStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private Store NewStore(string user = "mario", string secret = "uno")
    {
        var s = new Store(Db, TimeProvider.System);
        Assert.True(s.CreateAccount(user, secret, Iter));
        return s;
    }

    [Fact]
    public void Un_database_vecchio_prende_le_colonne_nuove()
    {
        using (var c = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE accounts(
                  id INTEGER PRIMARY KEY AUTOINCREMENT,
                  username TEXT NOT NULL UNIQUE COLLATE NOCASE,
                  hash BLOB NOT NULL, salt BLOB NOT NULL, iterations INTEGER NOT NULL,
                  disabled INTEGER NOT NULL DEFAULT 0,
                  created_utc INTEGER NOT NULL);
                CREATE TABLE documents(
                  account_id INTEGER PRIMARY KEY REFERENCES accounts(id) ON DELETE CASCADE,
                  version INTEGER NOT NULL, blob BLOB NOT NULL, updated_utc INTEGER NOT NULL);
                INSERT INTO accounts(username, hash, salt, iterations, created_utc) VALUES('mario', x'01', x'02', 1000, 1);
                INSERT INTO documents(account_id, version, blob, updated_utc) VALUES(1, 3, x'0A', 1);
                """;
            cmd.ExecuteNonQuery();
        }
        var s = new Store(Db, TimeProvider.System);
        var a = s.FindAccount("mario")!;
        Assert.Equal(1, a.Generation);
        Assert.False(a.MustChangePassword);
        Assert.Null(a.PrevHash);
        Assert.Equal(1, s.GetDocument(a.Id)!.Generation);
    }

    [Fact]
    public void Il_cambio_password_sposta_il_segreto_e_alza_la_generazione()
    {
        var s = NewStore();
        var before = s.FindAccount("mario")!;
        var (keep, _) = s.IssueToken(before.Id, TimeSpan.FromHours(1), "a");
        var (other, _) = s.IssueToken(before.Id, TimeSpan.FromHours(1), "b");
        var keepId = s.ValidateToken(keep)!.TokenId;

        var r = s.ChangePassword(before.Id, "due", Iter, null, null, keepId, out var gen, out var docVer);

        Assert.Equal(PasswordChangeResult.Ok, r);
        Assert.Equal(2, gen);
        Assert.Null(docVer);
        var after = s.FindAccount("mario")!;
        Assert.Equal(2, after.Generation);
        Assert.False(after.MustChangePassword);
        Assert.Equal(before.Hash, after.PrevHash);
        Assert.Equal(before.Salt, after.PrevSalt);
        Assert.Equal(before.Iterations, after.PrevIterations);
        Assert.True(PasswordHasher.Verify("due", after.Hash, after.Salt, after.Iterations));
        Assert.NotNull(s.ValidateToken(keep));
        Assert.Null(s.ValidateToken(other));
    }

    [Fact]
    public void Senza_documento_nuovo_un_documento_della_generazione_attuale_lo_impedisce()
    {
        var s = NewStore();
        var id = s.FindAccount("mario")!.Id;
        Assert.Equal(PutResult.Ok, s.PutDocument(id, 0, [1, 2, 3], out _));

        Assert.Equal(PasswordChangeResult.DocumentRequired,
            s.ChangePassword(id, "due", Iter, null, null, 0, out _, out _));
        Assert.Equal(PasswordChangeResult.Conflict,
            s.ChangePassword(id, "due", Iter, [9], 5, 0, out _, out _));
        Assert.Equal(1, s.FindAccount("mario")!.Generation);

        var r = s.ChangePassword(id, "due", Iter, [9], 1, 0, out var gen, out var docVer);
        Assert.Equal(PasswordChangeResult.Ok, r);
        Assert.Equal(2, gen);
        Assert.Equal(2, docVer);
        var doc = s.GetDocument(id)!;
        Assert.Equal(2, doc.Version);
        Assert.Equal(new byte[] { 9 }, doc.Blob);
        Assert.Equal(2, doc.Generation);
    }

    [Fact]
    public void Un_documento_di_una_generazione_vecchia_non_serve()
    {
        var s = NewStore();
        var id = s.FindAccount("mario")!.Id;
        s.PutDocument(id, 0, [1, 2, 3], out _);
        Assert.True(s.ResetPassword(id, "provvisoria", Iter, out _));

        var r = s.ChangePassword(id, "nuova", Iter, null, null, 0, out var gen, out var docVer);

        Assert.Equal(PasswordChangeResult.Ok, r);
        Assert.Equal(3, gen);
        Assert.Null(docVer);
        var doc = s.GetDocument(id)!;
        Assert.Equal(new byte[] { 1, 2, 3 }, doc.Blob);
        Assert.Equal(1, doc.Generation);
    }

    [Fact]
    public void Un_documento_nuovo_sostituisce_quello_di_una_generazione_vecchia_senza_controllo_di_versione()
    {
        var s = NewStore();
        var id = s.FindAccount("mario")!.Id;
        s.PutDocument(id, 0, [1], out _);
        s.ResetPassword(id, "provvisoria", Iter, out _);

        var r = s.ChangePassword(id, "nuova", Iter, [7], 99, 0, out var gen, out var docVer);

        Assert.Equal(PasswordChangeResult.Ok, r);
        Assert.Equal(3, gen);
        Assert.Equal(3, docVer);
        Assert.Equal(3, s.GetDocument(id)!.Generation);
    }

    [Fact]
    public void Un_documento_nuovo_senza_documento_precedente_parte_dalla_versione_1()
    {
        var s = NewStore();
        var id = s.FindAccount("mario")!.Id;
        var r = s.ChangePassword(id, "due", Iter, [7], 0, 0, out var gen, out var docVer);
        Assert.Equal(PasswordChangeResult.Ok, r);
        Assert.Equal(1, docVer);
        Assert.Equal(gen, s.GetDocument(id)!.Generation);
    }

    [Fact]
    public void La_reimpostazione_alza_versione_e_generazione_e_revoca_tutto()
    {
        var s = NewStore();
        var before = s.FindAccount("mario")!;
        s.PutDocument(before.Id, 0, [1, 2, 3], out _);
        var (t1, _) = s.IssueToken(before.Id, TimeSpan.FromHours(1), "a");
        var (t2, _) = s.IssueToken(before.Id, TimeSpan.FromHours(1), "b");

        Assert.True(s.ResetPassword(before.Id, "provvisoria", Iter, out var gen));

        Assert.Equal(2, gen);
        var doc = s.GetDocument(before.Id)!;
        Assert.Equal(2, doc.Version);
        Assert.Equal(new byte[] { 1, 2, 3 }, doc.Blob);
        Assert.Equal(1, doc.Generation);
        var after = s.FindAccount("mario")!;
        Assert.True(after.MustChangePassword);
        Assert.Equal(2, after.Generation);
        Assert.Equal(before.Hash, after.PrevHash);
        Assert.True(PasswordHasher.Verify("provvisoria", after.Hash, after.Salt, after.Iterations));
        Assert.Null(s.ValidateToken(t1));
        Assert.Null(s.ValidateToken(t2));
    }

    [Fact]
    public void Uscendo_dalla_provvisoria_il_segreto_precedente_resta_quello_di_prima_della_reimpostazione()
    {
        var s = NewStore(); // segreto vero: «uno»
        var before = s.FindAccount("mario")!;
        Assert.True(s.ResetPassword(before.Id, "provvisoria", Iter, out _));

        var r = s.ChangePassword(before.Id, "due", Iter, null, null, 0, out var gen, out _);

        Assert.Equal(PasswordChangeResult.Ok, r);
        Assert.Equal(3, gen);
        var after = s.FindAccount("mario")!;
        Assert.False(after.MustChangePassword);
        Assert.True(PasswordHasher.Verify("due", after.Hash, after.Salt, after.Iterations));
        // Il segreto da riconoscere (password_changed) è quello salvato dagli altri PC, non la provvisoria.
        Assert.Equal(before.Hash, after.PrevHash);
        Assert.Equal(before.Salt, after.PrevSalt);
        Assert.Equal(before.Iterations, after.PrevIterations);
        Assert.True(PasswordHasher.Verify("uno", after.PrevHash!, after.PrevSalt!, after.PrevIterations!.Value));
    }

    [Fact]
    public void Due_reimpostazioni_di_fila_tengono_il_segreto_di_prima()
    {
        var s = NewStore();
        var before = s.FindAccount("mario")!;
        Assert.True(s.ResetPassword(before.Id, "provvisoria uno", Iter, out _));
        Assert.True(s.ResetPassword(before.Id, "provvisoria due", Iter, out var gen));

        Assert.Equal(3, gen);
        var reset = s.FindAccount("mario")!;
        Assert.True(reset.MustChangePassword);
        Assert.True(PasswordHasher.Verify("provvisoria due", reset.Hash, reset.Salt, reset.Iterations));
        Assert.Equal(before.Hash, reset.PrevHash);

        s.ChangePassword(before.Id, "due", Iter, null, null, 0, out _, out _);
        Assert.Equal(before.Hash, s.FindAccount("mario")!.PrevHash);
    }

    [Fact]
    public void Un_cambio_normale_dopo_la_provvisoria_sposta_di_nuovo_il_segreto_attuale()
    {
        var s = NewStore();
        var id = s.FindAccount("mario")!.Id;
        s.ResetPassword(id, "provvisoria", Iter, out _);
        s.ChangePassword(id, "due", Iter, null, null, 0, out _, out _);
        var chosen = s.FindAccount("mario")!;

        s.ChangePassword(id, "tre", Iter, null, null, 0, out var gen, out _);

        Assert.Equal(4, gen);
        var after = s.FindAccount("mario")!;
        Assert.Equal(chosen.Hash, after.PrevHash);
        Assert.True(PasswordHasher.Verify("due", after.PrevHash!, after.PrevSalt!, after.PrevIterations!.Value));
    }

    [Fact]
    public void La_reimpostazione_senza_documento_o_con_account_inesistente()
    {
        var s = NewStore();
        var id = s.FindAccount("mario")!.Id;
        Assert.True(s.ResetPassword(id, "x", Iter, out _));
        Assert.Null(s.GetDocument(id));
        Assert.False(s.ResetPassword(9999, "x", Iter, out _));
    }

    [Fact]
    public void PutDocument_scrive_la_generazione_attuale()
    {
        var s = NewStore();
        var id = s.FindAccount("mario")!.Id;
        s.ResetPassword(id, "x", Iter, out var gen);
        Assert.Equal(PutResult.Ok, s.PutDocument(id, 0, [1], out _));
        Assert.Equal(gen, s.GetDocument(id)!.Generation);
        Assert.Equal(PutResult.Ok, s.PutDocument(id, 1, [2], out _));
        Assert.Equal(gen, s.GetDocument(id)!.Generation);
    }

    [Fact]
    public void MoveDevice_cambia_solo_l_account()
    {
        var s = NewStore();
        Assert.True(s.CreateAccount("luisa", "tre", Iter));
        var from = s.FindAccount("mario")!.Id;
        var to = s.FindAccount("luisa")!.Id;
        s.InsertDevice(from, "pc-1", "chiave=", "10.8.0.2");
        var dev = s.FindDevice(from, "pc-1")!;

        Assert.True(s.MoveDevice(dev.Id, to));

        Assert.Null(s.FindDevice(from, "pc-1"));
        var moved = s.FindDevice(to, "pc-1")!;
        Assert.Equal(dev.Id, moved.Id);
        Assert.Equal("chiave=", moved.PublicKey);
        Assert.Equal("10.8.0.2", moved.Address);
        Assert.False(s.MoveDevice(9999, to));
    }
}
