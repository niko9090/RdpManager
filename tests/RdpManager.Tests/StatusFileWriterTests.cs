using RdpManager.Core;

namespace RdpManager.Tests;

/// <summary>
/// Il servizio della VPN integrata si fermava (VPN spenta) se RdpManager leggeva stato.txt proprio mentre lo sostituiva:
/// Windows rifiuta la sostituzione di un file aperto con «Accesso negato». Ora si riprova e, se serve, si salta un giro.
/// </summary>
public sealed class StatusFileWriterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "RdpManagerStato-" + Guid.NewGuid().ToString("N"));
    private string StatusPath => Path.Combine(_dir, "stato.txt");

    public StatusFileWriterTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    [Theory]
    [InlineData(FileShare.Read)]                         // come File.ReadAllText (finestra della VPN, controllo del passaggio)
    [InlineData(FileShare.ReadWrite | FileShare.Delete)] // anche condividendo tutto Windows rifiuta la sostituzione
    public void LettoreConIlFileAperto_NonFaCadereIlServizio_SiSaltaUnGiro(FileShare share)
    {
        File.WriteAllText(StatusPath, "vecchio");
        using (new FileStream(StatusPath, FileMode.Open, FileAccess.Read, share))
        {
            var ex = Record.Exception(() => Assert.False(StatusFileWriter.TryWrite(StatusPath, "nuovo", attempts: 3, TimeSpan.FromMilliseconds(5))));
            Assert.Null(ex);
        }
        Assert.Equal("vecchio", File.ReadAllText(StatusPath));
        Assert.True(StatusFileWriter.TryWrite(StatusPath, "nuovo"));
        Assert.Equal("nuovo", File.ReadAllText(StatusPath));
    }

    [Fact]
    public void LetturaBreve_SiRiprova_ELaScritturaRiesce()
    {
        File.WriteAllText(StatusPath, "vecchio");
        var reader = new FileStream(StatusPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var retries = new List<int>();
        // Il primo tentativo trova il file aperto; prima del secondo il lettore lo chiude (come una lettura di pochi ms).
        Assert.True(StatusFileWriter.TryWrite(StatusPath, "nuovo", attempts: 3, waitBeforeRetry: failed => { retries.Add(failed); reader.Dispose(); }));
        Assert.Equal([1], retries);
        Assert.Equal("nuovo", File.ReadAllText(StatusPath));
    }

    [Fact]
    public void CartellaMancante_NonLancia()
    {
        Assert.False(StatusFileWriter.TryWrite(Path.Combine(_dir, "manca", "stato.txt"), "x"));
    }
}
