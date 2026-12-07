using System.Security.Cryptography;
using System.Text.Json;
using Dhole.Integrations.Infrastructure.Security;
using Npgsql;

namespace Dhole.Integrations.Api.Endpoints;

internal static class CarrierCredentialStore
{
    private const string KeyPath = "/run/dhole-carrier-keys/master.key";
    internal sealed record Credentials(string ClientId, string ClientSecret, string[]? CustomerCodes = null);
    internal sealed record Entry(long Revision, byte[] Envelope, string KeyId, DateTime UpdatedAt);
    internal static byte[]? ReadKey()
    {
        try
        {
            using var file = File.OpenRead(KeyPath);
            if (file.Length != 32) return null;
            var key = new byte[32];
            try { file.ReadExactly(key); return key; }
            catch { CryptographicOperations.ZeroMemory(key); throw; }
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
    internal static string KeyId(byte[] key) => Convert.ToHexString(SHA256.HashData(key));
    private static string Context(IWebHostEnvironment env, string provider, long revision) =>
        "dhole-carrier:v1:" + env.EnvironmentName + ":" + provider + ":" + revision.ToString(System.Globalization.CultureInfo.InvariantCulture);

    internal static async Task<Entry?> ReadAsync(NpgsqlDataSource db, string provider, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("""
            SELECT revision, encrypted_credentials, key_id, updated_at
            FROM integrations.carrier_credentials WHERE provider=@provider
            """);
        cmd.Parameters.AddWithValue("provider", provider);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new Entry(reader.GetInt64(0), reader.GetFieldValue<byte[]>(1),
            reader.GetString(2), reader.GetDateTime(3)) : null;
    }

    internal static Credentials Decrypt(Entry entry, byte[] key, IWebHostEnvironment env, string provider)
    {
        if (!string.Equals(entry.KeyId, KeyId(key), StringComparison.Ordinal))
            throw new CryptographicException("Credential key unavailable.");
        var plaintext = CarrierCredentialCipher.Decrypt(key, Context(env, provider, entry.Revision), entry.Envelope);
        try { return JsonSerializer.Deserialize<Credentials>(plaintext) ?? throw new CryptographicException("Invalid credential."); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    internal static async Task<long?> SaveAsync(NpgsqlDataSource db, IWebHostEnvironment env, byte[] key,
        string provider, Credentials credentials, long expectedRevision, string actor, CancellationToken ct)
    {
        var next = checked(expectedRevision + 1);
        var plain = JsonSerializer.SerializeToUtf8Bytes(credentials);
        byte[] envelope;
        try { envelope = CarrierCredentialCipher.Encrypt(key, Context(env, provider, next), plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var cmd = new NpgsqlCommand(expectedRevision == 0 ? """
            INSERT INTO integrations.carrier_credentials(provider, revision, encrypted_credentials, key_id)
            VALUES (@provider, @next, @envelope, @keyId)
            ON CONFLICT (provider) DO NOTHING RETURNING revision
            """ : """
            UPDATE integrations.carrier_credentials SET revision=@next, encrypted_credentials=@envelope,
                key_id=@keyId, updated_at=clock_timestamp()
            WHERE provider=@provider AND revision=@expected RETURNING revision
            """, conn, tx);
        cmd.Parameters.AddWithValue("provider", provider);
        cmd.Parameters.AddWithValue("next", next);
        cmd.Parameters.AddWithValue("envelope", envelope);
        cmd.Parameters.AddWithValue("keyId", KeyId(key));
        if (expectedRevision != 0) cmd.Parameters.AddWithValue("expected", expectedRevision);
        if (await cmd.ExecuteScalarAsync(ct) is not long revision) return null;
        await using var audit = new NpgsqlCommand("""
            INSERT INTO integrations.carrier_credential_audit(provider, revision, actor)
            VALUES (@provider, @revision, @actor)
            """, conn, tx);
        audit.Parameters.AddWithValue("provider", provider);
        audit.Parameters.AddWithValue("revision", revision);
        audit.Parameters.AddWithValue("actor", actor);
        await audit.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return revision;
    }
}
