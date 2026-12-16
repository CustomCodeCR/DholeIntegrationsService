using Npgsql;

namespace Dhole.Integrations.Api.Endpoints;

// Staff-only metadata. Never return raw payloads, hashes or credentials.
public static class WebhookManagementEndpoints
{
    public static void MapWebhookManagementEndpoints(this WebApplication app, bool ingressEnabled, string version)
    {
        var group = app.MapGroup("/api/integrations/webhooks");
        group.MapWebhookOAuthManagement(ingressEnabled);
        group.MapGet("/status", () => Results.Ok(new { ingressEnabled, version })).RequireAuthorization(WebhookStaffScopes.Status);
        group.MapGet("/subscriptions", async (NpgsqlDataSource db, int? page, int? pageSize, CancellationToken ct) =>
        {
            var (number, size, offset) = Normalize(page, pageSize);
            await using var conn = await db.OpenConnectionAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
            await using var count = new NpgsqlCommand("SELECT count(*) FROM integrations.subscriptions", conn, tx);
            var total = (long)(await count.ExecuteScalarAsync(ct))!;
            await using var cmd = new NpgsqlCommand("""
                SELECT s.id, s.provider, s.product, s.auth_method, s.enabled, s.created_at,
                    EXISTS(SELECT 1 FROM integrations.webhook_oauth_credentials c WHERE c.subscription_id=s.id)
                FROM integrations.subscriptions s ORDER BY s.created_at DESC, s.id DESC LIMIT @size OFFSET @offset
                """, conn, tx);
            cmd.Parameters.AddWithValue("size", size); cmd.Parameters.AddWithValue("offset", offset);
            var items = new List<object>();
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    items.Add(new { id = reader.GetGuid(0), provider = reader.GetString(1), product = reader.GetString(2),
                        authMethod = reader.GetString(3), enabled = reader.GetBoolean(4), createdAt = reader.GetDateTime(5), credentialsConfigured = reader.GetBoolean(6) });
            await tx.CommitAsync(ct);
            return Results.Ok(new { items, total, page = number, pageSize = size });
        }).RequireAuthorization(WebhookStaffScopes.Subscriptions);
        group.MapPost("/subscriptions", CreateDraftAsync).RequireAuthorization(WebhookStaffScopes.Create);
        group.MapPut("/subscriptions/{id:guid}", UpdateDraftAsync).RequireAuthorization(WebhookStaffScopes.Edit);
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
        }).RequireAuthorization(WebhookStaffScopes.Receipts);
    }
    public sealed record SubscriptionDraft(string? Provider, string? Product, string? AuthMethod);

    private static bool IsSlug(string? value) => value is { Length: > 0 and <= 100 } &&
        value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') &&
        char.IsAsciiLetterOrDigit(value[0]) && char.IsAsciiLetterOrDigit(value[^1]);

    private static bool IsValid(SubscriptionDraft input) =>
        IsSlug(input.Provider) && IsSlug(input.Product) && input.AuthMethod == "oauth2";

    private static async Task<IResult> CreateDraftAsync(SubscriptionDraft input, NpgsqlDataSource db, CancellationToken ct)
    {
        if (!IsValid(input)) return Results.BadRequest(new { code = "INVALID_WEBHOOK_DRAFT" });
        var id = Guid.NewGuid();
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO integrations.subscriptions(id, provider, product, auth_method, enabled)
            VALUES (@id, @provider, @product, @method, false)
            """, conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("provider", input.Provider!);
        cmd.Parameters.AddWithValue("product", input.Product!);
        cmd.Parameters.AddWithValue("method", input.AuthMethod!);
        await cmd.ExecuteNonQueryAsync(ct);
        return Results.Created("/api/integrations/webhooks/subscriptions", new { id, provider = input.Provider,
            product = input.Product, authMethod = input.AuthMethod, enabled = false });
    }

    private static async Task<IResult> UpdateDraftAsync(Guid id, SubscriptionDraft input, NpgsqlDataSource db, CancellationToken ct)
    {
        if (!IsValid(input)) return Results.BadRequest(new { code = "INVALID_WEBHOOK_DRAFT" });
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var lockCmd = new NpgsqlCommand("""
            SELECT enabled, auth_method FROM integrations.subscriptions WHERE id = @id FOR UPDATE
            """, conn, tx);
        lockCmd.Parameters.AddWithValue("id", id);
        await using (var reader = await lockCmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Results.NotFound();
            if (reader.GetBoolean(0) || reader.GetString(1) != "oauth2")
                return Results.Conflict(new { code = "WEBHOOK_SUBSCRIPTION_NOT_EDITABLE" });
        }
        await using var cmd = new NpgsqlCommand("""
            UPDATE integrations.subscriptions s SET provider = @provider, product = @product
            WHERE s.id = @id AND NOT s.enabled
              AND NOT EXISTS (SELECT 1 FROM integrations.webhook_receipts r WHERE r.subscription_id = s.id)
              AND NOT EXISTS (SELECT 1 FROM integrations.webhook_oauth_credentials c WHERE c.subscription_id = s.id)
            """, conn, tx);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("provider", input.Provider!);
        cmd.Parameters.AddWithValue("product", input.Product!);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1)
            return Results.Conflict(new { code = "WEBHOOK_SUBSCRIPTION_NOT_EDITABLE" });
        await tx.CommitAsync(ct);
        return Results.Ok(new { id, provider = input.Provider, product = input.Product,
            authMethod = input.AuthMethod, enabled = false });
    }

    private static (int Page, int Size, long Offset) Normalize(int? page, int? pageSize)
    {
        var number = Math.Clamp(page ?? 1, 1, 100000);
        var size = Math.Clamp(pageSize ?? 25, 1, 100);
        return (number, size, (long)(number - 1) * size);
    }
}
