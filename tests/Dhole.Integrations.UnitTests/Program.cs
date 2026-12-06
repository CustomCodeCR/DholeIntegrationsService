using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dhole.Integrations.Domain.Webhooks;
using Dhole.Integrations.Application.Features.Webhooks;
using Dhole.Integrations.Infrastructure.Security;

static void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
}
var sub = new Subscription(Guid.NewGuid(), "maersk", "booking-status", true);
var principal = new AuthenticatedSubscription(sub.Id, sub.Provider, sub.Product);
var store = new MemoryStore();
var receiver = new WebhookReceiver(store, TimeProvider.System);
var adapter = new ExampleIdentity();
var body = Encoding.UTF8.GetBytes("""{"eventId":"test-1","status":"CONFIRMED"}""");
Check(await receiver.ReceiveAsync(sub, principal, body, adapter) == ReceiptResult.Accepted, "first receipt");
Check(await receiver.ReceiveAsync(sub, principal, body, adapter) == ReceiptResult.Duplicate, "duplicate");
Check(await receiver.ReceiveAsync(sub, principal, Encoding.UTF8.GetBytes("""{"eventId":"test-1","status":"CANCELLED"}"""), adapter) == ReceiptResult.Conflict, "identity conflict");
Check(store.Receipts.Count == 1, "duplicate/conflict must not insert");
try { await receiver.ReceiveAsync(sub, principal with { Id = Guid.NewGuid() }, body, adapter); throw new Exception("wrong principal accepted"); }
catch (UnauthorizedAccessException) { }
try { await receiver.ReceiveAsync(sub with { Enabled = false }, principal, body, adapter); throw new Exception("disabled accepted"); }
catch (UnauthorizedAccessException) { }
try { await receiver.ReceiveAsync(sub, principal, new byte[WebhookReceiver.MaxPayloadBytes + 1], adapter); throw new Exception("oversize accepted"); }
catch (ArgumentOutOfRangeException) { }
try { await receiver.ReceiveAsync(sub, principal, Encoding.UTF8.GetBytes("null"), adapter); throw new Exception("invalid shape accepted"); }
catch (JsonException) { }
var secret = RandomNumberGenerator.GetBytes(32);
var signature = HMACSHA256.HashData(secret, body);
Check(HmacVerifier.VerifySha256(secret, body, signature), "valid signature");
signature[0] ^= 1;
Check(!HmacVerifier.VerifySha256(secret, body, signature), "invalid signature");
Check(!HmacVerifier.VerifySha256(secret, body, signature.AsSpan(0, 31)), "short signature");
Console.WriteLine("Webhook core smoke tests passed.");

sealed class ExampleIdentity : IProviderDeliveryIdentity
{
    // Synthetic fixture only; not the Maersk contract.
    public string? ExtractDeliveryId(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object &&
        payload.TryGetProperty("eventId", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}
sealed class MemoryStore : IWebhookReceiptStore
{
    public Dictionary<(Guid, string), Receipt> Receipts { get; } = new();
    public Task<ReceiptResult> SaveAsync(Receipt receipt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = (receipt.SubscriptionId, receipt.DeliveryKey);
        if (Receipts.TryGetValue(key, out var existing))
            return Task.FromResult(existing.PayloadSha256 == receipt.PayloadSha256
                ? ReceiptResult.Duplicate : ReceiptResult.Conflict);
        Receipts.Add(key, receipt);
        return Task.FromResult(ReceiptResult.Accepted);
    }
}
