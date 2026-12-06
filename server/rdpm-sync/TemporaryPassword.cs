using System.Security.Cryptography;

namespace RdpmSync;

/// <summary>Password provvisoria da dettare a voce: 4 gruppi di 4 caratteri senza simboli ambigui (niente 0/o, 1/l/i).</summary>
public static class TemporaryPassword
{
    private const string Alphabet = "abcdefghjkmnpqrstuvwxyz23456789";

    public static string New()
    {
        var chars = new char[19];
        for (int i = 0; i < chars.Length; i++)
            chars[i] = i % 5 == 4 ? '-' : Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(chars);
    }
}
