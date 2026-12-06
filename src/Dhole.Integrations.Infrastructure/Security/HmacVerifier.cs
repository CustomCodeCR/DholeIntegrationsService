using System.Security.Cryptography;
namespace Dhole.Integrations.Infrastructure.Security;

// Generic cryptographic primitive only. A provider adapter MUST define the precise
// signed bytes, signature encoding, timestamp format and replay policy separately.
public static class HmacVerifier
{
    public static bool VerifySha256(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> signedBytes,
        ReadOnlySpan<byte> suppliedSignature)
    {
        if (secret.Length < 32 || suppliedSignature.Length != 32) return false;
        Span<byte> expected = stackalloc byte[32];
        try
        {
            HMACSHA256.HashData(secret, signedBytes, expected);
            return CryptographicOperations.FixedTimeEquals(expected, suppliedSignature);
        }
        finally { CryptographicOperations.ZeroMemory(expected); }
    }
}
