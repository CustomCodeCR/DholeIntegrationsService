using CustomCodeFramework.Redis.Streams.Abstractions;
using CustomCodeFramework.Redis.Streams.Messages;
using Dhole.Integrations.Contracts.Events;
using Npgsql;
namespace Dhole.Integrations.Workers.Outbox;
public sealed class OutboxProcessor(NpgsqlDataSource db, IServiceScopeFactory scopes, ILogger<OutboxProcessor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { if (!await PublishOneAsync(stoppingToken)) await Task.Delay(1000,stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { Dhole.WorkerHealth.WorkerReadiness.Record("outbox", false); logger.LogWarning("Outbox unavailable: {ErrorType}",ex.GetType().Name); await Task.Delay(5000,stoppingToken); }
        }
    }
    private async Task<bool> PublishOneAsync(CancellationToken ct)
    {
        await using var conn=await db.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(ct);
        await using var select=new NpgsqlCommand("""
          SELECT o.event_id,r.id,s.id,s.provider,s.product,o.created_at,o.attempts
          FROM integrations.outbox o JOIN integrations.webhook_receipts r ON r.id=o.receipt_id
          JOIN integrations.subscriptions s ON s.id=r.subscription_id
          WHERE o.processed_at IS NULL AND o.dead_lettered_at IS NULL AND o.next_attempt_at<=now()
          ORDER BY o.next_attempt_at,o.event_id LIMIT 1 FOR UPDATE OF o SKIP LOCKED
          """,conn,tx);
        WebhookReceivedEvent message; int attempts;
        await using(var reader=await select.ExecuteReaderAsync(ct))
        {
            if(!await reader.ReadAsync(ct)) { Dhole.WorkerHealth.WorkerReadiness.Record("outbox", true); return false; }
            message=new(reader.GetGuid(0),reader.GetGuid(1),reader.GetGuid(2),reader.GetString(3),reader.GetString(4),reader.GetFieldValue<DateTimeOffset>(5));
            attempts=reader.GetInt32(6);
        }
        bool published;
        try
        {
            using var scope=scopes.CreateScope();
            var redis=scope.ServiceProvider.GetRequiredService<IRedisStreamPublisher>();
            // At-least-once: stable event ID enables consumer inbox deduplication.
            await redis.PublishAsync(new RedisStreamMessage
            {
                StreamName="dhole.integrations.events.v1",MessageType="integrations.webhook.received.v1",
                Payload=message,Headers=new() { ["event_id"]=message.EventId.ToString(),["event_name"]="integrations.webhook.received.v1",["source_service"]="DholeIntegrationsService",["created_at_utc"]=message.OccurredAtUtc.ToString("O") }
            },ct);
            published=true;
        }
        catch (OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { logger.LogWarning("Webhook event {EventId} publish failed: {ErrorType}",message.EventId,ex.GetType().Name); published=false; }
        await using var update=new NpgsqlCommand(published
            ? "UPDATE integrations.outbox SET processed_at=now() WHERE event_id=@id"
            : "UPDATE integrations.outbox SET attempts=attempts+1,next_attempt_at=now()+make_interval(secs=>@delay),dead_lettered_at=CASE WHEN attempts+1>=10 THEN now() ELSE NULL END WHERE event_id=@id",conn,tx);
        update.Parameters.AddWithValue("id",message.EventId);
        if(!published) update.Parameters.AddWithValue("delay",(double)Math.Min(300,Math.Pow(2,Math.Min(attempts,8))));
        await update.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        Dhole.WorkerHealth.WorkerReadiness.Record("outbox", published);
        return true;
    }
}
