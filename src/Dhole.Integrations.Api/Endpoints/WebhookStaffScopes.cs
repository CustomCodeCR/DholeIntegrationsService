using System.Security.Claims;

namespace Dhole.Integrations.Api.Endpoints;

public static class WebhookStaffScopes
{
    public const string Status = "dhole.integrations.webhooks.status.view";
    public const string Subscriptions = "dhole.integrations.webhooks.subscriptions.view";
    public const string Receipts = "dhole.integrations.webhooks.receipts.view";
    public const string Create = "dhole.integrations.webhooks.subscriptions.create";
    public const string Edit = "dhole.integrations.webhooks.subscriptions.edit";
    public const string IssueCredentials = "dhole.integrations.webhooks.oauth.credentials.issue";
    public const string SetEnabled = "dhole.integrations.webhooks.subscriptions.set-enabled";
    public const string CarrierStatus = "dhole.integrations.carriers.status.view";
    public const string CarrierCredentials = "dhole.integrations.carriers.credentials.edit";
    public const string CarrierTest = "dhole.integrations.carriers.endpoints.test";

    // Preserve the previous read prerequisite for mutations without requiring the retired broad scope.
    public static IReadOnlyList<(string Scope, string? Prerequisite)> Policies { get; } =
    [
        (Status, null),
        (Subscriptions, null),
        (Receipts, null),
        (Create, Subscriptions),
        (Edit, Subscriptions),
        (IssueCredentials, Subscriptions),
        (SetEnabled, Subscriptions),
        (CarrierStatus, null),
        (CarrierCredentials, CarrierStatus),
        (CarrierTest, CarrierStatus),
    ];

    public static bool Allows(ClaimsPrincipal user, string scope, string? prerequisite)
    {
        if (user.Identity?.IsAuthenticated != true || user.HasClaim("token_use", "webhook_client"))
            return false;
        var granted = user.Claims.Where(c => c.Type is "scope" or "scp" or "scopes")
            .SelectMany(c => c.Value.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries))
            .ToHashSet(StringComparer.Ordinal);
        return granted.Contains(scope) && (prerequisite is null || granted.Contains(prerequisite));
    }
}
