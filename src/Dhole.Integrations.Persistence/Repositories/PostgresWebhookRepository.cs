using System.Data;
using Dhole.Integrations.Application.Features.Webhooks;
using Dhole.Integrations.Domain.Webhooks;
using Npgsql;
namespace Dhole.Integrations.Persistence.Repositories;
public sealed class PostgresWebhookRepository(NpgsqlDataSource db) : IWebhookReceiptStore, ISubscriptionReader
{
    public async Task<Subscription?> FindOAuthAsync(Guid id, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("SELECT id,provider,product,enabled FROM integrations.subscriptions WHERE id=@id AND auth_method='oauth2'");
        cmd.Parameters.AddWithValue("id",id);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new Subscription(reader.GetGuid(0),reader.GetString(1),reader.GetString(2),reader.GetBoolean(3)) : null;
    }
    public async Task<ReceiptResult> SaveAsync(Receipt receipt, CancellationToken cancellationToken)
    {
        await using var conn = await db.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted,cancellationToken);
        await using var cmd = new NpgsqlCommand("SELECT integrations.accept_receipt(@id,@sub,@key,@hash,@body,@at)",conn,tx);
        cmd.Parameters.AddWithValue("id",receipt.Id);
        cmd.Parameters.AddWithValue("sub",receipt.SubscriptionId);
        cmd.Parameters.AddWithValue("key",receipt.DeliveryKey);
        cmd.Parameters.AddWithValue("hash",receipt.PayloadSha256);
        cmd.Parameters.AddWithValue("body",receipt.Payload);
        cmd.Parameters.AddWithValue("at",receipt.ReceivedAt);
        var result = (string?)await cmd.ExecuteScalarAsync(cancellationToken);
        var outcome = result switch { "accepted" => ReceiptResult.Accepted, "duplicate" => ReceiptResult.Duplicate, "conflict" => ReceiptResult.Conflict, _ => throw new InvalidOperationException("Unexpected receipt result") };
        await tx.CommitAsync(cancellationToken);
        return outcome;
    }
}
