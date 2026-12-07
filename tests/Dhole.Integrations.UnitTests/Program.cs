using Dhole.Integrations.Infrastructure.Carriers;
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
using (var tracking = HapagLloydTrackingRequest.Create(TrackingReferenceKind.Booking, "BK&x=1", "fixture-id", "fixture-secret", "a+b"))
{
    Check(tracking.Method == HttpMethod.Get && tracking.RequestUri!.Host == "api.hlag.com", "fixed carrier host");
    Check(tracking.RequestUri!.AbsolutePath == "/hlag/external/v2/events", "candidate events endpoint");
    Check(tracking.RequestUri!.Query == "?carrierBookingReference=BK%26x%3D1&cursor=a%2Bb", "encoded query");
    Check(tracking.Headers.GetValues("X-IBM-Client-Id").Single() == "fixture-id", "client header");
    Check(tracking.Headers.GetValues("X-IBM-Client-Secret").Single() == "fixture-secret", "secret header");
    Check(!tracking.RequestUri!.AbsoluteUri.Contains("fixture-secret"), "secret excluded from URL");
}
using (var tracking = HapagLloydTrackingRequest.Create(TrackingReferenceKind.Equipment, "HLXU1234567", "fixture-id", "fixture-secret"))
    Check(tracking.RequestUri!.Query == "?equipmentReference=HLXU1234567", "equipment query");
using (var tracking = HapagLloydTrackingRequest.Create(TrackingReferenceKind.BillOfLading, "BL123", "fixture-id", "fixture-secret"))
    Check(tracking.RequestUri!.Query == "?transportDocumentReference=BL123", "BL query");
try { using var invalid = HapagLloydTrackingRequest.Create(TrackingReferenceKind.Booking, "", "fixture-id", "fixture-secret"); throw new Exception("empty reference accepted"); }
catch (ArgumentException) { }
try { using var invalid = HapagLloydTrackingRequest.Create(TrackingReferenceKind.Booking, "BK", "fixture-id", "bad\r\nheader"); throw new Exception("unsafe header accepted"); }
catch (ArgumentException) { }
using (var routes = HapagLloydCommercialScheduleRequest.Routes("DEHAM", "CRLIO", "fixture-id", "fixture-secret", new DateOnly(2026,12,10), maxTranshipment:0, limit:15))
{
    Check(routes.RequestUri!.AbsoluteUri == "https://api.hlag.com/hlag/external/v1/point-to-point-routes?placeOfReceipt=DEHAM&placeOfDelivery=CRLIO&departureStartDate=2026-12-10&maxTranshipment=0&limit=15", "commercial routes URI");
    Check(routes.Headers.GetValues("API-Version").Single() == "1", "commercial major version");
    Check(routes.Headers.GetValues("X-IBM-Client-Secret").Single() == "fixture-secret", "commercial credential header");
}
using (var vessel = HapagLloydCommercialScheduleRequest.VesselByPort("CRLIO", "fixture-id", "fixture-secret"))
    Check(vessel.RequestUri!.AbsolutePath.EndsWith("/vessel-schedules") && vessel.RequestUri.Query == "?UNLocationCode=CRLIO", "vessel by port");
using (var next = HapagLloydCommercialScheduleRequest.NextPage(false, "a+b=", "fixture-id", "fixture-secret"))
    Check(next.RequestUri!.Query == "?cursor=a%2Bb%3D", "cursor-only pagination");
try { using var invalid = HapagLloydCommercialScheduleRequest.Routes("DEHAM&", "CRLIO", "id", "secret"); throw new Exception("invalid locode accepted"); }
catch (ArgumentException) { }
var cipherKey = RandomNumberGenerator.GetBytes(32);
var cipherPlain = Encoding.UTF8.GetBytes("fixture-secret");
var cipherOne = CarrierCredentialCipher.Encrypt(cipherKey, "staging:hapag:1", cipherPlain);
var cipherTwo = CarrierCredentialCipher.Encrypt(cipherKey, "staging:hapag:1", cipherPlain);
Check(!cipherOne.SequenceEqual(cipherTwo), "unique nonces");
Check(CarrierCredentialCipher.Decrypt(cipherKey, "staging:hapag:1", cipherOne).SequenceEqual(cipherPlain), "credential roundtrip");
try { CarrierCredentialCipher.Decrypt(cipherKey, "production:hapag:1", cipherOne); throw new Exception("cross environment accepted"); } catch (CryptographicException) { }
cipherOne[^1] ^= 1;
try { CarrierCredentialCipher.Decrypt(cipherKey, "staging:hapag:1", cipherOne); throw new Exception("tamper accepted"); } catch (CryptographicException) { }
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
