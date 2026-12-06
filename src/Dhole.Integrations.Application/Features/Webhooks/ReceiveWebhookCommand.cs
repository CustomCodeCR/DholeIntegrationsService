using CustomCodeFramework.Cqrs.Commands;
using Dhole.Integrations.Domain.Webhooks;
using System.Text.Json;
namespace Dhole.Integrations.Application.Features.Webhooks;
public sealed record ReceiveWebhookCommand(Subscription Subscription, AuthenticatedSubscription Principal, byte[] RawBody)
    : ICommand<ReceiptResult>;
public sealed class ReceiveWebhookCommandHandler(WebhookReceiver receiver) : ICommandHandler<ReceiveWebhookCommand, ReceiptResult>
{
    public Task<ReceiptResult> HandleAsync(ReceiveWebhookCommand command, CancellationToken cancellationToken = default)
        => receiver.ReceiveAsync(command.Subscription, command.Principal, command.RawBody,
            new RawPayloadIdentity(), cancellationToken);
    // Do not infer Maersk/DCSA identity without the official product contract.
    private sealed class RawPayloadIdentity : IProviderDeliveryIdentity
    {
        public string? ExtractDeliveryId(JsonElement payload) => null;
    }
}
public interface ISubscriptionReader
{
    Task<Subscription?> FindOAuthAsync(Guid id, CancellationToken ct);
}
