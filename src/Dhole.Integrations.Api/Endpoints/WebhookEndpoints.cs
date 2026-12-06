using System.Buffers;
using System.Text.Json;
using CustomCodeFramework.Cqrs.Dispatching;
using Dhole.Integrations.Application.Features.Webhooks;
using Dhole.Integrations.Domain.Webhooks;
using Microsoft.AspNetCore.Http.Features;
using Npgsql;
namespace Dhole.Integrations.Api.Endpoints;
public static class WebhookEndpoints
{
    public static void MapWebhookEndpoints(this WebApplication app)
    {
        app.MapPost("/api/webhooks/{provider}/{product}", ReceiveAsync).RequireAuthorization("WebhookClient");
    }
    private static async Task<IResult> ReceiveAsync(string provider, string product, HttpContext http,
        ISubscriptionReader subscriptions, ICommandDispatcher dispatcher, CancellationToken ct)
    {
        if (!Guid.TryParse(http.User.FindFirst("sub")?.Value,out var id)) return Results.Forbid(authenticationSchemes:["WebhookClient"]);
        var subscription = await subscriptions.FindOAuthAsync(id,ct);
        if (subscription is null || !subscription.Enabled || subscription.Provider != provider || subscription.Product != product ||
            http.User.FindFirst("provider")?.Value != provider || http.User.FindFirst("product")?.Value != product)
            return Results.Forbid(authenticationSchemes:["WebhookClient"]);
        if (!http.Request.HasJsonContentType()) return Results.StatusCode(415);
        if (http.Request.ContentLength > WebhookReceiver.MaxPayloadBytes) return Results.StatusCode(413);
        var max = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (max is { IsReadOnly: false }) max.MaxRequestBodySize = WebhookReceiver.MaxPayloadBytes;
        var rented = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            using var body = new MemoryStream();
            int n;
            while ((n=await http.Request.Body.ReadAsync(rented.AsMemory(0,16384),ct)) != 0)
            {
                if (body.Length+n>WebhookReceiver.MaxPayloadBytes) return Results.StatusCode(413);
                body.Write(rented,0,n);
            }
            var result = await dispatcher.DispatchAsync<ReceiptResult>(
                new ReceiveWebhookCommand(subscription,new AuthenticatedSubscription(id,provider,product),body.ToArray()),ct);
            return result == ReceiptResult.Conflict ? Results.Conflict() : Results.Ok();
        }
        catch (JsonException) { return Results.BadRequest(); }
        catch (ArgumentOutOfRangeException) { return Results.BadRequest(); }
        catch (UnauthorizedAccessException) { return Results.Forbid(authenticationSchemes:["WebhookClient"]); }
        catch (PostgresException ex) when (ex.SqlState=="42501") { return Results.Forbid(authenticationSchemes:["WebhookClient"]); }
        catch (NpgsqlException) { return Results.StatusCode(503); }
        finally { ArrayPool<byte>.Shared.Return(rented,clearArray:true); }
    }
}
