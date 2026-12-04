using RdpManager.Core;

namespace RdpManager.Tests;

/// <summary>Cartella automatica «marshmelloVPN»: creazione, abbinamento con le connessioni salvate, aggiornamento, PC tolto.</summary>
public class VpnFolderTests
{
    private static VpnDashboardDevice Dev(string name, string address) => new(name, address, true, null);

    private static RdpConnection Saved(string host, string user, string password = "pw", string name = "", string domain = "") =>
        new() { Name = name, Host = host, Username = user, Domain = domain, Password = password };

    private static List<RdpConnection> Auto(ConnectionsDocument doc) => doc.Connections.Where(c => c.AutoVpnDevice is not null).ToList();

    [Fact]
    public void Crea_la_cartella_con_una_connessione_per_pc_e_l_ip_della_vpn()
    {
        var doc = new ConnectionsDocument();
        Assert.True(VpnFolder.Apply(doc, [Dev("PC-UFFICIO", "10.8.0.2/24"), Dev("PC-CASA", "10.8.0.3")]));

        Assert.Contains(VpnFolder.FolderName, doc.AllGroups());
        var auto = Auto(doc);
        Assert.Equal(2, auto.Count);
        Assert.All(auto, c => Assert.Equal(VpnFolder.FolderName, c.Group));
        Assert.Equal("10.8.0.2", auto.Single(c => c.Name == "PC-UFFICIO").Host);
        Assert.Equal(VpnFolder.StableId("pc-ufficio"), auto.Single(c => c.Name == "PC-UFFICIO").Id);
    }

    [Fact]
    public void Senza_pc_non_fa_niente()
    {
        var doc = new ConnectionsDocument();
        doc.Connections.Add(new RdpConnection { Name = "x", Host = "h", AutoVpnDevice = "x" });
        Assert.False(VpnFolder.Apply(doc, []));
        Assert.Single(doc.Connections);
        Assert.Empty(doc.Groups);
    }

    [Fact]
    public void Abbinamento_sicuro_riprende_accessi_e_impostazioni_senza_toccare_l_originale()
    {
        var doc = new ConnectionsDocument();
        var original = Saved("pc-ufficio.lan", "mario", "segreto", domain: "AZIENDA");
        original.RedirectDrives = true;
        original.Quality = QualityProfile.Automatic;
        original.DesktopWidth = 1280;
        doc.Connections.Add(original);

        VpnFolder.Apply(doc, [Dev("PC-UFFICIO", "10.8.0.2")]);

        var copy = Auto(doc).Single();
        Assert.Equal("mario", copy.Username);
        Assert.Equal("AZIENDA", copy.Domain);
        Assert.Equal("segreto", copy.Password);
        Assert.True(copy.RedirectDrives);
        Assert.Equal(1280, copy.DesktopWidth);
        Assert.Equal("10.8.0.2", copy.Host);
        Assert.NotEqual(original.Id, copy.Id);
        Assert.Equal("pc-ufficio.lan", original.Host);
        Assert.Null(original.AutoVpnDevice);
        Assert.Equal("", original.Group);
    }

    [Theory]
    [InlineData("10.8.0.2", "")]
    [InlineData("pc-ufficio", "")]
    [InlineData("PC-Ufficio.lan", "")]
    [InlineData("altro", "pc-ufficio")]
    public void Lo_stesso_pc_si_riconosce_da_ip_nome_o_nome_della_connessione_senza_maiuscole(string host, string name)
    {
        var doc = new ConnectionsDocument();
        doc.Connections.Add(Saved(host, "mario", name: name));
        VpnFolder.Apply(doc, [Dev("PC-UFFICIO", "10.8.0.2")]);
        Assert.Equal("mario", Auto(doc).Single().Username);
    }

    [Fact]
    public void Nessun_abbinamento_lascia_la_connessione_senza_accessi()
    {
        var doc = new ConnectionsDocument();
        doc.Connections.Add(Saved("altro-pc", "mario"));
        doc.Connections.Add(Saved("10.8.0.99", "luigi"));
        VpnFolder.Apply(doc, [Dev("PC-UFFICIO", "10.8.0.2")]);
        var copy = Auto(doc).Single();
        Assert.Equal("", copy.Username);
        Assert.False(copy.HasPassword);
    }

    [Fact]
    public void Abbinamento_dubbio_con_accessi_diversi_non_copia_niente()
    {
        var doc = new ConnectionsDocument();
        doc.Connections.Add(Saved("10.8.0.2", "mario"));
        doc.Connections.Add(Saved("pc-ufficio", "luigi"));
        VpnFolder.Apply(doc, [Dev("PC-UFFICIO", "10.8.0.2")]);
        var copy = Auto(doc).Single();
        Assert.Equal("", copy.Username);
        Assert.False(copy.HasPassword);
    }

    [Fact]
    public void Candidati_con_gli_stessi_accessi_non_sono_un_dubbio()
    {
        var doc = new ConnectionsDocument();
        doc.Connections.Add(Saved("10.8.0.2", "mario"));
        doc.Connections.Add(Saved("pc-ufficio", "MARIO"));
        VpnFolder.Apply(doc, [Dev("PC-UFFICIO", "10.8.0.2")]);
        Assert.Equal("mario", Auto(doc).Single().Username.ToLowerInvariant());
    }

    [Fact]
    public void Connessione_che_corrisponde_a_due_pc_diversi_si_scarta()
    {
        var doc = new ConnectionsDocument();
        doc.Connections.Add(Saved("10.8.0.3", "mario", name: "pc-ufficio"));
        VpnFolder.Apply(doc, [Dev("PC-UFFICIO", "10.8.0.2"), Dev("PC-CASA", "10.8.0.3")]);
        Assert.All(Auto(doc), c => Assert.Equal("", c.Username));
    }

    [Fact]
    public void Aggiornamento_aggiunge_i_nuovi_cambia_l_ip_e_non_crea_doppioni()
    {
        var doc = new ConnectionsDocument();
        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2")]);
        Assert.False(VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2")]));

        Assert.True(VpnFolder.Apply(doc, [Dev("pc-a", "10.8.0.9"), Dev("PC-B", "10.8.0.4")]));
        var auto = Auto(doc);
        Assert.Equal(2, auto.Count);
        Assert.Equal("10.8.0.9", auto.Single(c => c.Name == "PC-A").Host);
        Assert.Equal(auto.Count, auto.Select(c => c.Id).Distinct().Count());
    }

    [Fact]
    public void L_aggiornamento_non_sovrascrive_gli_accessi_scelti_dall_utente_sulla_connessione_automatica()
    {
        var doc = new ConnectionsDocument();
        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2")]);
        Auto(doc).Single().Username = "mio";
        doc.Connections.Add(Saved("pc-a", "altro"));
        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2")]);
        Assert.Equal("mio", Auto(doc).Single().Username);
    }

    [Fact]
    public void Gli_accessi_arrivano_quando_la_connessione_salvata_compare_dopo()
    {
        var doc = new ConnectionsDocument();
        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2")]);
        doc.Connections.Add(Saved("pc-a", "mario"));
        Assert.True(VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2")]));
        Assert.Equal("mario", Auto(doc).Single().Username);
    }

    [Fact]
    public void Pc_tolto_dalla_rete_toglie_solo_la_connessione_automatica()
    {
        var doc = new ConnectionsDocument();
        var mine = Saved("10.8.0.3", "mario", name: "PC-B");
        doc.Connections.Add(mine);
        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2"), Dev("PC-B", "10.8.0.3")]);
        Assert.Equal(2, Auto(doc).Count);

        Assert.True(VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2")]));
        Assert.Equal("PC-A", Auto(doc).Single().Name);
        Assert.Contains(mine, doc.Connections);
    }

    private static VpnDashboardDevice Dev(string name, string address, bool online, int minutesAgo = 0) =>
        new(name, address, online, online || minutesAgo > 0 ? Now.AddMinutes(-minutesAgo) : null);

    private static readonly DateTimeOffset Now = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Due_pc_con_stesso_nome_e_senza_ip_non_rompono_gli_id()
    {
        var doc = new ConnectionsDocument();
        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2"), Dev("pc-a", "10.8.0.3"), Dev("PC-B", "10.8.0.4"), Dev("PC-C", "")]);
        Assert.Equal(3, Auto(doc).Count);
        Assert.False(doc.RepairConnectionIds());
    }

    [Fact]
    public void Stesso_nome_e_stesso_ip_dato_due_volte_tiene_una_connessione_con_l_id_stabile()
    {
        var doc = new ConnectionsDocument();
        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2/32", true), Dev("pc-a", "10.8.0.2", false, 5)]);
        var only = Auto(doc).Single();
        Assert.Equal(VpnFolder.StableId("pc-a"), only.Id);
        Assert.Equal("10.8.0.2", only.Host);
    }

    [Fact]
    public void Stesso_nome_e_ip_diversi_con_uno_solo_in_linea_tiene_quello_in_linea()
    {
        var doc = new ConnectionsDocument();
        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2", false, 90), Dev("PC-A", "10.8.0.3", true)]);
        var only = Auto(doc).Single();
        Assert.Equal("10.8.0.3", only.Host);
        Assert.Equal("PC-A", only.Name);
        Assert.Equal(VpnFolder.StableId("PC-A"), only.Id);
    }

    [Fact]
    public void Stesso_nome_e_ip_diversi_nessuno_in_linea_tiene_l_handshake_piu_recente()
    {
        var doc = new ConnectionsDocument();
        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2", false, 600), Dev("PC-A", "10.8.0.3", false, 60)]);
        Assert.Equal("10.8.0.3", Auto(doc).Single().Host);
    }

    [Fact]
    public void Stesso_nome_con_due_pc_in_linea_li_tiene_tutti_e_due_distinguendo_il_nome()
    {
        var doc = new ConnectionsDocument();
        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2", true), Dev("PC-A", "10.8.0.3", true)]);
        var auto = Auto(doc);
        Assert.Equal(2, auto.Count);
        Assert.Equal(["PC-A (10.8.0.2)", "PC-A (10.8.0.3)"], auto.Select(c => c.Name).Order().ToArray());
        Assert.Equal("10.8.0.3", auto.Single(c => c.Name == "PC-A (10.8.0.3)").Host);
        Assert.False(doc.RepairConnectionIds());

        // Al giro dopo, con l'elenco in un altro ordine, non cambia niente.
        Assert.False(VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.3", true), Dev("PC-A", "10.8.0.2", true)]));
    }

    [Fact]
    public void Con_due_pc_in_linea_quello_che_aveva_gia_la_connessione_tiene_il_nome_e_gli_accessi()
    {
        var doc = new ConnectionsDocument();
        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2", true)]);
        var existing = Auto(doc).Single();
        existing.Username = "mio";

        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.3", true), Dev("PC-A", "10.8.0.2", true)]);
        Assert.Same(existing, Auto(doc).Single(c => c.Name == "PC-A"));
        Assert.Equal("mio", existing.Username);
        Assert.Equal("PC-A (10.8.0.3)", Auto(doc).Single(c => c.Name != "PC-A").Name);
    }

    [Fact]
    public void Elenco_vuoto_transitorio_non_cancella_le_connessioni()
    {
        var doc = new ConnectionsDocument();
        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2", true), Dev("PC-A", "10.8.0.3", true)]);
        Assert.False(VpnFolder.Apply(doc, []));
        Assert.False(VpnFolder.Apply(doc, [Dev("", "10.8.0.9")]));
        Assert.Equal(2, Auto(doc).Count);
    }

    [Fact]
    public void Il_pc_stesso_resta_nella_cartella_sincronizzata_e_nessun_pc_sparisce_agli_altri()
    {
        // Caso reale (26/11/2026): ogni PC toglieva sé stesso dalla cartella sincronizzata, e l'ultimo che sincronizzava
        // cancellava la propria voce per tutti (DESKTOP-PROVA02 mancava dalla cartella degli altri PC).
        var shared = new ConnectionsDocument();
        var devices = new[] { Dev("PC-A", "10.8.0.2"), Dev("PC-B", "10.8.0.3"), Dev("PC-C", "10.8.0.4") };
        VpnFolder.Apply(shared, devices);   // lo applica PC-A
        VpnFolder.Apply(shared, devices);   // poi PC-B, sullo stesso documento
        Assert.Equal(["PC-A", "PC-B", "PC-C"], Auto(shared).Select(c => c.Name).Order());
    }

    [Fact]
    public void Nome_ripetuto_con_un_solo_pc_in_linea_non_sposta_la_connessione_esistente()
    {
        var doc = new ConnectionsDocument();
        doc.Connections.Add(Saved("10.8.0.2", "mario"));
        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2", true)]);
        Assert.Equal("10.8.0.2", Auto(doc).Single().Host);

        // Compare un secondo PC con lo stesso nome ma spento: l'ordine dell'elenco non deve far saltare l'IP né i diritti.
        Assert.False(VpnFolder.Apply(doc, [Dev("pc-a", "10.8.0.9", false, 600), Dev("PC-A", "10.8.0.2", true)]));
        Assert.Equal("10.8.0.2", Auto(doc).Single().Host);
        Assert.False(VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2", true), Dev("pc-a", "10.8.0.9", false, 600)]));
        Assert.Equal("mario", Auto(doc).Single().Username);
    }

    [Fact]
    public void Connessione_che_punta_all_ip_di_un_pc_con_nome_ripetuto_e_ambigua()
    {
        var doc = new ConnectionsDocument();
        doc.Connections.Add(Saved("10.8.0.3", "mario", name: "pc-b"));
        VpnFolder.Apply(doc, [Dev("PC-B", "10.8.0.2"), Dev("PC-A", "10.8.0.3"), Dev("pc-a", "10.8.0.4")]);
        Assert.All(Auto(doc), c => Assert.Equal("", c.Username));
    }

    [Fact]
    public void Connessione_dietro_un_gateway_non_e_lo_stesso_pc()
    {
        var doc = new ConnectionsDocument();
        var viaGateway = Saved("10.8.0.2", "mario");
        viaGateway.UseGateway = true;
        viaGateway.GatewayHost = "gw.example.com";
        doc.Connections.Add(viaGateway);
        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2")]);
        Assert.Equal("", Auto(doc).Single().Username);
    }

    [Fact]
    public void Fra_due_gemelle_resta_quella_con_gli_accessi_dell_utente()
    {
        var doc = new ConnectionsDocument();
        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2")]);
        var stable = Auto(doc).Single();
        var twin = stable.Clone();
        twin.Id = Guid.NewGuid();
        twin.Username = "mio";
        doc.Connections.Insert(doc.Connections.IndexOf(stable) + 1, twin);

        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2")]);
        Assert.Same(twin, Auto(doc).Single());
    }

    [Fact]
    public void Doppioni_nati_dalla_sincronizzazione_vengono_ridotti_a_uno()
    {
        var doc = new ConnectionsDocument();
        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2")]);
        var twin = Auto(doc).Single().Clone();
        twin.Id = Guid.NewGuid();
        doc.Connections.Add(twin);
        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2")]);
        Assert.Single(Auto(doc));
    }

    [Fact]
    public void Due_pc_che_creano_la_cartella_si_fondono_senza_doppioni_nella_sincronizzazione()
    {
        var a = new ConnectionsDocument();
        var b = new ConnectionsDocument();
        VpnFolder.Apply(a, [Dev("PC-X", "10.8.0.2")]);
        VpnFolder.Apply(b, [Dev("PC-X", "10.8.0.2")]);

        var fp = new SyncFingerprints(new byte[32]);
        SyncMerge.MergeInto(a, b, new Dictionary<string, string>(), fp);
        Assert.Single(a.Connections);
    }

    [Fact]
    public void Duplica_non_porta_il_segno_della_cartella_automatica()
    {
        var doc = new ConnectionsDocument();
        VpnFolder.Apply(doc, [Dev("PC-A", "10.8.0.2")]);
        Assert.Null(Auto(doc).Single().Duplicate().AutoVpnDevice);
    }

    // --- Voci vecchie senza AutoVpnDevice (campo perso da una versione che non lo conosceva) ---

    private static readonly string[] Pcs = ["alfa", "bravo", "charlie", "delta", "echo", "foxtrot"];

    private static List<VpnDashboardDevice> SixDevices() =>
        Pcs.Select((n, i) => Dev(n, $"10.66.0.{i + 2}")).ToList();

    /// <summary>JSON nella forma del file reale (dati finti): 3 copie per PC nella cartella, nessuna con autoVpnDevice.</summary>
    private static string LegacyJson()
    {
        var items = new List<string>();
        for (int i = 0; i < Pcs.Length; i++)
            for (int copy = 0; copy < 3; copy++)
            {
                // Le copie 0 hanno host IP, le 1 solo il nome della connessione, le 2 l'IP; credenziali solo su alcune.
                var host = copy == 1 ? Pcs[i] + ".lan" : $"10.66.0.{i + 2}";
                var user = (i + copy) % 2 == 0 ? $"\"username\": \"utente{i}\", \"protectedPassword\": \"cGFzcw{i}\"," : "";
                var fav = i == 0 && copy == 2 ? "\"isFavorite\": true," : "";
                var color = i == 1 && copy == 1 ? "\"color\": \"#112233\"," : "";
                var last = $"\"lastConnectedUtc\": \"2026-01-0{copy + 1}T10:00:00Z\",";
                items.Add($"{{ \"id\": \"{Guid.NewGuid()}\", \"name\": \"{Pcs[i]}\", \"host\": \"{host}\", {user} {fav} {color} {last} \"group\": \"marshmelloVPN\" }}");
            }
        return "{ \"groups\": [\"marshmelloVPN\"], \"connections\": [" + string.Join(",", items) + "] }";
    }

    private static ConnectionsDocument Load(string json) => System.Text.Json.JsonSerializer.Deserialize<ConnectionsDocument>(json,
        new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        })!;

    [Fact]
    public void Diciotto_voci_vecchie_diventano_sei_con_il_segno_e_gli_accessi_conservati()
    {
        var doc = Load(LegacyJson());
        Assert.Equal(18, doc.Connections.Count);
        Assert.All(doc.Connections, c => Assert.Null(c.AutoVpnDevice));

        Assert.True(VpnFolder.Apply(doc, SixDevices()));

        Assert.Equal(6, doc.Connections.Count);
        foreach (var (pc, i) in Pcs.Select((p, i) => (p, i)))
        {
            var c = doc.Connections.Single(x => x.AutoVpnDevice == pc);
            Assert.Equal($"10.66.0.{i + 2}", c.Host);
            Assert.Equal("marshmelloVPN", c.Group);
            Assert.Equal($"utente{i}", c.Username);
            Assert.Equal($"cGFzcw{i}", c.ProtectedPassword);
        }
        Assert.True(doc.Connections.Single(x => x.AutoVpnDevice == "alfa").IsFavorite);
        Assert.Equal("#112233", doc.Connections.Single(x => x.AutoVpnDevice == "bravo").Color);

        // Rilanciato non cambia più niente.
        Assert.False(VpnFolder.Apply(doc, SixDevices()));
        Assert.Equal(6, doc.Connections.Count);
    }

    [Fact]
    public void Fra_copie_con_accessi_diversi_resta_quella_piu_completa_poi_la_piu_recente()
    {
        var doc = new ConnectionsDocument { Groups = [VpnFolder.FolderName] };
        doc.Connections.Add(new RdpConnection { Name = "alfa", Host = "10.66.0.2", Group = "marshmelloVPN", Username = "vecchio", LastConnectedUtc = new DateTime(2026, 3, 1) });
        doc.Connections.Add(new RdpConnection { Name = "alfa", Host = "10.66.0.2", Group = "marshmelloVPN", Username = "nuovo", Domain = "D", LastConnectedUtc = new DateTime(2026, 1, 1) });
        doc.Connections.Add(new RdpConnection { Name = "alfa", Host = "10.66.0.2", Group = "marshmelloVPN", Username = "piuRecente", LastConnectedUtc = new DateTime(2026, 5, 1) });

        VpnFolder.Apply(doc, [Dev("alfa", "10.66.0.2")]);

        var c = Assert.Single(doc.Connections);
        Assert.Equal("nuovo", c.Username); // la più completa
        Assert.Equal("alfa", c.AutoVpnDevice);
    }

    [Fact]
    public void Le_voci_vecchie_senza_pc_corrispondente_restano_dell_utente()
    {
        var doc = new ConnectionsDocument { Groups = [VpnFolder.FolderName] };
        var orphan = new RdpConnection { Name = "server-ufficio", Host = "192.168.1.5", Group = "marshmelloVPN", Username = "me" };
        var ambiguous = new RdpConnection { Name = "boh", Host = "10.66.0.99", Group = "marshmelloVPN", Username = "me" };
        doc.Connections.Add(orphan);
        doc.Connections.Add(ambiguous);

        VpnFolder.Apply(doc, SixDevices());

        Assert.Contains(orphan, doc.Connections);
        Assert.Contains(ambiguous, doc.Connections);
        Assert.Null(orphan.AutoVpnDevice);
        Assert.Null(ambiguous.AutoVpnDevice);
        Assert.Equal("marshmelloVPN", orphan.Group);
    }

    [Fact]
    public void Le_connessioni_spostate_fuori_dalla_cartella_o_create_a_mano_non_si_toccano()
    {
        var doc = new ConnectionsDocument { Groups = [VpnFolder.FolderName, "Clienti"] };
        var moved = new RdpConnection { Name = "alfa", Host = "10.66.0.2", Group = "Clienti", Username = "mario" };
        var root = new RdpConnection { Name = "bravo", Host = "10.66.0.3", Group = "", Username = "mario" };
        var sub = new RdpConnection { Name = "charlie", Host = "10.66.0.4", Group = "marshmelloVPN/Extra", Username = "mario" };
        doc.Connections.AddRange([moved, root, sub]);

        VpnFolder.Apply(doc, SixDevices());

        foreach (var c in new[] { moved, root, sub })
        {
            Assert.Contains(c, doc.Connections);
            Assert.Null(c.AutoVpnDevice);
            Assert.Equal("mario", c.Username);
        }
        Assert.Equal("Clienti", moved.Group);
        Assert.Equal("", root.Group);
        Assert.Equal("marshmelloVPN/Extra", sub.Group);
    }

    [Fact]
    public void Le_copie_tolte_dalla_pulizia_non_ricompaiono_dopo_la_sincronizzazione()
    {
        var json = LegacyJson();
        var local = Load(json);
        var remote = Load(json);
        var fp = new SyncFingerprints(new byte[32]);
        var baseHashes = fp.Of(local);

        VpnFolder.Apply(local, SixDevices());
        SyncMerge.MergeInto(local, remote, baseHashes, fp);

        Assert.Equal(6, local.Connections.Count);
        Assert.All(local.Connections, c => Assert.NotNull(c.AutoVpnDevice));
    }
}

/// <summary>
/// Cartella «marshmelloVPN» e PC rinominati (dalla Plancia di questo PC o da un altro PC dell'account): la connessione del
/// PC segue il nome nuovo e non viene tolta e ricreata, così restano credenziali, profilo, impostazioni e cronologia.
/// </summary>
public class VpnFolderRenameTests
{
    private static VpnDashboardDevice Dev(string name, string address) => new(name, address, true, null);

    private static readonly VpnDashboardDevice[] Before = [Dev("PC-FISSO", "10.66.0.3/32"), Dev("PORTATILE", "10.66.0.4/32")];
    private static readonly VpnDashboardDevice[] After = [Dev("UFFICIO", "10.66.0.3/32"), Dev("PORTATILE", "10.66.0.4/32")];

    private static RdpConnection AutoOf(ConnectionsDocument doc, string address) =>
        doc.Connections.Single(c => c.AutoVpnDevice is not null && c.Host == address);

    /// <summary>La cartella con il PC-FISSO personalizzato dall'utente: credenziali, profilo, impostazioni, preferito, ultimo accesso.</summary>
    private static (ConnectionsDocument Doc, RdpConnection Fisso, Guid ProfileId) Personalized()
    {
        var doc = new ConnectionsDocument();
        var profile = new CredentialProfile { Name = "Ufficio", Username = "admin" };
        doc.CredentialProfiles.Add(profile);
        VpnFolder.Apply(doc, Before);
        var fisso = AutoOf(doc, "10.66.0.3");
        fisso.Username = "mario";
        fisso.Domain = "CASA";
        fisso.Password = "Segreta-1";
        fisso.ProtectedPassword = "cGFzc3dvcmQ=";
        fisso.CredentialProfileId = profile.Id;
        fisso.Port = 3390;
        fisso.RedirectDrives = true;
        fisso.DesktopWidth = 1280;
        fisso.IsFavorite = true;
        fisso.Color = "#112233";
        fisso.LastConnectedUtc = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        return (doc, fisso, profile.Id);
    }

    [Fact]
    public void Pc_rinominato_da_un_altro_pc_la_connessione_si_aggiorna_senza_perdere_niente()
    {
        var (doc, fisso, profileId) = Personalized();
        var id = fisso.Id;
        var history = new ConnectionHistory();
        history.End(history.Start(fisso, DateTime.UtcNow.AddMinutes(-30)), DateTime.UtcNow, "Disconnessione locale", 1);

        Assert.True(VpnFolder.Apply(doc, After));

        var c = AutoOf(doc, "10.66.0.3");
        Assert.Same(fisso, c);                   // la stessa connessione, non una ricreata
        Assert.Equal(id, c.Id);                  // stesso Id: la cronologia resta sua
        Assert.Equal("UFFICIO", c.AutoVpnDevice);
        Assert.Equal("UFFICIO", c.Name);         // non l'aveva rinominata a mano: prende il nome nuovo
        Assert.Equal(("mario", "CASA", "Segreta-1", "cGFzc3dvcmQ=", (Guid?)profileId),
            (c.Username, c.Domain, c.Password, c.ProtectedPassword, c.CredentialProfileId));
        Assert.Equal((3390, true, 1280, true, "#112233"), (c.Port, c.RedirectDrives, c.DesktopWidth, c.IsFavorite, c.Color));
        Assert.Equal(new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc), c.LastConnectedUtc);
        Assert.Equal(VpnFolder.FolderName, c.Group);
        Assert.Single(history.Recent(c.Id));
        Assert.Equal(2, doc.Connections.Count(x => x.AutoVpnDevice is not null)); // niente doppioni
        Assert.Equal("PORTATILE", AutoOf(doc, "10.66.0.4").AutoVpnDevice);

        // Al giro dopo non cambia più niente.
        Assert.False(VpnFolder.Apply(doc, After));
    }

    [Fact]
    public void Il_nome_scelto_dall_utente_resta_e_la_plancia_lo_trova_col_nome_nuovo()
    {
        var (doc, fisso, _) = Personalized();
        VpnFolder.Rename(doc, "PC-FISSO", "Fisso in ufficio", "10.66.0.3");

        Assert.True(VpnFolder.Apply(doc, After));

        Assert.Equal(("UFFICIO", "Fisso in ufficio"), (fisso.AutoVpnDevice, fisso.Name));
        Assert.Equal("Fisso in ufficio", VpnFolder.CustomNames(doc)[VpnDashboardModel.NameKey("UFFICIO")]);
        Assert.Equal("mario", fisso.Username);
    }

    [Fact]
    public void Pc_tolto_e_un_altro_con_un_indirizzo_diverso_non_e_un_rinomina()
    {
        var (doc, fisso, _) = Personalized();

        Assert.True(VpnFolder.Apply(doc, [Dev("NUOVO", "10.66.0.9"), Dev("PORTATILE", "10.66.0.4")]));

        Assert.DoesNotContain(fisso, doc.Connections);           // come prima: il PC non c'è più
        var nuovo = AutoOf(doc, "10.66.0.9");
        Assert.Equal(("NUOVO", "NUOVO", ""), (nuovo.AutoVpnDevice, nuovo.Name, nuovo.Username));
    }

    [Fact]
    public void Se_il_nome_nuovo_ha_gia_la_sua_connessione_quella_vecchia_non_ci_si_sposta()
    {
        var doc = new ConnectionsDocument();
        VpnFolder.Apply(doc, Before);
        var fisso = AutoOf(doc, "10.66.0.3");
        var portatile = AutoOf(doc, "10.66.0.4");

        // Il PC-FISSO non c'è più e all'indirizzo che aveva ora c'è il PORTATILE (che ha già la sua connessione).
        VpnFolder.Apply(doc, [Dev("PORTATILE", "10.66.0.3")]);

        Assert.DoesNotContain(fisso, doc.Connections);
        Assert.Equal("10.66.0.3", Assert.Single(doc.Connections, c => c.AutoVpnDevice is not null).Host);
        Assert.Same(portatile, doc.Connections.Single());
    }

    [Fact]
    public void Due_pc_allo_stesso_indirizzo_sono_ambigui_e_non_si_segue_nessuno()
    {
        var (doc, fisso, _) = Personalized();

        VpnFolder.Apply(doc, [Dev("UNO", "10.66.0.3"), Dev("DUE", "10.66.0.3/32"), Dev("PORTATILE", "10.66.0.4")]);

        Assert.DoesNotContain(fisso, doc.Connections);
    }

    [Fact]
    public void Le_gemelle_dello_stesso_pc_seguono_insieme_e_resta_quella_con_le_credenziali()
    {
        var doc = new ConnectionsDocument();
        VpnFolder.Apply(doc, Before);
        var stable = AutoOf(doc, "10.66.0.3");
        var twin = stable.Clone();
        twin.Id = Guid.NewGuid();
        twin.Username = "mario";
        twin.Password = "Segreta-1";
        doc.Connections.Add(twin);

        VpnFolder.Apply(doc, After);

        var only = Assert.Single(doc.Connections, c => c.AutoVpnDevice == "UFFICIO");
        Assert.Same(twin, only);
        Assert.Equal("mario", only.Username);
    }

    [Fact]
    public void Due_pc_dell_account_che_seguono_il_rinomina_restano_d_accordo_nella_sincronizzazione()
    {
        var (shared, fisso, _) = Personalized();
        var fp = new SyncFingerprints(new byte[32]);
        var baseHashes = fp.Of(shared);
        var mine = SyncMerge.Snapshot(shared);
        var other = SyncMerge.Snapshot(shared);

        VpnFolder.Apply(mine, After);   // questo PC
        VpnFolder.Apply(other, After);  // un altro PC dell'account, prima di sincronizzare
        SyncMerge.MergeInto(mine, other, baseHashes, fp);

        var c = Assert.Single(mine.Connections, x => x.AutoVpnDevice == "UFFICIO");
        Assert.Equal((fisso.Id, "UFFICIO", "mario"), (c.Id, c.Name, c.Username));
        Assert.Equal(2, mine.Connections.Count);
    }

    [Fact]
    public void Il_rinomina_arriva_agli_altri_pc_con_la_sincronizzazione_e_non_si_perde_niente()
    {
        var (mine, fisso, _) = Personalized();
        var fp = new SyncFingerprints(new byte[32]);
        var baseHashes = fp.Of(mine);
        var other = SyncMerge.Snapshot(mine);

        VpnFolder.Apply(mine, After);
        Assert.True(SyncMerge.MergeInto(other, SyncMerge.Snapshot(mine), baseHashes, fp));
        Assert.False(VpnFolder.Apply(other, After)); // l'altro PC trova già tutto a posto

        var c = Assert.Single(other.Connections, x => x.AutoVpnDevice == "UFFICIO");
        Assert.Equal((fisso.Id, "UFFICIO", "mario", "Segreta-1"), (c.Id, c.Name, c.Username, c.Password));
    }

    // --- Rinomina sul server fatto da questo PC (Plancia, PC del proprio account) ---

    [Fact]
    public void Dopo_il_rinomina_sul_server_la_connessione_prende_il_nome_nuovo_e_tiene_tutto_il_resto()
    {
        var (doc, fisso, profileId) = Personalized();
        VpnFolder.Rename(doc, "PC-FISSO", "Fisso", "10.66.0.3"); // un nome scelto prima, solo per l'account
        var id = fisso.Id;

        Assert.True(VpnFolder.RenameDevice(doc, "pc-fisso", " UFFICIO ", "10.66.0.3/32"));

        Assert.Equal((id, "UFFICIO", "UFFICIO", "10.66.0.3"), (fisso.Id, fisso.AutoVpnDevice, fisso.Name, fisso.Host));
        Assert.Equal(("mario", (Guid?)profileId, 3390), (fisso.Username, fisso.CredentialProfileId, fisso.Port));
        Assert.Empty(VpnFolder.CustomNames(doc)); // il nome nuovo è quello del PC per tutti
        Assert.False(VpnFolder.RenameDevice(doc, "PC-FISSO", "UFFICIO", "10.66.0.3")); // già fatto
        Assert.False(VpnFolder.Apply(doc, After)); // il giro della cartella col nome nuovo non cambia niente
        Assert.Equal(2, doc.Connections.Count);
    }

    [Fact]
    public void Rinomina_sul_server_senza_connessione_nella_cartella_non_crea_niente()
    {
        var doc = new ConnectionsDocument();
        doc.Connections.Add(new RdpConnection { Name = "PC-FISSO", Host = "10.66.0.3" }); // dell'utente: non si tocca
        Assert.False(VpnFolder.RenameDevice(doc, "PC-FISSO", "UFFICIO", "10.66.0.3"));
        Assert.Equal("PC-FISSO", doc.Connections.Single().Name);
        Assert.False(VpnFolder.RenameDevice(doc, "", "UFFICIO"));
        Assert.False(VpnFolder.RenameDevice(doc, "PC-FISSO", " "));
    }
}
