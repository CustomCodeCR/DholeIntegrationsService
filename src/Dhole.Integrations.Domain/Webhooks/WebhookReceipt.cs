namespace Dhole.Integrations.Domain.Webhooks;

public sealed record Subscription(Guid Id, string Provider, string Product, bool Enabled);
public sealed record AuthenticatedSubscription(Guid Id, string Provider, string Product);
public sealed record Receipt(Guid Id, Guid SubscriptionId, string DeliveryKey, string PayloadSha256,
    byte[] Payload, DateTimeOffset ReceivedAt);
public enum ReceiptResult { Accepted, Duplicate, Conflict }
