using System.Security.Cryptography;
using System.Text;

namespace Dhole.Integrations.Infrastructure.Security;

public static class CarrierCredentialCipher
{
    public static byte[] Encrypt(byte[] key, string context, byte[] plaintext)
    {
        if (key.Length != 32) throw new CryptographicException("Invalid encryption key.");
        var result = new byte[29 + plaintext.Length];
        result[0] = 1;
        RandomNumberGenerator.Fill(result.AsSpan(1, 12));
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(result.AsSpan(1, 12), plaintext, result.AsSpan(29), result.AsSpan(13, 16), Encoding.UTF8.GetBytes(context));
        return result;
    }

    public static byte[] Decrypt(byte[] key, string context, byte[] envelope)
    {
        if (key.Length != 32 || envelope.Length < 30 || envelope[0] != 1)
            throw new CryptographicException("Invalid encrypted credential.");
        var plaintext = new byte[envelope.Length - 29];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(envelope.AsSpan(1, 12), envelope.AsSpan(29), envelope.AsSpan(13, 16), plaintext, Encoding.UTF8.GetBytes(context));
            return plaintext;
        }
        catch { CryptographicOperations.ZeroMemory(plaintext); throw; }
    }
}
