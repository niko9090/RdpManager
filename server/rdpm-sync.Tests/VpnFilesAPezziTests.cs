using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using RdpmSync;

namespace RdpmSync.Tests;

/// <summary>File fra i PC a pezzi: caricamento con ripresa, complete, annullamento, scaricamento con Range e done.</summary>
public class VpnFilesAPezziTests
{
    private const string ServerKey = "c2VydmVyLXB1YmxpYy1rZXktMzItYnl0ZXMtLi4uLi4=";
    /// <summary>Pezzi piccoli nelle prove: 100 byte sono 7 pezzi (6 da 16 e l'ultimo da 4).</summary>
    private const int Part = 16;
    private const long Reserve = 1L << 30;

    internal sealed class Fixture : IAsyncDisposable
    {
        public TestServer S { get; }
        public HttpClient Http { get; }
        /// <summary>Byte liberi che il server legge sul disco dei file (finti).</summary>
        public long Free = 1L << 50;

        public Fixture(Action<SyncOptions>? configure = null, string? databasePath = null)
        {
            S = new TestServer(o =>
            {
                o.VpnServerPublicKey = ServerKey;
                o.VpnEndpoint = "vpn.example.com:51820";
                o.FilePartSize = Part;
                o.FreeSpaceProbe = _ => Free;
                if (databasePath is not null)
                    o.DatabasePath = databasePath;
                configure?.Invoke(o);
            }, wireGuard: new FakeWireGuard());
            Http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = S.Http.BaseAddress };
        }

        public async Task<string> UserAsync(string user, params string[] devices)
        {
            if (!(await S.CreateAccountAsync(user, "frase segreta lunga")).IsSuccessStatusCode)
                throw new InvalidOperationException("account non creato");
            var token = await S.LoginAsync(user, "frase segreta lunga");
            foreach (var d in devices)
            {
                var r = await Send(token, HttpMethod.Post, "/v1/vpn/devices", null,
                    JsonContent.Create(new { name = d, publicKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }));
                r.EnsureSuccessStatusCode();
            }
            return token;
        }

        public async Task<string> LoginAsync(string user) => await S.LoginAsync(user, "frase segreta lunga");

        public Task<HttpResponseMessage> Send(string token, HttpMethod m, string path, string? device, HttpContent? content = null,
            Action<HttpRequestMessage>? edit = null)
        {
            var req = new HttpRequestMessage(m, path) { Content = content };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (device is not null)
                req.Headers.Add("X-Device-Name", device);
            edit?.Invoke(req);
            return Http.SendAsync(req);
        }

        public Task<HttpResponseMessage> StartRaw(string token, string from, object body) =>
            Send(token, HttpMethod.Post, "/v1/vpn/files/uploads", from, JsonContent.Create(body));

        public async Task<string> Start(string token, string from, string to, string name, long size)
        {
            var r = await StartRaw(token, from, new { to, name, size });
            Assert.Equal(HttpStatusCode.Created, r.StatusCode);
            return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        }

        public Task<HttpResponseMessage> Put(string token, string from, string id, long n, byte[] data, string? sha = null) =>
            PutContent(token, from, id, n.ToString(), new ByteArrayContent(data), sha ?? Sha(data));

        public Task<HttpResponseMessage> PutContent(string token, string from, string id, string n, HttpContent content, string? sha) =>
            Send(token, HttpMethod.Put, $"/v1/vpn/files/uploads/{id}/parts/{n}", from, content, req =>
            {
                if (sha is not null)
                    req.Headers.Add("X-Part-Sha256", sha);
            });

        /// <summary>Manda tutti i pezzi del file, in parallelo.</summary>
        public async Task PutAll(string token, string from, string id, byte[] data, int partSize = Part)
        {
            var parts = (data.Length + partSize - 1) / partSize;
            var results = await Task.WhenAll(Enumerable.Range(0, parts).Select(n => Put(token, from, id, n, Slice(data, n, partSize))));
            Assert.All(results, r => Assert.Equal(HttpStatusCode.NoContent, r.StatusCode));
        }

        public Task<HttpResponseMessage> Complete(string token, string from, string id) =>
            Send(token, HttpMethod.Post, $"/v1/vpn/files/uploads/{id}/complete", from);

        public Task<HttpResponseMessage> Status(string token, string from, string id) =>
            Send(token, HttpMethod.Get, $"/v1/vpn/files/uploads/{id}", from);

        public async Task<long[]> Received(string token, string from, string id)
        {
            var r = await Status(token, from, id);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("received").EnumerateArray().Select(e => e.GetInt64()).ToArray();
        }

        /// <summary>Caricamento completo (pezzi in parallelo + complete): l'id del file pronto.</summary>
        public async Task<string> SendFile(string token, string from, string to, string name, byte[] data)
        {
            var id = await Start(token, from, to, name, data.Length);
            await PutAll(token, from, id, data);
            Assert.Equal(HttpStatusCode.Created, (await Complete(token, from, id)).StatusCode);
            return id;
        }

        public Task<HttpResponseMessage> Content(string token, string device, string id, string? range = null) =>
            Send(token, HttpMethod.Get, $"/v1/vpn/files/{id}/content", device, null, req =>
            {
                if (range is not null)
                    req.Headers.TryAddWithoutValidation("Range", range);
            });

        public async Task<JsonElement[]> Incoming(string token, string device)
        {
            var r = await Send(token, HttpMethod.Get, "/v1/vpn/files", device);
            r.EnsureSuccessStatusCode();
            return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("files").EnumerateArray().ToArray();
        }

        public async Task<JsonElement[]> Uploads(string token, string device)
        {
            var r = await Send(token, HttpMethod.Get, "/v1/vpn/files/uploads", device);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("uploads").EnumerateArray().ToArray();
        }

        public string TransferDir => Path.Combine(Path.GetDirectoryName(S.Options.DatabasePath)!, "transfers");

        public string[] FilesOnDisk() =>
            Directory.Exists(TransferDir) ? Directory.GetFiles(TransferDir).Select(p => Path.GetFileName(p)).Order().ToArray() : [];

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await S.DisposeAsync();
        }
    }

    internal static string Sha(byte[] d) => Convert.ToHexString(SHA256.HashData(d)).ToLowerInvariant();

    private static byte[] Slice(byte[] data, long n, int partSize = Part) =>
        data.Skip((int)(n * partSize)).Take(partSize).ToArray();

    private static async Task<string> Code(HttpResponseMessage r) => (await Error(r)).GetProperty("error").GetString()!;

    private static async Task<string> Message(HttpResponseMessage r) => (await Error(r)).GetProperty("message").GetString()!;

    private static async Task<JsonElement> Error(HttpResponseMessage r)
    {
        await r.Content.LoadIntoBufferAsync(); // si legge anche più volte
        return JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
    }

    // ---------- caricamento a pezzi ----------

    [Fact]
    public async Task Pezzi_fuori_ordine_e_in_parallelo_ricompongono_il_file()
    {
        await using var f = new Fixture();
        var token = await f.UserAsync("mario", "Casa", "Ufficio");
        var data = RandomNumberGenerator.GetBytes(100);

        var start = await f.StartRaw(token, "Casa", new { to = "Ufficio", name = "relazione finale.pdf", size = 100 });
        Assert.Equal(HttpStatusCode.Created, start.StatusCode);
        var body = await start.Content.ReadFromJsonAsync<JsonElement>();
        var id = body.GetProperty("id").GetString()!;
        Assert.Equal(Part, body.GetProperty("partSize").GetInt64());
        Assert.Equal(7, body.GetProperty("parts").GetInt64());
        Assert.Empty(await f.Incoming(token, "Ufficio")); // in caricamento: il destinatario non lo vede
        Assert.Equal([id + ".part"], f.FilesOnDisk());

        long[] order = [6, 2, 0, 5, 3, 1, 4];
        var puts = await Task.WhenAll(order.Select(n => f.Put(token, "Casa", id, n, Slice(data, n))));
        Assert.All(puts, r => Assert.Equal(HttpStatusCode.NoContent, r.StatusCode));
        Assert.Equal(new long[] { 0, 1, 2, 3, 4, 5, 6 }, await f.Received(token, "Casa", id));

        var done = await f.Complete(token, "Casa", id);
        Assert.Equal(HttpStatusCode.Created, done.StatusCode);
        var view = await done.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(id, view.GetProperty("id").GetString());
        Assert.Equal("Casa", view.GetProperty("from").GetString());
        Assert.Equal("Ufficio", view.GetProperty("to").GetString());
        Assert.Equal("relazione finale.pdf", view.GetProperty("name").GetString());
        Assert.Equal(100, view.GetProperty("size").GetInt64());
        Assert.Equal([id + ".bin"], f.FilesOnDisk());

        var item = Assert.Single(await f.Incoming(token, "Ufficio"));
        Assert.Equal(100, item.GetProperty("size").GetInt64());
        var content = await f.Content(token, "Ufficio", id);
        Assert.Equal(HttpStatusCode.OK, content.StatusCode);
        Assert.Equal(data, await content.Content.ReadAsByteArrayAsync());
        Assert.Equal("relazione%20finale.pdf", content.Headers.GetValues("X-File-Name").Single());
        Assert.Equal(Sha(data), content.Headers.GetValues("X-File-Sha256").Single());
        Assert.Contains("bytes", content.Headers.AcceptRanges);
        // scaricare non cancella: lo fa done
        Assert.Single(await f.Incoming(token, "Ufficio"));
    }

    [Fact]
    public async Task Molti_pezzi_insieme_non_si_pestano_i_piedi()
    {
        await using var f = new Fixture();
        var token = await f.UserAsync("mario", "Casa", "Ufficio");
        var data = RandomNumberGenerator.GetBytes(64 * Part - 5);

        var id = await f.Start(token, "Casa", "Ufficio", "molti.bin", data.Length);
        await f.PutAll(token, "Casa", id, data);

        Assert.Equal(Enumerable.Range(0, 64).Select(i => (long)i).ToArray(), await f.Received(token, "Casa", id));
        Assert.Equal(HttpStatusCode.Created, (await f.Complete(token, "Casa", id)).StatusCode);
        Assert.Equal(data, await (await f.Content(token, "Ufficio", id)).Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Un_pezzo_ripetuto_sovrascrive_e_conta_una_volta()
    {
        await using var f = new Fixture();
        var token = await f.UserAsync("mario", "Casa", "Ufficio");
        var data = RandomNumberGenerator.GetBytes(40);
        var id = await f.Start(token, "Casa", "Ufficio", "a.bin", data.Length);

        Assert.Equal(HttpStatusCode.NoContent, (await f.Put(token, "Casa", id, 1, RandomNumberGenerator.GetBytes(Part))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Put(token, "Casa", id, 1, Slice(data, 1))).StatusCode);
        Assert.Equal(new long[] { 1 }, await f.Received(token, "Casa", id));
        Assert.Equal(HttpStatusCode.NoContent, (await f.Put(token, "Casa", id, 0, Slice(data, 0))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Put(token, "Casa", id, 2, Slice(data, 2))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Put(token, "Casa", id, 2, Slice(data, 2))).StatusCode);
        Assert.Equal(new long[] { 0, 1, 2 }, await f.Received(token, "Casa", id));

        Assert.Equal(HttpStatusCode.Created, (await f.Complete(token, "Casa", id)).StatusCode);
        Assert.Equal(data, await (await f.Content(token, "Ufficio", id)).Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Pezzo_con_impronta_o_lunghezza_sbagliata_non_conta()
    {
        await using var f = new Fixture();
        var token = await f.UserAsync("mario", "Casa", "Ufficio");
        var data = RandomNumberGenerator.GetBytes(40); // pezzi da 16, 16 e 8
        var id = await f.Start(token, "Casa", "Ufficio", "a.bin", data.Length);

        // impronta che non corrisponde: 422, e il pezzo non conta
        var bad = await f.Put(token, "Casa", id, 0, Slice(data, 0), Sha(RandomNumberGenerator.GetBytes(Part)));
        Assert.Equal((HttpStatusCode)422, bad.StatusCode);
        Assert.Equal("part_corrupt", await Code(bad));
        Assert.Empty(await f.Received(token, "Casa", id));

        // un pezzo buono resta buono anche se dopo ne arriva uno rovinato al suo posto
        Assert.Equal(HttpStatusCode.NoContent, (await f.Put(token, "Casa", id, 0, Slice(data, 0))).StatusCode);
        var corrupt = RandomNumberGenerator.GetBytes(Part);
        Assert.Equal((HttpStatusCode)422, (await f.Put(token, "Casa", id, 0, corrupt, Sha(Slice(data, 0)))).StatusCode);
        Assert.Equal(new long[] { 0 }, await f.Received(token, "Casa", id));

        // lunghezza sbagliata: 400 part_size (con Content-Length e senza)
        foreach (var len in new[] { Part - 1, Part + 1, 0 })
        {
            var piece = RandomNumberGenerator.GetBytes(len);
            var r = await f.Put(token, "Casa", id, 1, piece);
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Equal("part_size", await Code(r));
        }
        var lastTooLong = await f.Put(token, "Casa", id, 2, RandomNumberGenerator.GetBytes(Part));
        Assert.Equal("part_size", await Code(lastTooLong));
        var tooLong = RandomNumberGenerator.GetBytes(Part + 1);
        var chunked = await f.PutContent(token, "Casa", id, "1", new ChunkedBytes(tooLong), Sha(tooLong));
        Assert.Equal(HttpStatusCode.BadRequest, chunked.StatusCode);
        Assert.Equal("part_size", await Code(chunked));
        Assert.Equal(new long[] { 0 }, await f.Received(token, "Casa", id));

        // senza impronta o con un'impronta che non è esadecimale
        foreach (var sha in new string?[] { null, "xyz", Sha(Slice(data, 1))[..10] })
        {
            var r = await f.PutContent(token, "Casa", id, "1", new ByteArrayContent(Slice(data, 1)), sha);
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Equal("part_sha_missing", await Code(r));
        }
        // numero del pezzo fuori dal file o non valido
        foreach (var n in new[] { "3", "-1", "abc", "99999999999999999999" })
        {
            var r = await f.PutContent(token, "Casa", id, n, new ByteArrayContent(Slice(data, 1)), Sha(Slice(data, 1)));
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Equal("invalid_part", await Code(r));
        }

        // il pezzo giusto senza Content-Length passa
        Assert.Equal(HttpStatusCode.NoContent,
            (await f.PutContent(token, "Casa", id, "1", new ChunkedBytes(Slice(data, 1)), Sha(Slice(data, 1)))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Put(token, "Casa", id, 2, Slice(data, 2))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await f.Complete(token, "Casa", id)).StatusCode);
        Assert.Equal(data, await (await f.Content(token, "Ufficio", id)).Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Complete_con_pezzi_mancanti_dice_quali_mancano()
    {
        await using var f = new Fixture();
        var token = await f.UserAsync("mario", "Casa", "Ufficio");
        var data = RandomNumberGenerator.GetBytes(100);
        var id = await f.Start(token, "Casa", "Ufficio", "a.bin", data.Length);
        foreach (var n in new long[] { 0, 3, 6 })
            Assert.Equal(HttpStatusCode.NoContent, (await f.Put(token, "Casa", id, n, Slice(data, n))).StatusCode);

        var r = await f.Complete(token, "Casa", id);

        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        var body = await r.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("parts_missing", body.GetProperty("error").GetString());
        Assert.Equal([1, 2, 4, 5], body.GetProperty("missing").EnumerateArray().Select(e => e.GetInt64()).ToArray());
        Assert.Empty(await f.Incoming(token, "Ufficio"));
        Assert.Equal([id + ".part"], f.FilesOnDisk());

        // si riprende: si mandano solo i mancanti
        foreach (var n in new long[] { 1, 2, 4, 5 })
            Assert.Equal(HttpStatusCode.NoContent, (await f.Put(token, "Casa", id, n, Slice(data, n))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await f.Complete(token, "Casa", id)).StatusCode);
        // un complete ripetuto (la risposta di prima si era persa) dà la stessa risposta
        var again = await f.Complete(token, "Casa", id);
        Assert.Equal(HttpStatusCode.Created, again.StatusCode);
        Assert.Equal(id, (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString());
        Assert.Single(await f.Incoming(token, "Ufficio"));
        // dopo complete lo stato dice «pronto» con tutti i pezzi, e i pezzi nuovi non entrano più
        var status = await (await f.Status(token, "Casa", id)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ready", status.GetProperty("state").GetString());
        Assert.Equal(7, status.GetProperty("received").GetArrayLength());
        var late = await f.Put(token, "Casa", id, 0, Slice(data, 0));
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Equal("upload_closed", await Code(late));
    }

    [Fact]
    public async Task Il_file_vuoto_ha_zero_pezzi_e_si_completa_subito()
    {
        await using var f = new Fixture();
        var token = await f.UserAsync("mario", "Casa", "Ufficio");

        var start = await f.StartRaw(token, "Casa", new { to = "Ufficio", name = "vuoto.txt", size = 0 });
        Assert.Equal(HttpStatusCode.Created, start.StatusCode);
        var body = await start.Content.ReadFromJsonAsync<JsonElement>();
        var id = body.GetProperty("id").GetString()!;
        Assert.Equal(0, body.GetProperty("parts").GetInt64());
        Assert.Empty(await f.Received(token, "Casa", id));
        var none = await f.Put(token, "Casa", id, 0, []);
        Assert.Equal("invalid_part", await Code(none));

        Assert.Equal(HttpStatusCode.Created, (await f.Complete(token, "Casa", id)).StatusCode);

        Assert.Equal(0, Assert.Single(await f.Incoming(token, "Ufficio")).GetProperty("size").GetInt64());
        var content = await f.Content(token, "Ufficio", id);
        Assert.Equal(HttpStatusCode.OK, content.StatusCode);
        Assert.Empty(await content.Content.ReadAsByteArrayAsync());
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", content.Headers.GetValues("X-File-Sha256").Single());
        Assert.Equal(HttpStatusCode.NoContent, (await f.Send(token, HttpMethod.Post, $"/v1/vpn/files/{id}/done", "Ufficio")).StatusCode);
        Assert.Empty(f.FilesOnDisk());
    }

    [Fact]
    public async Task Il_caricamento_appartiene_al_pc_che_lo_ha_cominciato()
    {
        await using var f = new Fixture();
        var mario = await f.UserAsync("mario", "Casa", "Ufficio", "Altro");
        var luisa = await f.UserAsync("luisa", "Casa");
        var data = RandomNumberGenerator.GetBytes(20);
        var id = await f.Start(mario, "Casa", "Ufficio", "a.bin", data.Length);

        foreach (var (token, device) in new[] { (mario, "Altro"), (mario, "Ufficio"), (luisa, "Casa") })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await f.Put(token, device, id, 0, Slice(data, 0))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await f.Status(token, device, id)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await f.Complete(token, device, id)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await f.Send(token, HttpMethod.Delete, $"/v1/vpn/files/uploads/{id}", device)).StatusCode);
            Assert.Empty(await f.Uploads(token, device));
        }
        // il destinatario non vede, non scarica e non tocca un file ancora in caricamento
        foreach (var action in new[] { "done", "reject", "accept" })
            Assert.Equal(HttpStatusCode.NotFound, (await f.Send(mario, HttpMethod.Post, $"/v1/vpn/files/{id}/{action}", "Ufficio")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Content(mario, "Ufficio", id)).StatusCode);

        var mine = Assert.Single(await f.Uploads(mario, "Casa"));
        Assert.Equal(id, mine.GetProperty("id").GetString());
        Assert.Equal("Ufficio", mine.GetProperty("to").GetString());
        Assert.Equal("a.bin", mine.GetProperty("name").GetString());
        Assert.Equal(20, mine.GetProperty("size").GetInt64());
        Assert.Equal(Part, mine.GetProperty("partSize").GetInt64());
        Assert.Equal("uploading", mine.GetProperty("state").GetString());
        Assert.Equal(0, mine.GetProperty("received").GetArrayLength());
        Assert.Equal(HttpStatusCode.NoContent, (await f.Put(mario, "Casa", id, 1, Slice(data, 1))).StatusCode);
        Assert.Equal(new long[] { 1 }, (await f.Uploads(mario, "Casa"))[0].GetProperty("received").EnumerateArray().Select(e => e.GetInt64()).ToArray());
        // un id con percorso non arriva al disco
        Assert.Equal(HttpStatusCode.NotFound, (await f.Status(mario, "Casa", "..%2F..%2Fdb.sqlite")).StatusCode);
    }

    [Fact]
    public async Task L_inizio_controlla_destinatario_nome_grandezza_e_file_in_attesa()
    {
        await using var f = new Fixture(o => o.MaxPendingFiles = 2);
        var token = await f.UserAsync("mario", "Casa", "Ufficio");

        async Task Expect(object body, HttpStatusCode status, string code, string? device = "Casa")
        {
            var r = device is null
                ? await f.Send(token, HttpMethod.Post, "/v1/vpn/files/uploads", null, JsonContent.Create(body))
                : await f.StartRaw(token, device, body);
            Assert.Equal(status, r.StatusCode);
            Assert.Equal(code, await Code(r));
        }

        await Expect(new { to = "Ufficio", name = "../x.txt", size = 1 }, HttpStatusCode.BadRequest, "invalid_file_name");
        await Expect(new { to = "Ufficio", name = "x.txt" }, HttpStatusCode.BadRequest, "invalid_size");
        await Expect(new { to = "Ufficio", name = "x.txt", size = -1 }, HttpStatusCode.BadRequest, "invalid_size");
        await Expect(new { to = "casa", name = "x.txt", size = 1 }, HttpStatusCode.BadRequest, "same_device");
        await Expect(new { to = "Nessuno", name = "x.txt", size = 1 }, HttpStatusCode.NotFound, "recipient_not_found");
        await Expect(new { to = "Ufficio", name = "x.txt", size = 1 }, HttpStatusCode.BadRequest, "device_unknown", device: null);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await f.Http.PostAsync("/v1/vpn/files/uploads", JsonContent.Create(new { to = "Ufficio", name = "x", size = 1 }))).StatusCode);
        Assert.Empty(f.FilesOnDisk());

        // i caricamenti non finiti contano fra i file in attesa, anche per la rotta vecchia
        await f.Start(token, "Casa", "Ufficio", "1.bin", 10);
        await f.Start(token, "Casa", "Ufficio", "2.bin", 10);
        await Expect(new { to = "Ufficio", name = "3.bin", size = 10 }, HttpStatusCode.TooManyRequests, "too_many_files");
        var old = await f.Send(token, HttpMethod.Post, "/v1/vpn/files?to=Ufficio&name=4.bin", "Casa", new ByteArrayContent([1]));
        Assert.Equal(HttpStatusCode.TooManyRequests, old.StatusCode);
    }

    [Fact]
    public async Task Annullare_cancella_il_file_parziale_e_la_riga()
    {
        await using var f = new Fixture();
        var token = await f.UserAsync("mario", "Casa", "Ufficio");
        var data = RandomNumberGenerator.GetBytes(40);
        var id = await f.Start(token, "Casa", "Ufficio", "a.bin", data.Length);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Put(token, "Casa", id, 0, Slice(data, 0))).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await f.Send(token, HttpMethod.Delete, $"/v1/vpn/files/uploads/{id}", "Casa")).StatusCode);

        Assert.Empty(f.FilesOnDisk());
        Assert.Empty(await f.Uploads(token, "Casa"));
        Assert.Equal(HttpStatusCode.NotFound, (await f.Status(token, "Casa", id)).StatusCode);
        var put = await f.Put(token, "Casa", id, 1, Slice(data, 1));
        Assert.Equal(HttpStatusCode.NotFound, put.StatusCode);
        Assert.Equal("upload_not_found", await Code(put));
        Assert.Equal(HttpStatusCode.NotFound, (await f.Send(token, HttpMethod.Delete, $"/v1/vpn/files/uploads/{id}", "Casa")).StatusCode);

        // un file già pronto non si annulla più: lo toglie il destinatario
        var ready = await f.SendFile(token, "Casa", "Ufficio", "b.bin", data);
        var del = await f.Send(token, HttpMethod.Delete, $"/v1/vpn/files/uploads/{ready}", "Casa");
        Assert.Equal(HttpStatusCode.Conflict, del.StatusCode);
        Assert.Equal("upload_closed", await Code(del));
        Assert.Single(await f.Incoming(token, "Ufficio"));
    }

    [Fact]
    public async Task Nel_registro_una_riga_all_inizio_e_una_alla_fine_mai_una_per_pezzo()
    {
        await using var f = new Fixture();
        var token = await f.UserAsync("mario", "Casa", "Ufficio");
        var data = RandomNumberGenerator.GetBytes(100);
        int Lines() => f.S.Logs.Count(l => l.StartsWith("File:"));

        var id = await f.Start(token, "Casa", "Ufficio", "a.bin", data.Length);
        Assert.Equal(1, Lines());
        await f.PutAll(token, "Casa", id, data);
        Assert.Equal(1, Lines());
        await f.Complete(token, "Casa", id);
        Assert.Equal(2, Lines());

        var other = await f.Start(token, "Casa", "Ufficio", "b.bin", data.Length);
        await f.Put(token, "Casa", other, 0, Slice(data, 0));
        await f.Send(token, HttpMethod.Delete, $"/v1/vpn/files/uploads/{other}", "Casa");
        Assert.Equal(4, Lines());
        Assert.Contains(f.S.Logs, l => l.StartsWith("File:") && l.Contains("annullato"));
    }

    // ---------- pezzi in ritardo ----------

    [Fact]
    public async Task Un_pezzo_in_ritardo_dopo_complete_non_cambia_il_file_pronto()
    {
        await using var f = new Fixture();
        var token = await f.UserAsync("mario", "Casa", "Ufficio");
        var data = RandomNumberGenerator.GetBytes(3 * Part);
        var id = await f.Start(token, "Casa", "Ufficio", "a.bin", data.Length);
        await f.PutAll(token, "Casa", id, data);

        // una ripetizione del pezzo 1 con byte diversi, il cui corpo arriva solo dopo complete
        var other = RandomNumberGenerator.GetBytes(Part);
        var held = new HeldContent(other);
        var late = f.PutContent(token, "Casa", id, "1", held, Sha(other));
        await held.FirstBytesSent.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);

        Assert.Equal(HttpStatusCode.Created, (await f.Complete(token, "Casa", id)).StatusCode);
        held.Release();
        var r = await late.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Equal("upload_closed", await Code(r));
        var content = await f.Content(token, "Ufficio", id);
        Assert.Equal(data, await content.Content.ReadAsByteArrayAsync());
        Assert.Equal(Sha(data), content.Headers.GetValues("X-File-Sha256").Single());
    }

    [Fact]
    public async Task Un_pezzo_in_ritardo_dopo_l_annullamento_non_lascia_niente()
    {
        await using var f = new Fixture();
        var token = await f.UserAsync("mario", "Casa", "Ufficio");
        var data = RandomNumberGenerator.GetBytes(3 * Part);
        var id = await f.Start(token, "Casa", "Ufficio", "a.bin", data.Length);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Put(token, "Casa", id, 0, Slice(data, 0))).StatusCode);

        var held = new HeldContent(Slice(data, 1));
        var late = f.PutContent(token, "Casa", id, "1", held, Sha(Slice(data, 1)));
        await held.FirstBytesSent.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);

        Assert.Equal(HttpStatusCode.NoContent, (await f.Send(token, HttpMethod.Delete, $"/v1/vpn/files/uploads/{id}", "Casa")).StatusCode);
        held.Release();
        var r = await late.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        Assert.Empty(f.FilesOnDisk());
        Assert.Empty(await f.Uploads(token, "Casa"));
    }

    [Fact]
    public async Task Un_pezzo_interrotto_dalla_pausa_non_conta_e_non_e_un_errore()
    {
        await using var f = new Fixture();
        var token = await f.UserAsync("mario", "Casa", "Ufficio");
        var data = RandomNumberGenerator.GetBytes(3 * Part);
        var id = await f.Start(token, "Casa", "Ufficio", "a.bin", data.Length);

        var held = new HeldContent(Slice(data, 1));
        using var pause = new CancellationTokenSource();
        var req = new HttpRequestMessage(HttpMethod.Put, $"/v1/vpn/files/uploads/{id}/parts/1") { Content = held };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("X-Device-Name", "Casa");
        req.Headers.Add("X-Part-Sha256", Sha(Slice(data, 1)));
        var sending = f.Http.SendAsync(req, pause.Token);
        await held.FirstBytesSent.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);
        pause.Cancel(); // la pausa interrompe i pezzi in viaggio
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(TimeSpan.FromSeconds(10)));

        await Task.Delay(500); // il server se ne accorge leggendo il corpo
        Assert.Empty(await f.Received(token, "Casa", id));
        Assert.DoesNotContain(f.S.Logs, l => l.Contains("unhandled", StringComparison.OrdinalIgnoreCase));
        // alla ripresa il pezzo si rimanda
        Assert.Equal(HttpStatusCode.NoContent, (await f.Put(token, "Casa", id, 1, Slice(data, 1))).StatusCode);
        Assert.Equal(new long[] { 1 }, await f.Received(token, "Casa", id));
    }

    [Fact]
    public async Task Chi_chiude_aspetta_i_pezzi_in_scrittura_e_intanto_non_ne_entrano_altri()
    {
        var guard = new UploadGuard();
        var writing = guard.TryWrite("a");
        Assert.NotNull(writing);

        var closing = guard.CloseAsync("a");
        await Task.Delay(50);
        Assert.False(closing.IsCompleted);           // aspetta il pezzo in scrittura
        Assert.Null(guard.TryWrite("a"));            // e intanto non ne entrano altri
        using (var other = guard.TryWrite("b"))      // gli altri caricamenti vanno avanti
            Assert.NotNull(other);

        writing!.Dispose();
        var closed = await closing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(guard.TryWrite("a"));

        // un secondo che chiude aspetta il primo
        var second = guard.CloseAsync("a");
        await Task.Delay(50);
        Assert.False(second.IsCompleted);
        closed.Dispose();
        (await second.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();

        using (var again = guard.TryWrite("a"))
            Assert.NotNull(again);
        Assert.False(guard.IsBusy("a"));
        Assert.False(guard.IsBusy("b"));
    }

    // ---------- spazio sul disco ----------

    [Fact]
    public async Task Senza_spazio_sul_disco_il_server_risponde_507()
    {
        await using var f = new Fixture();
        f.Free = Reserve + 100; // si lascia sempre 1 GB libero: ci stanno 100 byte
        var token = await f.UserAsync("mario", "Casa", "Ufficio");

        var full = await f.StartRaw(token, "Casa", new { to = "Ufficio", name = "a.bin", size = 101 });
        Assert.Equal((HttpStatusCode)507, full.StatusCode);
        Assert.Equal("server_full", await Code(full));
        Assert.Equal("Sul server ci sono 100 byte liberi: il file ne occupa 101 byte.", await Message(full));

        var id = await f.Start(token, "Casa", "Ufficio", "a.bin", 100);
        // i 100 byte promessi al caricamento non finito sono già impegnati
        var next = await f.StartRaw(token, "Casa", new { to = "Ufficio", name = "b.bin", size = 1 });
        Assert.Equal((HttpStatusCode)507, next.StatusCode);
        Assert.Equal("Sul server ci sono 0 byte liberi: il file ne occupa 1 byte.", await Message(next));
        var old = await f.Send(token, HttpMethod.Post, "/v1/vpn/files?to=Ufficio&name=c.bin", "Casa", new ByteArrayContent([1, 2]));
        Assert.Equal((HttpStatusCode)507, old.StatusCode);
        Assert.Equal("server_full", await Code(old));
        Assert.Equal([id + ".part"], f.FilesOnDisk());

        // man mano che i pezzi arrivano, lo spazio letto dal disco li conta già: non si contano due volte
        await f.PutAll(token, "Casa", id, RandomNumberGenerator.GetBytes(100));
        Assert.Equal(HttpStatusCode.Created, (await f.StartRaw(token, "Casa", new { to = "Ufficio", name = "b.bin", size = 100 })).StatusCode);

        f.Free = 3L << 30;
        var big = await f.StartRaw(token, "Casa", new { to = "Ufficio", name = "grande.iso", size = (5L << 30) + (1L << 29) });
        Assert.Equal("Sul server ci sono 2,0 GB liberi: il file ne occupa 5,5 GB.", await Message(big));
    }

    [Fact]
    public async Task La_rotta_vecchia_si_ferma_se_il_disco_si_riempie_durante_l_invio()
    {
        await using var f = new Fixture();
        var token = await f.UserAsync("mario", "Casa", "Ufficio");
        var reads = 0;
        // la prima lettura (prima dell'invio) trova spazio, quelle durante l'invio no
        f.S.Options.FreeSpaceProbe = _ => Interlocked.Increment(ref reads) == 1 ? 1L << 40 : Reserve - 1;

        var r = await f.Send(token, HttpMethod.Post, "/v1/vpn/files?to=Ufficio&name=a.bin", "Casa", new ChunkedBytes(new byte[200]));

        Assert.Equal((HttpStatusCode)507, r.StatusCode);
        Assert.Equal("server_full", await Code(r));
        Assert.Empty(f.FilesOnDisk());
        Assert.Empty(await f.Incoming(token, "Ufficio"));
    }

    [Fact]
    public void Lo_spazio_libero_vero_si_legge_dal_disco()
    {
        Assert.True(VpnEndpoints.DiskFreeBytes(Path.GetTempPath()) > 0);
    }

    // ---------- scaricamento ----------

    [Fact]
    public async Task Range_scarica_una_parte_con_206_e_Content_Range()
    {
        await using var f = new Fixture();
        var token = await f.UserAsync("mario", "Casa", "Ufficio");
        var data = RandomNumberGenerator.GetBytes(100);
        var id = await f.SendFile(token, "Casa", "Ufficio", "a.bin", data);

        async Task Expect(string range, long from, long to)
        {
            var r = await f.Content(token, "Ufficio", id, range);
            Assert.Equal(HttpStatusCode.PartialContent, r.StatusCode);
            Assert.Equal($"bytes {from}-{to}/100", r.Content.Headers.ContentRange!.ToString());
            Assert.Equal(data[(int)from..(int)(to + 1)], await r.Content.ReadAsByteArrayAsync());
            Assert.Equal(Sha(data), r.Headers.GetValues("X-File-Sha256").Single());
        }

        await Expect("bytes=10-19", 10, 19);
        await Expect("bytes=90-", 90, 99);
        await Expect("bytes=-5", 95, 99);
        await Expect("bytes=95-150", 95, 99);

        var outside = await f.Content(token, "Ufficio", id, "bytes=100-200");
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, outside.StatusCode);
        Assert.Equal("bytes */100", outside.Content.Headers.ContentRange!.ToString());

        // quattro pezzi in parallelo ricompongono il file
        var pieces = await Task.WhenAll(Enumerable.Range(0, 4).Select(async i =>
        {
            var r = await f.Content(token, "Ufficio", id, $"bytes={i * 25}-{i * 25 + 24}");
            Assert.Equal(HttpStatusCode.PartialContent, r.StatusCode);
            return await r.Content.ReadAsByteArrayAsync();
        }));
        Assert.Equal(data, pieces.SelectMany(p => p).ToArray());
        Assert.Single(await f.Incoming(token, "Ufficio")); // scaricare non cancella
    }

    [Fact]
    public async Task Done_e_reject_cancellano_file_e_riga()
    {
        await using var f = new Fixture();
        var token = await f.UserAsync("mario", "Casa", "Ufficio");
        var a = await f.SendFile(token, "Casa", "Ufficio", "a.bin", RandomNumberGenerator.GetBytes(30));
        var b = await f.SendFile(token, "Casa", "Ufficio", "b.bin", RandomNumberGenerator.GetBytes(30));

        // solo il destinatario conferma
        Assert.Equal(HttpStatusCode.NotFound, (await f.Send(token, HttpMethod.Post, $"/v1/vpn/files/{a}/done", "Casa")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Send(token, HttpMethod.Post, $"/v1/vpn/files/{a}/done", "Ufficio")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Content(token, "Ufficio", a)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Send(token, HttpMethod.Post, $"/v1/vpn/files/{a}/done", "Ufficio")).StatusCode);
        Assert.Equal([b + ".bin"], f.FilesOnDisk());
        Assert.Equal(b, Assert.Single(await f.Incoming(token, "Ufficio")).GetProperty("id").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await f.Send(token, HttpMethod.Post, $"/v1/vpn/files/{b}/reject", "Ufficio")).StatusCode);
        Assert.Empty(await f.Incoming(token, "Ufficio"));
        Assert.Empty(f.FilesOnDisk());
        Assert.Contains(f.S.Logs, l => l.StartsWith("File:") && l.Contains("ricevuto"));
    }

    [Fact]
    public async Task Le_app_vecchie_e_quelle_nuove_si_capiscono()
    {
        await using var f = new Fixture();
        var token = await f.UserAsync("mario", "Casa", "Ufficio");
        var data = RandomNumberGenerator.GetBytes(50);

        // mandato a pezzi, ritirato con la rotta vecchia (scarica e cancella)
        var chunked = await f.SendFile(token, "Casa", "Ufficio", "nuovo.bin", data);
        var acc = await f.Send(token, HttpMethod.Post, $"/v1/vpn/files/{chunked}/accept", "Ufficio");
        Assert.Equal(HttpStatusCode.OK, acc.StatusCode);
        Assert.Equal(data, await acc.Content.ReadAsByteArrayAsync());
        // il server cancella dopo aver mandato l'ultimo byte: può finire un attimo dopo che il corpo è arrivato
        await VpnScadenzaTests.WaitFor(() => f.FilesOnDisk().Length == 0);

        // mandato con la rotta vecchia, scaricato con Range e con l'impronta
        var up = await f.Send(token, HttpMethod.Post, "/v1/vpn/files?to=Ufficio&name=vecchio.bin", "Casa", new ByteArrayContent(data));
        Assert.Equal(HttpStatusCode.Created, up.StatusCode);
        var old = (await up.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var part = await f.Content(token, "Ufficio", old, "bytes=0-9");
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(data[..10], await part.Content.ReadAsByteArrayAsync());
        Assert.Equal(Sha(data), part.Headers.GetValues("X-File-Sha256").Single());
    }

    // ---------- scadenza, riavvio, limiti ----------

    [Fact]
    public async Task Un_caricamento_fermo_da_troppi_giorni_si_cancella()
    {
        await using var f = new Fixture();
        var token = await f.UserAsync("mario", "Casa", "Ufficio");
        var data = RandomNumberGenerator.GetBytes(40);
        var stale = await f.Start(token, "Casa", "Ufficio", "fermo.bin", data.Length);
        var slow = await f.Start(token, "Casa", "Ufficio", "lento.bin", data.Length);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Put(token, "Casa", stale, 0, Slice(data, 0))).StatusCode);

        f.S.Time.Advance(TimeSpan.FromDays(5));
        Assert.Equal(HttpStatusCode.NoContent, (await f.Put(token, "Casa", slow, 0, Slice(data, 0))).StatusCode); // tocca «lento»
        f.S.Time.Advance(TimeSpan.FromDays(2.5)); // «fermo» non è toccato da 7 giorni e mezzo, «lento» da 2 e mezzo

        Assert.Equal(HttpStatusCode.NotFound, (await f.Status(token, "Casa", stale)).StatusCode);
        Assert.Equal(slow, Assert.Single(await f.Uploads(token, "Casa")).GetProperty("id").GetString());
        Assert.Equal([slow + ".part"], f.FilesOnDisk());

        // il file pronto si conserva per i giorni stabiliti a partire da complete, non dall'inizio del caricamento
        Assert.Equal(HttpStatusCode.NoContent, (await f.Put(token, "Casa", slow, 1, Slice(data, 1))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Put(token, "Casa", slow, 2, Slice(data, 2))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await f.Complete(token, "Casa", slow)).StatusCode);
        f.S.Time.Advance(TimeSpan.FromDays(6));
        Assert.Single(await f.Incoming(token, "Ufficio"));
        f.S.Time.Advance(TimeSpan.FromDays(2));
        Assert.Empty(await f.Incoming(token, "Ufficio"));
        Assert.Empty(f.FilesOnDisk());
    }

    [Fact]
    public async Task I_pezzi_ricevuti_sopravvivono_a_un_riavvio_del_server()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rdpm-sync-test-" + Guid.NewGuid().ToString("N"));
        var db = Path.Combine(dir, "db.sqlite");
        var data = RandomNumberGenerator.GetBytes(40);
        try
        {
            string id;
            await using (var first = new Fixture(databasePath: db))
            {
                var token = await first.UserAsync("mario", "Casa", "Ufficio");
                id = await first.Start(token, "Casa", "Ufficio", "a.bin", data.Length);
                Assert.Equal(HttpStatusCode.NoContent, (await first.Put(token, "Casa", id, 2, Slice(data, 2))).StatusCode);
            }
            await using var second = new Fixture(databasePath: db);
            var again = await second.LoginAsync("mario");
            Assert.Equal(new long[] { 2 }, await second.Received(again, "Casa", id));
            Assert.Equal(id, Assert.Single(await second.Uploads(again, "Casa")).GetProperty("id").GetString());
            Assert.Equal(HttpStatusCode.NoContent, (await second.Put(again, "Casa", id, 0, Slice(data, 0))).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await second.Put(again, "Casa", id, 1, Slice(data, 1))).StatusCode);
            Assert.Equal(HttpStatusCode.Created, (await second.Complete(again, "Casa", id)).StatusCode);
            Assert.Equal(data, await (await second.Content(again, "Ufficio", id)).Content.ReadAsByteArrayAsync());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task La_rotta_vecchia_e_i_pezzi_non_hanno_il_limite_del_corpo_dei_documenti()
    {
        // Limite di Kestrel per gli altri corpi: il documento in base64 più un margine, cioè circa 38 KB con 16 KiB.
        await using var f = new Fixture(o =>
        {
            o.MaxDocumentBytes = 16 * 1024;
            o.FilePartSize = 64 * 1024;
        });
        var token = await f.UserAsync("mario", "Casa", "Ufficio");

        var big = RandomNumberGenerator.GetBytes(1024 * 1024);
        var withLength = await f.Send(token, HttpMethod.Post, "/v1/vpn/files?to=Ufficio&name=grande.bin", "Casa", new ByteArrayContent(big));
        Assert.Equal(HttpStatusCode.Created, withLength.StatusCode);
        var chunked = await f.Send(token, HttpMethod.Post, "/v1/vpn/files?to=Ufficio&name=senza.bin", "Casa", new ChunkedBytes(big[..300_000]));
        Assert.Equal(HttpStatusCode.Created, chunked.StatusCode);
        var id = (await withLength.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        Assert.Equal(big, await (await f.Send(token, HttpMethod.Post, $"/v1/vpn/files/{id}/accept", "Ufficio")).Content.ReadAsByteArrayAsync());

        // un pezzo da 64 KiB passa, anche se supera il limite degli altri corpi
        var data = RandomNumberGenerator.GetBytes(100_000);
        var up = await f.Start(token, "Casa", "Ufficio", "pezzi.bin", data.Length);
        await f.PutAll(token, "Casa", up, data, 64 * 1024);
        Assert.Equal(HttpStatusCode.Created, (await f.Complete(token, "Casa", up)).StatusCode);
        Assert.Equal(data, await (await f.Content(token, "Ufficio", up)).Content.ReadAsByteArrayAsync());

        // il limite dei documenti resta
        var doc = await f.Send(token, HttpMethod.Put, "/v1/document", null, new ByteArrayContent(new byte[16 * 1024 + 1]),
            req => req.Headers.TryAddWithoutValidation("If-None-Match", "*"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, doc.StatusCode);
    }

    [Fact]
    public async Task Un_file_oltre_i_2_GB_non_trabocca()
    {
        const int partSize = 8 * 1024 * 1024;
        const long size = (1L << 31) + 7; // un byte oltre int.MaxValue non basta: 2 GiB e 7 byte
        await using var f = new Fixture(o => o.FilePartSize = partSize);
        var token = await f.UserAsync("mario", "Casa", "Ufficio");

        var start = await f.StartRaw(token, "Casa", new { to = "Ufficio", name = "disco.img", size });
        Assert.Equal(HttpStatusCode.Created, start.StatusCode);
        var body = await start.Content.ReadFromJsonAsync<JsonElement>();
        var id = body.GetProperty("id").GetString()!;
        Assert.Equal(257, body.GetProperty("parts").GetInt64());
        // Il file è sparso: i 2 GB mai scritti non occupano il disco (su Linux lo è da solo).
        MakeSparse(Path.Combine(f.TransferDir, id + ".part"));

        var tail = RandomNumberGenerator.GetBytes(7);
        var before = RandomNumberGenerator.GetBytes(partSize);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Put(token, "Casa", id, 256, tail)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Put(token, "Casa", id, 255, before)).StatusCode);
        Assert.Equal(new long[] { 255, 256 }, await f.Received(token, "Casa", id));
        var missing = await f.Complete(token, "Casa", id);
        Assert.Equal(255, (await missing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("missing").GetArrayLength());

        // i primi 255 pezzi (zeri) si segnano come arrivati direttamente nel database
        var store = new Store(f.S.Options.DatabasePath, f.S.Time);
        for (long n = 0; n < 255; n++)
            Assert.True(store.MarkPart(id, n, f.S.Time.GetUtcNow()));
        var done = await f.Complete(token, "Casa", id);
        Assert.Equal(HttpStatusCode.Created, done.StatusCode);
        Assert.Equal(size, (await done.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("size").GetInt64());
        Assert.Equal(size, Assert.Single(await f.Incoming(token, "Ufficio")).GetProperty("size").GetInt64());

        var r = await f.Content(token, "Ufficio", id, "bytes=2147483640-2147483654");
        Assert.Equal(HttpStatusCode.PartialContent, r.StatusCode);
        Assert.Equal("bytes 2147483640-2147483654/2147483655", r.Content.Headers.ContentRange!.ToString());
        Assert.Equal(before[^8..].Concat(tail).ToArray(), await r.Content.ReadAsByteArrayAsync());

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var zeros = new byte[partSize];
        for (int n = 0; n < 255; n++)
            hash.AppendData(zeros);
        hash.AppendData(before);
        hash.AppendData(tail);
        Assert.Equal(Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), r.Headers.GetValues("X-File-Sha256").Single());

        Assert.Equal(HttpStatusCode.NoContent, (await f.Send(token, HttpMethod.Post, $"/v1/vpn/files/{id}/done", "Ufficio")).StatusCode);
        Assert.Empty(f.FilesOnDisk());
    }

    private static void MakeSparse(string path)
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var h = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        const uint FsctlSetSparse = 0x000900C4;
        // Se il disco non sa fare file sparsi la prova si ferma qui, prima di scrivere 2 GB di zeri.
        Assert.True(DeviceIoControl(h, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero), "file sparso non riuscito");
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr inBuffer, uint inSize, IntPtr outBuffer,
        uint outSize, out uint returned, IntPtr overlapped);

    /// <summary>Corpo senza Content-Length (trasferimento a pezzi HTTP).</summary>
    internal sealed class ChunkedBytes(byte[] data) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            for (int i = 0; i < data.Length; i += 7000)
            {
                await stream.WriteAsync(data.AsMemory(i, Math.Min(7000, data.Length - i)));
                await stream.FlushAsync();
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>Corpo che manda metà dei byte, poi aspetta il via per mandare il resto (un pezzo «in ritardo»).</summary>
    private sealed class HeldContent(byte[] data) : HttpContent
    {
        private readonly TaskCompletionSource _go = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task FirstBytesSent => _first.Task;
        public void Release() => _go.TrySetResult();

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            var half = data.Length / 2;
            await stream.WriteAsync(data.AsMemory(0, half), ct);
            await stream.FlushAsync(ct);
            _first.TrySetResult();
            await _go.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            await stream.WriteAsync(data.AsMemory(half), ct);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = data.Length;
            return true;
        }
    }
}
