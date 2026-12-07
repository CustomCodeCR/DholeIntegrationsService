using System.Buffers;
using System.Text.Json;
using CustomCodeFramework.Cqrs.Dispatching;
using Dhole.Integrations.Application.Features.Webhooks;
using Dhole.Integrations.Domain.Webhooks;
using Microsoft.AspNetCore.Http.Features;
using Npgsql;
using Microsoft.AspNetCore.Authentication;
namespace Dhole.Integrations.Api.Endpoints;
public static class WebhookEndpoints
{
    public static void MapWebhookEndpoints(this WebApplication app, bool legacyJwtEnabled)
    {
        app.MapPost("/api/webhooks/{provider}/{product}", (string provider, string product, HttpContext http,
            ISubscriptionReader subscriptions, ICommandDispatcher dispatcher, NpgsqlDataSource db, CancellationToken ct) =>
            ReceiveAsync(provider,product,http,subscriptions,dispatcher,db,legacyJwtEnabled,ct)).AllowAnonymous();
    }
    private static async Task<IResult> ReceiveAsync(string provider, string product, HttpContext http,
        ISubscriptionReader subscriptions, ICommandDispatcher dispatcher, NpgsqlDataSource db, bool legacyJwtEnabled, CancellationToken ct)
    {
        var tokenId = await WebhookOAuthEndpoints.AuthenticateAsync(http,db,ct);
        if (tokenId is null && legacyJwtEnabled)
        {
            var auth=await http.AuthenticateAsync("WebhookClient");
            if(auth.Succeeded && auth.Principal is { } user && user.HasClaim("token_use","webhook_client") &&
                user.FindAll("scope").SelectMany(c=>c.Value.Split(' ',StringSplitOptions.RemoveEmptyEntries)).Contains("integrations.webhooks.deliver",StringComparer.Ordinal) &&
                user.FindFirst("provider")?.Value==provider && user.FindFirst("product")?.Value==product &&
                Guid.TryParse(user.FindFirst("sub")?.Value,out var legacyId)) tokenId=legacyId;
        }
        if(tokenId is not Guid id) {http.Response.Headers.WWWAuthenticate="Bearer";return Results.Unauthorized();}
        var subscription = await subscriptions.FindOAuthAsync(id,ct);
        if (subscription is null || !subscription.Enabled || subscription.Provider != provider || subscription.Product != product)
            return Results.StatusCode(403);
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
        catch (UnauthorizedAccessException) { return Results.StatusCode(403); }
        catch (PostgresException ex) when (ex.SqlState=="42501") { return Results.StatusCode(403); }
        catch (NpgsqlException) { return Results.StatusCode(503); }
        finally { ArrayPool<byte>.Shared.Return(rented,clearArray:true); }
    }
}
