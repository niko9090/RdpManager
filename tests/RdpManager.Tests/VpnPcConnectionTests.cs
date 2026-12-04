using RdpManager.Core;

namespace RdpManager.Tests;

/// <summary>
/// «Desktop remoto» dalla plancia di marshmelloVPN: quale connessione salvata si apre per un PC della VPN (per indirizzo,
/// nome DNS della VPN, nome del PC o nome della connessione), con le credenziali, senza mai toccare il documento.
/// </summary>
public class VpnPcConnectionTests
{
    private const string Pc = "PC-FISSO";
    private const string Ip = "10.66.0.3";

    private static RdpConnection Conn(string host, string name = "", string user = "", string? password = null, Guid? profile = null,
        string? autoVpn = null) =>
        new() { Name = name, Host = host, Username = user, Password = password, CredentialProfileId = profile, AutoVpnDevice = autoVpn };

    private static RdpConnection WithCredentials(string host, string name = "") => Conn(host, name, "mario", "Segreta-1");

    [Fact]
    public void Nessuna_connessione_del_pc_restituisce_null()
    {
        Assert.Null(VpnPcConnection.Find([], Pc, Ip));
        Assert.Null(VpnPcConnection.Find([WithCredentials("altro-pc"), WithCredentials("10.66.0.9"), WithCredentials("PC-FISSO2")], Pc, Ip));
    }

    [Fact]
    public void Regola_a_prima_la_connessione_della_cartella_marshmellovpn_con_l_indirizzo()
    {
        var mine = Conn(Ip, "Fisso");
        var auto = Conn(Ip, "Fisso (cartella)", autoVpn: Pc);
        var found = VpnPcConnection.Find([mine, auto], Pc, Ip);
        Assert.Same(auto, found); // l'originale, non una copia
    }

    [Fact]
    public void Regola_b_connessione_dell_utente_con_l_indirizzo_vpn_anche_con_la_maschera()
    {
        var mine = WithCredentials("10.66.0.3");
        Assert.Same(mine, VpnPcConnection.Find([WithCredentials("PC-FISSO"), mine], Pc, "10.66.0.3/32"));
    }

    [Fact]
    public void Regola_c_host_uguale_al_nome_dns_della_vpn()
    {
        var byDns = WithCredentials("pc-fisso.vpn");
        var byName = WithCredentials("PC-FISSO");
        var found = VpnPcConnection.Find([byName, byDns], Pc, Ip)!;
        Assert.Equal(VpnPcConnection.CopyId(byDns.Id, Ip), found.Id); // il nome DNS viene prima del nome semplice
        Assert.Equal(Ip, found.Host);
    }

    [Theory]
    [InlineData("PC FISSO", "pc-fisso.vpn")]
    [InlineData("PC-FISSO", "pc-fisso.vpn")]
    [InlineData("  Ufficio   Tecnico  ", "ufficio-tecnico.vpn")]
    [InlineData("Però_Città.2", "pero-citta-2.vpn")]
    [InlineData("--PC--1--", "pc-1.vpn")]
    [InlineData("___", "")]
    [InlineData("", "")]
    public void Nome_dns_della_vpn(string name, string expected)
    {
        Assert.Equal(expected, VpnPcConnection.DnsName(name));
    }

    [Fact]
    public void Nome_dns_al_massimo_63_caratteri_senza_trattino_finale()
    {
        var dns = VpnPcConnection.DnsName(new string('a', 62) + " b" + new string('c', 10));
        Assert.Equal(new string('a', 62) + ".vpn", dns); // tagliato a 63 («…a-») e tolto il trattino finale
        Assert.Equal(63, VpnPcConnection.DnsName(new string('x', 80)).Length - ".vpn".Length);
    }

    [Fact]
    public void Regola_c_pc_con_lo_spazio_nel_nome()
    {
        var c = WithCredentials("pc-fisso.vpn");
        Assert.Equal(Ip, VpnPcConnection.Find([c], "PC FISSO", Ip)!.Host);
    }

    [Theory]
    [InlineData("PC-FISSO")]
    [InlineData("pc-fisso")]
    [InlineData("PC-FISSO.lan")]
    [InlineData("pc-fisso.casa.local")]
    public void Regola_d_host_col_nome_del_pc_anche_con_il_dominio(string host)
    {
        var c = WithCredentials(host);
        var found = VpnPcConnection.Find([c], Pc, Ip);
        Assert.NotNull(found);
        Assert.Equal(Ip, found!.Host);
        Assert.Equal("mario", found.Username);
    }

    [Theory]
    [InlineData("PC-FISSO2")]
    [InlineData("PC-FISSO2.lan")]
    [InlineData("PC-FISSO-VECCHIO")]
    [InlineData("ALTRO.PC-FISSO")]
    public void Regola_d_un_altro_pc_con_un_nome_che_comincia_uguale_non_vale(string host)
    {
        Assert.Null(VpnPcConnection.Find([WithCredentials(host)], Pc, Ip));
    }

    [Theory]
    [InlineData("PC-FISSO")]
    [InlineData("pc-fisso")]
    [InlineData(" PC-FISSO ")]
    public void Regola_e_nome_della_connessione_uguale_al_nome_del_pc(string name)
    {
        var c = WithCredentials("192.168.1.20", name); // salvata con l'IP di casa
        var found = VpnPcConnection.Find([c], Pc, Ip)!;
        Assert.Equal(Ip, found.Host);
        Assert.Equal("Segreta-1", found.Password);
    }

    [Fact]
    public void Regola_e_vale_anche_il_nome_mostrato_di_una_connessione_senza_nome()
    {
        // Senza nome la connessione si vede col suo host: «PC-FISSO» (che vale già per la regola d).
        var c = WithCredentials("PC-FISSO");
        Assert.Equal("PC-FISSO", VpnPcConnection.Find([c], Pc, Ip)!.Name); // la copia tiene il nome con cui l'utente la conosce
    }

    [Fact]
    public void Fra_i_candidati_vince_il_primo_con_le_credenziali_anche_se_meno_preferito()
    {
        var byIpNoCredentials = Conn(Ip, "Fisso");
        var byNameWithCredentials = WithCredentials("PC-FISSO.lan");
        var found = VpnPcConnection.Find([byIpNoCredentials, byNameWithCredentials], Pc, Ip)!;
        Assert.Equal(VpnPcConnection.CopyId(byNameWithCredentials.Id, Ip), found.Id);
        Assert.Equal("mario", found.Username);
    }

    [Fact]
    public void A_parita_di_preferenza_vale_l_ordine_nel_documento()
    {
        var first = WithCredentials("PC-FISSO");
        var second = WithCredentials("pc-fisso.lan");
        Assert.Equal(VpnPcConnection.CopyId(first.Id, Ip), VpnPcConnection.Find([first, second], Pc, Ip)!.Id);
        Assert.Equal(VpnPcConnection.CopyId(second.Id, Ip), VpnPcConnection.Find([second, first], Pc, Ip)!.Id);
    }

    [Fact]
    public void Credenziali_vuol_dire_profilo_oppure_utente_e_password()
    {
        var userOnly = Conn("PC-FISSO", user: "mario");                    // senza password: non basta
        var passwordOnly = Conn("PC-FISSO.lan", password: "x");             // senza utente: non basta
        var profile = Conn("pc-fisso.casa", profile: Guid.NewGuid());       // il profilo basta
        Assert.Equal(VpnPcConnection.CopyId(profile.Id, Ip), VpnPcConnection.Find([userOnly, passwordOnly, profile], Pc, Ip)!.Id);

        var protectedPassword = new RdpConnection { Host = "pc-fisso.x", Username = "mario", ProtectedPassword = "cGFzcw==" };
        Assert.Equal(VpnPcConnection.CopyId(protectedPassword.Id, Ip), VpnPcConnection.Find([userOnly, protectedPassword], Pc, Ip)!.Id);
    }

    [Fact]
    public void Senza_nessuno_con_le_credenziali_si_prende_il_primo_candidato()
    {
        var byIp = Conn(Ip, "Fisso");
        var byName = Conn("PC-FISSO", user: "mario");
        Assert.Same(byIp, VpnPcConnection.Find([byName, byIp], Pc, Ip));
    }

    [Fact]
    public void Trovata_per_nome_si_apre_una_copia_diretta_verso_l_indirizzo_vpn()
    {
        var profileId = Guid.NewGuid();
        var saved = new RdpConnection
        {
            Name = "Fisso in ufficio", Host = "PC-FISSO.lan", Port = 3390, Username = "mario", Domain = "CASA",
            Password = "Segreta-1", CredentialProfileId = profileId, UseGateway = true, GatewayHost = "gw.example.com",
            RedirectDrives = true, DesktopWidth = 1280, MonitorMode = MonitorMode.All, Group = "Casa",
        };
        var doc = new List<RdpConnection> { saved };

        var copy = VpnPcConnection.Find(doc, Pc, Ip)!;

        Assert.NotSame(saved, copy);
        Assert.Equal(Ip, copy.Host);
        Assert.False(copy.UseGateway);
        Assert.Equal("", copy.GatewayHost);
        Assert.Null(copy.AutoVpnDevice);
        Assert.Equal((3390, "mario", "CASA", "Segreta-1", (Guid?)profileId), (copy.Port, copy.Username, copy.Domain, copy.Password, copy.CredentialProfileId));
        Assert.True(copy.RedirectDrives);
        Assert.Equal(1280, copy.DesktopWidth);
        Assert.Equal(MonitorMode.All, copy.MonitorMode);
        Assert.Equal("Fisso in ufficio", copy.Name);

        // Il documento non cambia.
        Assert.Single(doc);
        Assert.Equal("PC-FISSO.lan", saved.Host);
        Assert.True(saved.UseGateway);
        Assert.Equal("gw.example.com", saved.GatewayHost);
    }

    [Fact]
    public void La_copia_ha_sempre_lo_stesso_id_per_la_stessa_connessione_e_lo_stesso_indirizzo()
    {
        var saved = WithCredentials("PC-FISSO");
        var first = VpnPcConnection.Find([saved], Pc, Ip)!;
        var again = VpnPcConnection.Find([saved], Pc, Ip + "/32")!;
        Assert.Equal(first.Id, again.Id);
        Assert.NotEqual(saved.Id, first.Id);
        Assert.NotEqual(first.Id, VpnPcConnection.Find([saved], Pc, "10.66.0.4")!.Id); // altro indirizzo, altra copia
        Assert.NotEqual(first.Id, VpnPcConnection.Find([WithCredentials("PC-FISSO")], Pc, Ip)!.Id); // altra connessione
    }

    [Fact]
    public void Una_connessione_della_cartella_di_un_altro_pc_non_vale_per_nome()
    {
        // L'utente ha chiamato «PC-FISSO» la connessione automatica di un altro PC: non è questo PC.
        var otherAuto = new RdpConnection { Name = "PC-FISSO", Host = "10.66.0.9", Username = "mario", Password = "x", AutoVpnDevice = "PORTATILE" };
        Assert.Null(VpnPcConnection.Find([otherAuto], Pc, Ip));

        // Quella dello stesso PC rimasta col vecchio indirizzo invece sì (copia verso l'indirizzo nuovo).
        var sameAuto = new RdpConnection { Name = "PC-FISSO", Host = "10.66.0.8", Username = "mario", Password = "x", AutoVpnDevice = Pc };
        Assert.Equal(Ip, VpnPcConnection.Find([otherAuto, sameAuto], Pc, Ip)!.Host);
    }

    [Fact]
    public void Un_ip_non_si_accorcia_come_un_nome_con_dominio()
    {
        Assert.Null(VpnPcConnection.Find([WithCredentials("10.66.0.30")], "10", Ip));
    }
}
