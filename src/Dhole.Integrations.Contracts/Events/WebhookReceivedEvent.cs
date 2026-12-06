namespace Dhole.Integrations.Contracts.Events;
public sealed record WebhookReceivedEvent(Guid EventId, Guid ReceiptId, Guid SubscriptionId,
    string Provider, string Product, DateTimeOffset OccurredAtUtc);
