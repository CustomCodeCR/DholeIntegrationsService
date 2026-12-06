using Npgsql;

namespace Dhole.Integrations.Api.Endpoints;

// Staff-only metadata. Never return raw payloads, hashes or credentials.
public static class WebhookManagementEndpoints
{
    public static void MapWebhookManagementEndpoints(this WebApplication app, bool ingressEnabled, string version)
    {
        var group = app.MapGroup("/api/integrations/webhooks").RequireAuthorization("WebhookStaffRead");
        group.MapGet("/status", () => Results.Ok(new { ingressEnabled, version }));
        group.MapGet("/subscriptions", async (NpgsqlDataSource db, int? page, int? pageSize, CancellationToken ct) =>
        {
            var (number, size, offset) = Normalize(page, pageSize);
            await using var conn = await db.OpenConnectionAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
            await using var count = new NpgsqlCommand("SELECT count(*) FROM integrations.subscriptions", conn, tx);
            var total = (long)(await count.ExecuteScalarAsync(ct))!;
            await using var cmd = new NpgsqlCommand("""
                SELECT id, provider, product, auth_method, enabled, created_at
                FROM integrations.subscriptions ORDER BY created_at DESC, id DESC LIMIT @size OFFSET @offset
                """, conn, tx);
            cmd.Parameters.AddWithValue("size", size); cmd.Parameters.AddWithValue("offset", offset);
            var items = new List<object>();
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    items.Add(new { id = reader.GetGuid(0), provider = reader.GetString(1), product = reader.GetString(2),
                        authMethod = reader.GetString(3), enabled = reader.GetBoolean(4), createdAt = reader.GetDateTime(5) });
            await tx.CommitAsync(ct);
            return Results.Ok(new { items, total, page = number, pageSize = size });
        });
        group.MapGet("/receipts", async (NpgsqlDataSource db, int? page, int? pageSize, CancellationToken ct) =>
        {
            var (number, size, offset) = Normalize(page, pageSize);
            await using var conn = await db.OpenConnectionAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
            await using var count = new NpgsqlCommand("SELECT count(*) FROM integrations.webhook_receipts", conn, tx);
            var total = (long)(await count.ExecuteScalarAsync(ct))!;
            await using var cmd = new NpgsqlCommand("""
                SELECT r.id, s.provider, s.product, r.received_at,
                  CASE WHEN o.dead_lettered_at IS NOT NULL THEN 'failed'
                       WHEN o.processed_at IS NOT NULL THEN 'published'
                       WHEN o.event_id IS NULL THEN 'missing' ELSE 'pending' END,
                  COALESCE(o.attempts, 0)
                FROM integrations.webhook_receipts r
                JOIN integrations.subscriptions s ON s.id=r.subscription_id
                LEFT JOIN integrations.outbox o ON o.receipt_id=r.id
                ORDER BY r.received_at DESC, r.id DESC LIMIT @size OFFSET @offset
                """, conn, tx);
            cmd.Parameters.AddWithValue("size", size); cmd.Parameters.AddWithValue("offset", offset);
            var items = new List<object>();
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    items.Add(new { id = reader.GetGuid(0), provider = reader.GetString(1), product = reader.GetString(2),
                        receivedAt = reader.GetDateTime(3), status = reader.GetString(4), attempts = reader.GetInt32(5) });
            await tx.CommitAsync(ct);
            return Results.Ok(new { items, total, page = number, pageSize = size });
        });
    }
    private static (int Page, int Size, long Offset) Normalize(int? page, int? pageSize)
    {
        var number = Math.Clamp(page ?? 1, 1, 100000);
        var size = Math.Clamp(pageSize ?? 25, 1, 100);
        return (number, size, (long)(number - 1) * size);
    }
}
