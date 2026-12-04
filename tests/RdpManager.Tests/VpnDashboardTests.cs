using System.Net;
using System.Text;
using RdpManager.Core;

namespace RdpManager.Tests;

/// <summary>Plancia VPN: client contro un server finto e modello che decide cosa mostra la finestra.</summary>
public class VpnDashboardTests
{
    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Last = request;
            return Task.FromResult(respond(request));
        }
    }

    private sealed class ThrowingHandler(Exception ex) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => throw ex;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static readonly DateTimeOffset Now = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Elenco_letto_bene_con_il_token_dell_account()
    {
        var handler = new FakeHandler(_ => Json(HttpStatusCode.OK, """
            {"network":"10.66.0.0/24","devices":[
              {"name":"Casa","address":"10.66.0.2","connected":false,"lastContact":"2026-11-20T10:00:00+00:00"},
              {"name":"Ufficio","address":"10.66.0.3","connected":true,"lastContact":"2026-11-23T11:59:30+00:00"},
              {"name":"Nuovo","address":"10.66.0.4","connected":false,"lastContact":null}]}
            """));
        using var client = new VpnDashboardClient("https://sync.example.com:8443", handler);

        var devices = await client.GetDevicesAsync("tok123");

        Assert.Equal(3, devices.Count);
        Assert.Equal("Ufficio", devices[1].Name);
        Assert.Equal("10.66.0.3", devices[1].Address);
        Assert.True(devices[1].Connected);
        Assert.Null(devices[2].LastContact);
        Assert.Equal("Bearer tok123", handler.Last!.Headers.Authorization!.ToString());
        Assert.Equal("https://sync.example.com:8443/v1/vpn/overview", handler.Last.RequestUri!.ToString());
    }

    [Fact]
    public async Task Elenco_porta_id_del_dispositivo_e_proprietario_se_il_server_li_da()
    {
        var handler = new FakeHandler(_ => Json(HttpStatusCode.OK, """
            {"devices":[
              {"name":"Casa","address":"10.66.0.2","connected":true,"lastContact":null,"deviceId":"dev-7","owner":"mario"},
              {"name":"Vecchio","address":"10.66.0.3","connected":false,"lastContact":null}]}
            """));
        using var client = new VpnDashboardClient("https://sync.example.com", handler);

        var devices = await client.GetDevicesAsync("t");

        Assert.Equal("dev-7", devices[0].DeviceId);
        Assert.Equal("mario", devices[0].Owner);
        Assert.Null(devices[1].DeviceId); // server vecchio: nessun campo, nessun errore
        Assert.Null(devices[1].Owner);
    }

    [Fact]
    public async Task Senza_accesso_401_diventa_unauthorized()
    {
        using var client = new VpnDashboardClient("https://sync.example.com", new FakeHandler(_ =>
            Json(HttpStatusCode.Unauthorized, """{"error":"unauthorized","message":"Accesso richiesto."}""")));

        var ex = await Assert.ThrowsAsync<SyncServerException>(() => client.GetDevicesAsync("falso"));

        Assert.Equal(HttpStatusCode.Unauthorized, ex.Status);
        Assert.Equal("unauthorized", ex.Code);
    }

    [Fact]
    public async Task Server_non_raggiungibile()
    {
        using var client = new VpnDashboardClient("https://sync.example.com", new ThrowingHandler(new HttpRequestException("giù")));

        var ex = await Assert.ThrowsAsync<SyncUnreachableException>(() => client.GetDevicesAsync("t"));

        Assert.False(ex.ServerDown);
    }

    [Fact]
    public async Task Proxy_acceso_ma_servizio_spento_502()
    {
        using var client = new VpnDashboardClient("https://sync.example.com", new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)));

        var ex = await Assert.ThrowsAsync<SyncUnreachableException>(() => client.GetDevicesAsync("t"));

        Assert.True(ex.ServerDown);
    }

    [Fact]
    public async Task Risposta_senza_il_formato_atteso_e_un_errore_chiaro()
    {
        using var client = new VpnDashboardClient("https://sync.example.com", new FakeHandler(_ => Json(HttpStatusCode.OK, "[1,2]")));

        var ex = await Assert.ThrowsAsync<SyncServerException>(() => client.GetDevicesAsync("t"));

        Assert.Equal("invalid_response", ex.Code);
    }

    [Fact]
    public void Il_modello_ordina_i_collegati_per_primi_e_scrive_in_italiano()
    {
        var view = VpnDashboardModel.FromDevices(
        [
            new VpnDashboardDevice("Zeta", "10.66.0.9/32", false, null),
            new VpnDashboardDevice("beta", "10.66.0.3", false, Now.AddHours(-3)),
            new VpnDashboardDevice("Alfa", "10.66.0.2", true, Now.AddSeconds(-20)),
        ], Now);

        Assert.Equal(VpnDashboardStatus.Ok, view.Status);
        Assert.Equal(["Alfa", "beta", "Zeta"], view.Rows.Select(r => r.Name));
        Assert.Equal("In linea", view.Rows[0].StateText);
        Assert.Equal("adesso", view.Rows[0].LastContactText);
        Assert.Equal("Non in linea", view.Rows[1].StateText);
        Assert.Equal("3 h fa", view.Rows[1].LastContactText);
        Assert.Equal("mai", view.Rows[2].LastContactText);
        Assert.Equal("10.66.0.9", view.Rows[2].Address); // senza «/32»
        Assert.All(view.Rows, r => Assert.True(VpnDashboardView.CanOpen(r)));
    }

    [Fact]
    public void Il_modello_senza_pc_e_senza_account()
    {
        var empty = VpnDashboardModel.FromDevices([], Now);
        Assert.Equal(VpnDashboardStatus.Empty, empty.Status);
        Assert.Empty(empty.Rows);

        var none = VpnDashboardModel.NotSignedIn();
        Assert.Equal(VpnDashboardStatus.NotSignedIn, none.Status);
        Assert.Contains("account", none.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "unauthorized", VpnDashboardStatus.Unauthorized)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "vpn_disabled", VpnDashboardStatus.Disabled)]
    [InlineData(HttpStatusCode.InternalServerError, "error", VpnDashboardStatus.Error)]
    public void Il_modello_traduce_gli_errori_del_server(HttpStatusCode status, string code, VpnDashboardStatus expected)
    {
        var view = VpnDashboardModel.FromError(new SyncServerException(status, code, "x"));

        Assert.Equal(expected, view.Status);
        Assert.NotEmpty(view.Message);
        Assert.Empty(view.Rows);
    }

    [Fact]
    public void Il_modello_dice_se_il_server_non_risponde_o_e_spento()
    {
        var down = VpnDashboardModel.FromError(new SyncUnreachableException("x"));
        var off = VpnDashboardModel.FromError(new SyncUnreachableException("x", serverDown: true));

        Assert.Equal(VpnDashboardStatus.Unreachable, down.Status);
        Assert.Contains("non risponde", down.Message);
        Assert.Equal(VpnDashboardStatus.Unreachable, off.Status);
        Assert.Contains("spento", off.Message);
    }

    [Fact]
    public void L_aggiornamento_e_ogni_30_secondi()
    {
        Assert.Equal(30, VpnDashboardModel.RefreshSeconds);
    }

    // --- «Rinomina…» sul server: POST v1/vpn/devices/{nome}/rename ---

    [Fact]
    public async Task Rinomina_manda_il_nome_nuovo_col_token_e_legge_la_risposta()
    {
        string? sent = null;
        var handler = new FakeHandler(req =>
        {
            sent = req.Content!.ReadAsStringAsync().Result;
            return Json(HttpStatusCode.OK, """{"name":"Ufficio tecnico","address":"10.66.0.4/32"}""");
        });
        using var client = new VpnDashboardClient("https://sync.example.com:8443", handler);

        var renamed = await client.RenameDeviceAsync("tok123", "Z2 TECNICO", "  Ufficio tecnico ");

        Assert.Equal(new VpnDeviceRenamed("Ufficio tecnico", "10.66.0.4"), renamed); // senza «/32»
        Assert.Equal(HttpMethod.Post, handler.Last!.Method);
        Assert.Equal("https://sync.example.com:8443/v1/vpn/devices/Z2%20TECNICO/rename", handler.Last.RequestUri!.AbsoluteUri);
        Assert.Equal("Bearer tok123", handler.Last.Headers.Authorization!.ToString());
        Assert.Equal("Ufficio tecnico", System.Text.Json.JsonDocument.Parse(sent!).RootElement.GetProperty("name").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "invalid_name")]
    [InlineData(HttpStatusCode.NotFound, "not_found")]
    [InlineData(HttpStatusCode.Conflict, "name_taken")]
    [InlineData(HttpStatusCode.Unauthorized, "unauthorized")]
    public async Task Rinomina_rifiutata_porta_il_codice_del_server(HttpStatusCode status, string code)
    {
        using var client = new VpnDashboardClient("https://sync.example.com", new FakeHandler(_ =>
            Json(status, $$"""{"error":"{{code}}","message":"no"}""")));

        var ex = await Assert.ThrowsAsync<SyncServerException>(() => client.RenameDeviceAsync("t", "PC", "Nuovo"));

        Assert.Equal(status, ex.Status);
        Assert.Equal(code, ex.Code);
    }

    [Fact]
    public async Task Rinomina_con_il_server_spento_o_irraggiungibile()
    {
        using var down = new VpnDashboardClient("https://sync.example.com", new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)));
        Assert.True((await Assert.ThrowsAsync<SyncUnreachableException>(() => down.RenameDeviceAsync("t", "PC", "Nuovo"))).ServerDown);

        using var gone = new VpnDashboardClient("https://sync.example.com", new ThrowingHandler(new HttpRequestException("giù")));
        Assert.False((await Assert.ThrowsAsync<SyncUnreachableException>(() => gone.RenameDeviceAsync("t", "PC", "Nuovo"))).ServerDown);
    }

    [Fact]
    public async Task Rinomina_con_una_risposta_senza_nome_e_un_errore_chiaro()
    {
        using var client = new VpnDashboardClient("https://sync.example.com", new FakeHandler(_ => Json(HttpStatusCode.OK, """{"address":"10.66.0.4"}""")));
        Assert.Equal("invalid_response", (await Assert.ThrowsAsync<SyncServerException>(() => client.RenameDeviceAsync("t", "PC", "Nuovo"))).Code);
    }

    [Fact]
    public async Task Rinomina_su_un_server_vecchio_senza_l_endpoint_lo_dice()
    {
        // Un server senza «rename» risponde 404 senza il formato degli errori.
        using var client = new VpnDashboardClient("https://sync.example.com", new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        var ex = await Assert.ThrowsAsync<SyncServerException>(() => client.RenameDeviceAsync("t", "PC", "Nuovo"));

        Assert.Contains("aggiornato", VpnDashboardModel.RenameError(ex, "Nuovo"));
    }

    [Fact]
    public void Messaggi_chiari_per_ogni_rifiuto_della_rinomina()
    {
        string Msg(HttpStatusCode s, string code) => VpnDashboardModel.RenameError(new SyncServerException(s, code, "x"), " Magazzino ");

        Assert.Contains("lettere senza accenti", Msg(HttpStatusCode.BadRequest, "invalid_name"));
        Assert.Contains("c'è già un PC che si chiama «Magazzino»", Msg(HttpStatusCode.Conflict, "name_taken"));
        Assert.Contains("solo i tuoi PC", Msg(HttpStatusCode.NotFound, "not_found"));
        Assert.Contains("rifai l'accesso", Msg(HttpStatusCode.Unauthorized, "unauthorized"));
        Assert.Contains("non risponde", VpnDashboardModel.RenameError(new SyncUnreachableException("x"), "M"));
        Assert.Contains("spento", VpnDashboardModel.RenameError(new SyncUnreachableException("x", serverDown: true), "M"));
        Assert.Contains("accesso all'account", VpnDashboardModel.RenameError(new InvalidOperationException("x"), "M"));
    }

    [Theory]
    [InlineData("Ufficio tecnico", null)]
    [InlineData("  PC-2.casa_1 ", null)]
    [InlineData("", "Scrivi")]
    [InlineData("   ", "Scrivi")]
    [InlineData("Però", "senza accenti")]
    [InlineData("PC/2", "senza accenti")]
    public void Il_nome_nuovo_si_controlla_con_le_regole_del_server(string name, string? problem)
    {
        var found = VpnDashboardModel.DeviceNameProblem(name);
        if (problem is null)
            Assert.Null(found);
        else
            Assert.Contains(problem, found);
    }

    [Fact]
    public void Il_nome_nuovo_al_massimo_di_64_caratteri()
    {
        Assert.Null(VpnDashboardModel.DeviceNameProblem(new string('a', 64)));
        Assert.Contains("troppo lungo", VpnDashboardModel.DeviceNameProblem(new string('a', 65)));
    }

    [Theory]
    [InlineData("mario", "mario", true)]
    [InlineData("Mario ", "mario", true)]
    [InlineData("luigi", "mario", false)]
    [InlineData(null, "mario", false)]
    [InlineData("mario", null, false)]
    [InlineData("", "", false)]
    public void Pc_del_proprio_account(string? owner, string? username, bool own)
    {
        Assert.Equal(own, VpnDashboardModel.IsOwner(owner, username));
    }

    [Fact]
    public void Dopo_la_rinomina_la_plancia_mostra_subito_il_nome_nuovo()
    {
        var view = VpnDashboardModel.FromDevices(
            [new VpnDashboardDevice("PC-AZIENDA", "10.66.0.4", true, Now, Owner: "mario"), new VpnDashboardDevice("PC-FISSO", "10.66.0.3", true, Now)],
            Now, new Dictionary<string, string> { [VpnDashboardModel.NameKey("pc-fisso")] = "Fisso" });

        var after = VpnDashboardModel.WithRenamedDevice(view, "pc-azienda", "Ufficio");
        var row = after.Rows.Single(r => r.Address == "10.66.0.4");
        Assert.Equal(("Ufficio", "Ufficio", VpnDashboardModel.NameKey("Ufficio")), (row.Name, row.DeviceName, row.Key));
        Assert.False(row.IsRenamed);
        Assert.Equal("Fisso", after.Rows.Single(r => r.Address == "10.66.0.3").Name); // gli altri non cambiano

        // Un nome scelto solo per questo account resta quello mostrato.
        var renamedRow = VpnDashboardModel.WithRenamedDevice(view, "PC-FISSO", "FISSO-2").Rows.Single(r => r.Address == "10.66.0.3");
        Assert.Equal(("Fisso", "FISSO-2"), (renamedRow.Name, renamedRow.DeviceName));
    }
}

public class VpnDashboardNamesTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly VpnDashboardDevice[] Devices =
        [new("PC-AZIENDA", "10.66.0.4/32", true, Now, DeviceId: "d4"), new("PC-FISSO", "10.66.0.3/32", true, Now)];

    private static ConnectionsDocument WithFolder()
    {
        var doc = new ConnectionsDocument();
        VpnFolder.Apply(doc, Devices);
        return doc;
    }

    [Fact]
    public void Rinominare_cambia_il_nome_della_connessione_nella_cartella_che_e_sincronizzata()
    {
        var doc = WithFolder();
        Assert.True(VpnFolder.Rename(doc, "PC-AZIENDA", "  Ufficio tecnico ", "10.66.0.4"));
        var c = doc.Connections.Single(x => x.AutoVpnDevice == "PC-AZIENDA");
        Assert.Equal("Ufficio tecnico", c.Name);        // nell'elenco e nella barra della sessione
        Assert.Equal("Ufficio tecnico", c.DisplayName);
        Assert.Equal("Ufficio tecnico", VpnFolder.CustomNames(doc)[VpnDashboardModel.NameKey("pc-azienda")]);
        Assert.False(VpnFolder.Rename(doc, "PC-AZIENDA", "Ufficio tecnico", "10.66.0.4"));

        // La sincronizzazione della cartella non rimette il nome del PC.
        Assert.False(VpnFolder.Apply(doc, Devices));
        Assert.Equal("Ufficio tecnico", doc.Connections.Single(x => x.AutoVpnDevice == "PC-AZIENDA").Name);
    }

    [Fact]
    public void Il_nome_arriva_agli_altri_PC_con_la_sincronizzazione()
    {
        var mine = WithFolder();
        var other = SyncMerge.Snapshot(mine); // stato comune dopo l'ultima sincronizzazione
        var fp = new SyncFingerprints(new byte[32]);
        var baseHashes = fp.Of(mine);
        VpnFolder.Rename(mine, "PC-AZIENDA", "Ufficio tecnico", "10.66.0.4");

        Assert.True(SyncMerge.MergeInto(other, SyncMerge.Snapshot(mine), baseHashes, fp));
        Assert.Equal("Ufficio tecnico", other.Connections.Single(x => x.AutoVpnDevice == "PC-AZIENDA").Name);
    }

    [Fact]
    public void Nome_vuoto_torna_al_nome_del_PC()
    {
        var doc = WithFolder();
        VpnFolder.Rename(doc, "PC-AZIENDA", "Ufficio tecnico", "10.66.0.4");
        Assert.True(VpnFolder.Rename(doc, "PC-AZIENDA", " ", "10.66.0.4"));
        Assert.Equal("PC-AZIENDA", doc.Connections.Single(x => x.AutoVpnDevice == "PC-AZIENDA").Name);
        Assert.Empty(VpnFolder.CustomNames(doc));
    }

    [Fact]
    public void Senza_connessione_nella_cartella_si_crea()
    {
        var doc = new ConnectionsDocument();
        Assert.True(VpnFolder.Rename(doc, "NUOVO", "Magazzino", "10.66.0.11/32"));
        var c = Assert.Single(doc.Connections);
        Assert.Equal(("Magazzino", "10.66.0.11", "NUOVO", VpnFolder.FolderName), (c.Name, c.Host, c.AutoVpnDevice, c.Group));
    }

    [Fact]
    public void La_plancia_mostra_il_nome_scelto_e_tiene_il_nome_vero()
    {
        var doc = WithFolder();
        VpnFolder.Rename(doc, "PC-AZIENDA", "Zeta ufficio", "10.66.0.4");
        var view = VpnDashboardModel.FromDevices(Devices, Now, VpnFolder.CustomNames(doc));
        Assert.Equal(["PC-FISSO", "Zeta ufficio"], view.Rows.Select(r => r.Name));
        Assert.True(view.Rows[1].IsRenamed);
        Assert.Equal("PC-AZIENDA", view.Rows[1].Device); // per inviare file serve il nome vero
    }

    [Fact]
    public void I_nomi_della_1_19_9_salvati_solo_qui_passano_nella_cartella()
    {
        var doc = WithFolder();
        doc.Settings.VpnNames["id:d4"] = "Ufficio tecnico";
        doc.Settings.VpnNames["nome:pc-fisso"] = "Fisso";
        Assert.True(VpnFolder.MigrateLegacyNames(doc, Devices));
        Assert.Empty(doc.Settings.VpnNames);
        Assert.Equal("Ufficio tecnico", doc.Connections.Single(x => x.AutoVpnDevice == "PC-AZIENDA").Name);
        Assert.Equal("Fisso", doc.Connections.Single(x => x.AutoVpnDevice == "PC-FISSO").Name);
        Assert.False(VpnFolder.MigrateLegacyNames(doc, Devices));
    }

    [Fact]
    public void Riepilogo_dei_PC_in_linea()
    {
        var view = VpnDashboardModel.FromDevices([new("a", "1", true, null), new("b", "2", false, null)], Now);
        Assert.Equal("1 di 2 PC in linea", VpnDashboardModel.Summary(view));
        Assert.Equal("", VpnDashboardModel.Summary(VpnDashboardModel.FromDevices([], Now)));
    }
}
