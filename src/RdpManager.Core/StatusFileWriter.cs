namespace RdpManager.Core;

/// <summary>
/// Scrittura del file di stato del servizio della VPN integrata (stato.txt), che RdpManager legge mentre il servizio lo
/// riscrive ogni 2 secondi: finestra della VPN e, dalla 1.21.0, il controllo del passaggio a marshmelloVPN ogni 15 minuti.
/// Si scrive un file accanto e lo si mette al posto del vecchio, ma Windows non lascia sostituire un file che un altro
/// processo ha aperto in quel momento, nemmeno se lo ha aperto condividendo l'eliminazione: «Accesso negato». Prima
/// quell'errore usciva dal ciclo del servizio, che si fermava e spegneva la VPN (stesso difetto visto in marshmelloVPN il
/// 04/12/2026). Qui si riprova qualche volta (le letture durano pochi millisecondi) e, se non va, si salta questo
/// aggiornamento: il prossimo arriva dopo 2 secondi. Non lancia mai.
/// </summary>
public static class StatusFileWriter
{
    public const int DefaultAttempts = 5;
    public static readonly TimeSpan DefaultDelay = TimeSpan.FromMilliseconds(40);

    /// <summary>Vero se il file contiene ora <paramref name="text"/>; falso se questa volta non si è potuto scrivere.</summary>
    public static bool TryWrite(string path, string text, int attempts = DefaultAttempts, TimeSpan? delay = null)
    {
        var tmp = path + ".tmp";
        try
        {
            File.WriteAllText(tmp, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        for (int i = 1; ; i++)
        {
            try
            {
                File.Move(tmp, path, overwrite: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (i >= attempts)
                    return false;
                Thread.Sleep(delay ?? DefaultDelay);
            }
        }
    }
}
