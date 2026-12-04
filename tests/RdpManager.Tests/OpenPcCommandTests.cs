using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using RdpManager.Core;

namespace RdpManager.Tests;

/// <summary>«--apri-pc &lt;nome&gt; &lt;indirizzo&gt;» (Desktop remoto dalla plancia di marshmelloVPN): argomenti, controllo dei valori.</summary>
public class OpenPcCommandTests
{
    [Fact]
    public void Apri_pc_letto_dalla_riga_di_comando()
    {
        Assert.True(OpenPcCommand.TryParse(["--apri-pc", "PC-FISSO", "10.66.0.3"], out var name, out var address));
        Assert.Equal("PC-FISSO", name);
        Assert.Equal("10.66.0.3", address);
    }

    [Fact]
    public void Apri_pc_in_qualsiasi_posizione_e_senza_badare_alle_maiuscole()
    {
        Assert.True(OpenPcCommand.TryParse(["--dati", "prova.json", "--APRI-PC", "  Casa  ", " pc-casa.lan "], out var name, out var address));
        Assert.Equal("Casa", name);
        Assert.Equal("pc-casa.lan", address);
        Assert.True(OpenPcCommand.IsPresent(["x", "--Apri-Pc"]));
        Assert.False(OpenPcCommand.IsPresent(["--dati", "x"]));
    }

    [Theory]
    [InlineData]
    [InlineData("--apri-pc")]
    [InlineData("--apri-pc", "PC-FISSO")]
    [InlineData("PC-FISSO", "10.66.0.3")]
    [InlineData("--apri-pc", "PC-FISSO", "10.66.0.300")]
    public void Apri_pc_senza_valori_validi_non_vale(params string[] args)
    {
        Assert.False(OpenPcCommand.TryParse(args, out var name, out var address));
        Assert.Equal("", name);
        Assert.Equal("", address);
    }

    [Fact]
    public void Argomenti_nulli_non_valgono() => Assert.False(OpenPcCommand.TryParse(null, out _, out _));

    [Theory]
    [InlineData("10.66.0.3")]
    [InlineData("0.0.0.0")]
    [InlineData("255.255.255.255")]
    [InlineData("pc-fisso")]
    [InlineData("PC-FISSO.ufficio.lan")]
    [InlineData("pc1")]
    [InlineData("1pc")]
    public void Indirizzi_validi(string address) => Assert.True(OpenPcCommand.IsValidAddress(address));

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("10.66.0.300")]
    [InlineData("10.66.0")]
    [InlineData("1.2.3.4.5")]
    [InlineData("010.66.0.3")]
    [InlineData("10.66.0.3:3389")]
    [InlineData("pc fisso")]
    [InlineData("pc_fisso")]
    [InlineData("-pc")]
    [InlineData("pc-")]
    [InlineData("a..b")]
    [InlineData(".pc")]
    [InlineData("pc.")]
    [InlineData("http://pc")]
    [InlineData(@"\\server")]
    [InlineData("10.66.0.3;calc")]
    [InlineData("fe80::1")]
    [InlineData("pc.123")]
    public void Indirizzi_non_validi(string address) => Assert.False(OpenPcCommand.IsValidAddress(address));

    [Fact]
    public void Indirizzo_troppo_lungo_o_parte_troppo_lunga()
    {
        Assert.False(OpenPcCommand.IsValidAddress(new string('a', 64)));
        Assert.True(OpenPcCommand.IsValidAddress(new string('a', 63)));
        var long254 = string.Join('.', Enumerable.Repeat(new string('a', 50), 5)) + ".abc"; // 258 caratteri
        Assert.False(OpenPcCommand.IsValidAddress(long254));
    }

    [Fact]
    public void Nome_vuoto_diventa_l_indirizzo_e_quello_troppo_lungo_si_rifiuta()
    {
        Assert.True(OpenPcCommand.TryValidate("   ", "10.66.0.3", out var name, out _));
        Assert.Equal("10.66.0.3", name);
        Assert.True(OpenPcCommand.TryValidate(new string('n', OpenPcCommand.MaxNameLength), "10.66.0.3", out name, out _));
        Assert.Equal(200, name.Length);
        Assert.False(OpenPcCommand.TryValidate(new string('n', OpenPcCommand.MaxNameLength + 1), "10.66.0.3", out _, out _));
        Assert.True(OpenPcCommand.TryValidate(null, "pc-casa", out name, out _));
        Assert.Equal("pc-casa", name);
    }

    [Fact]
    public void Nome_senza_caratteri_di_controllo()
    {
        Assert.True(OpenPcCommand.TryValidate("PC\nFISSO\t", "10.66.0.3", out var name, out _));
        Assert.Equal("PC FISSO", name);
    }
}

/// <summary>Messaggi della pipe dei comandi: una riga JSON per richiesta, controllata come la riga di comando.</summary>
public class CommandPipeMessageTests
{
    [Fact]
    public void Richiesta_scritta_come_una_riga_json()
    {
        Assert.Equal("""{"comando":"apri-pc","nome":"PC-FISSO","indirizzo":"10.66.0.3"}""",
            CommandPipeMessage.Serialize(new OpenPcRequest("PC-FISSO", "10.66.0.3")));
    }

    [Fact]
    public void Andata_e_ritorno_con_accenti_virgolette_e_a_capo()
    {
        var line = CommandPipeMessage.Serialize(new OpenPcRequest("Ufficio \"Nord\" è\nqui", "pc-nord.lan"));
        Assert.DoesNotContain('\n', line); // resta una riga sola
        Assert.True(CommandPipeMessage.TryParse(line, out var request));
        Assert.Equal("Ufficio \"Nord\" è qui", request.Name);
        Assert.Equal("pc-nord.lan", request.Address);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("apri-pc PC-FISSO 10.66.0.3")]
    [InlineData("[]")]
    [InlineData("\"apri-pc\"")]
    [InlineData("""{"comando":"chiudi","nome":"PC","indirizzo":"10.66.0.3"}""")]
    [InlineData("""{"comando":"APRI-PC","nome":"PC","indirizzo":"10.66.0.3"}""")]
    [InlineData("""{"comando":"apri-pc","nome":"PC"}""")]
    [InlineData("""{"comando":"apri-pc","indirizzo":"10.66.0.3"}""")]
    [InlineData("""{"comando":"apri-pc","nome":"PC","indirizzo":1066}""")]
    [InlineData("""{"comando":"apri-pc","nome":null,"indirizzo":"10.66.0.3"}""")]
    [InlineData("""{"comando":"apri-pc","nome":"PC","indirizzo":"10.66.0.3; del *"}""")]
    [InlineData("{\"comando\":\"apri-pc\",\"nome\":\"PC\",\"indirizzo\":\"10.66.0.3\"")]
    [InlineData("""{"comando":"apri-pc","nome":"PC","indirizzo":"10.66.0.3","x":[[[[[1]]]]]}""")]
    public void Righe_non_valide_rifiutate(string? line)
    {
        Assert.False(CommandPipeMessage.TryParse(line, out var request));
        Assert.Equal("", request.Address);
    }

    [Fact]
    public void Nome_troppo_lungo_e_riga_troppo_lunga_rifiutati()
    {
        var longName = CommandPipeMessage.Serialize(new OpenPcRequest(new string('n', OpenPcCommand.MaxNameLength + 1), "10.66.0.3"));
        Assert.False(CommandPipeMessage.TryParse(longName, out _));
        var huge = "{\"comando\":\"apri-pc\",\"nome\":\"PC\",\"indirizzo\":\"10.66.0.3\",\"riempitivo\":\"" + new string('x', 5000) + "\"}";
        Assert.False(CommandPipeMessage.TryParse(huge, out _));
    }

    [Fact]
    public void Nome_della_pipe_con_utente_e_sessione()
    {
        Assert.Equal("RdpManager.Comandi.S-1-5-21-1-2-3-1001.2", CommandPipeMessage.PipeName("S-1-5-21-1-2-3-1001", 2));
        using var identity = WindowsIdentity.GetCurrent();
        using var self = Process.GetCurrentProcess();
        Assert.Equal($"RdpManager.Comandi.{identity.User!.Value}.{self.SessionId}", CommandPipe.DefaultName());
    }

    [Fact]
    public async Task Lettura_di_una_riga_con_limite()
    {
        static MemoryStream Bytes(string s) => new(Encoding.UTF8.GetBytes(s));
        Assert.Equal("ok", await CommandPipeServer.ReadLineAsync(Bytes("ok\r\naltro"), CancellationToken.None));
        Assert.Null(await CommandPipeServer.ReadLineAsync(Bytes("senza a capo"), CancellationToken.None));
        var exact = new string('a', CommandPipeMessage.MaxLineBytes);
        Assert.Equal(exact, await CommandPipeServer.ReadLineAsync(Bytes(exact + "\n"), CancellationToken.None));
        Assert.Null(await CommandPipeServer.ReadLineAsync(Bytes(exact + "a\n"), CancellationToken.None));
    }
}

/// <summary>
/// Pipe dei comandi vera, con un nome di prova unico (mai quello di un RdpManager aperto): consegna, istanza unica,
/// richieste rifiutate, nessuna attesa quando non c'è nessuno in ascolto.
/// </summary>
public class CommandPipeTests
{
    private static string UniqueName() => "RdpManager.Comandi.Prova." + Guid.NewGuid().ToString("N");

    [Fact]
    public void Giro_completo_consegna_le_richieste_anche_di_fila()
    {
        var name = UniqueName();
        var received = new ConcurrentQueue<OpenPcRequest>();
        using var server = CommandPipeServer.TryStart(name, received.Enqueue);
        Assert.NotNull(server);

        Assert.True(CommandPipe.TrySend(name, new OpenPcRequest("PC-FISSO", "10.66.0.3")));
        Assert.True(CommandPipe.TrySend(name, new OpenPcRequest("Casa", "pc-casa.lan")));

        Assert.Equal([new OpenPcRequest("PC-FISSO", "10.66.0.3"), new OpenPcRequest("Casa", "pc-casa.lan")], received.ToArray());
    }

    [Fact]
    public void Seconda_istanza_non_ascolta_se_la_pipe_e_occupata_e_dopo_la_chiusura_si()
    {
        var name = UniqueName();
        var first = CommandPipeServer.TryStart(name, _ => { });
        Assert.NotNull(first);
        Assert.Null(CommandPipeServer.TryStart(name, _ => { }));
        first.Dispose();

        using var again = CommandPipeServer.TryStart(name, _ => { });
        Assert.NotNull(again);
    }

    [Fact]
    public void Senza_istanza_aperta_l_inoltro_fallisce_subito()
    {
        var sw = Stopwatch.StartNew();
        Assert.False(CommandPipe.TrySend(UniqueName(), new OpenPcRequest("PC", "10.66.0.3")));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Doveva rispondere subito, ci ha messo {sw.Elapsed}");
    }

    [Fact]
    public async Task Richiesta_non_valida_risponde_errore_e_non_arriva_all_interfaccia()
    {
        var name = UniqueName();
        var received = new ConcurrentQueue<OpenPcRequest>();
        using var server = CommandPipeServer.TryStart(name, received.Enqueue);
        Assert.NotNull(server);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await using (var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await pipe.ConnectAsync(cts.Token);
            await CommandPipeServer.WriteLineAsync(pipe, """{"comando":"apri-pc","nome":"PC","indirizzo":"10.66.0.3 & calc"}""", cts.Token);
            Assert.Equal(CommandPipeMessage.ReplyError, await CommandPipeServer.ReadLineAsync(pipe, cts.Token));
        }
        Assert.Empty(received);

        // Il server continua ad ascoltare dopo un client sbagliato.
        Assert.True(CommandPipe.TrySend(name, new OpenPcRequest("PC", "10.66.0.3")));
        Assert.Single(received);
    }

    [Fact]
    public void Interfaccia_gia_chiusa_risponde_errore()
    {
        var name = UniqueName();
        using var server = CommandPipeServer.TryStart(name, _ => throw new InvalidOperationException("finestra chiusa"));
        Assert.NotNull(server);

        Assert.False(CommandPipe.TrySend(name, new OpenPcRequest("PC", "10.66.0.3")));
    }
}
