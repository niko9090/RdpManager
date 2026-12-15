using System.Text.RegularExpressions;

namespace RdpmSync.Tests;

/// <summary>
/// Le variabili che si scrivono nel .env arrivano al contenitore solo se docker-compose.yml le passa.
/// </summary>
public class DockerComposeTests
{
    private static string ServerDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "server", "rdpm-sync");
            if (File.Exists(Path.Combine(candidate, "docker-compose.yml"))) return candidate;
        }
        throw new DirectoryNotFoundException("server/rdpm-sync non trovata");
    }

    private static string Read(string name) => File.ReadAllText(Path.Combine(ServerDir(), name));

    [Theory]
    [InlineData("RDPM_SYNC_WEB_ADMINS")]
    [InlineData("RDPM_SYNC_VPN_EXPIRY_DAYS")]
    [InlineData("RDPM_VPN_RELAY_TARGET")]
    [InlineData("RDPM_VPN_LAN_ENDPOINT")]
    public void Il_compose_passa_la_variabile_e_l_esempio_la_elenca(string name)
    {
        Assert.Matches(new Regex("^ +" + name + @": \$\{" + name + ":-", RegexOptions.Multiline), Read("docker-compose.yml"));
        Assert.Matches(new Regex("^" + name + "=", RegexOptions.Multiline), Read(".env.example"));
    }

    [Fact]
    public void L_esempio_non_fa_amministratore_nessuno()
    {
        var env = Read(".env.example");
        Assert.Matches(new Regex(@"^RDPM_SYNC_WEB_ADMINS=\r?$", RegexOptions.Multiline), env);
        Assert.Contains("# Esempio: RDPM_SYNC_WEB_ADMINS=utente@example.com", env);
    }

    /// <summary>Il nome dell'immagine dice la versione che c'è dentro: quella del progetto, non una vecchia.</summary>
    [Fact]
    public void L_immagine_ha_la_versione_del_progetto()
    {
        var version = Regex.Match(Read("RdpmSync.csproj"), "<Version>([^<]+)</Version>").Groups[1].Value;
        Assert.NotEmpty(version);
        Assert.Matches(new Regex(@"^    image: rdpm-sync:" + Regex.Escape(version) + @"\r?$", RegexOptions.Multiline), Read("docker-compose.yml"));
    }
}
