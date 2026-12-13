using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Npgsql;
namespace Dhole.Integrations.Api.Endpoints;

public static class WebhookOAuthEndpoints
{
    private const string Audience = "DholeWebhookIngress";
    private static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
    private static bool Valid(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static void NoStore(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
    }
    public static void MapWebhookOAuthManagement(this RouteGroupBuilder group, bool ingressEnabled)
    {
        group.MapPost("/subscriptions/{id:guid}/credentials", IssueAsync).RequireAuthorization(WebhookStaffScopes.IssueCredentials);
        group.MapPut("/subscriptions/{id:guid}/enabled", (Guid id, Activation input, NpgsqlDataSource db, CancellationToken ct) =>
            SetEnabledAsync(id,input,ingressEnabled,db,ct)).RequireAuthorization(WebhookStaffScopes.SetEnabled);
    }
    public static void MapWebhookTokenEndpoint(this WebApplication app) =>
        app.MapPost("/api/webhooks/oauth/token", TokenAsync).AllowAnonymous();
    public sealed record Activation(bool Enabled);
    private static async Task<IResult> IssueAsync(Guid id, HttpContext http, NpgsqlDataSource db, CancellationToken ct)
    {
        NoStore(http);
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var check = new NpgsqlCommand("SELECT auth_method,enabled,provider,product FROM integrations.subscriptions WHERE id=@id FOR UPDATE",conn,tx);
        check.Parameters.AddWithValue("id",id);
        string provider,product;
        await using(var reader=await check.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Results.NotFound();
            if (reader.GetString(0)!="oauth2" || reader.GetBoolean(1))
                return Results.Conflict(new { code="DISABLE_SUBSCRIPTION_BEFORE_ROTATION" });
            provider=reader.GetString(2); product=reader.GetString(3);
        }
        var secret=Secret();
        await using var save=new NpgsqlCommand("""
            INSERT INTO integrations.webhook_oauth_credentials(subscription_id,secret_hash) VALUES(@id,@hash)
            ON CONFLICT(subscription_id) DO UPDATE SET secret_hash=EXCLUDED.secret_hash,rotated_at=clock_timestamp()
            """,conn,tx);
        save.Parameters.AddWithValue("id",id); save.Parameters.AddWithValue("hash",Hash(secret));
        await save.ExecuteNonQueryAsync(ct);
        await RevokeAsync(conn,tx,id,ct);
        await tx.CommitAsync(ct);
        return Results.Ok(new {clientId=id.ToString("D"),clientSecret=secret,tokenPath="/api/webhooks/oauth/token",
            endpointPath=$"/api/webhooks/{provider}/{product}",audience=Audience,sendBearerPrefix=true});
    }
    private static async Task RevokeAsync(NpgsqlConnection conn,NpgsqlTransaction tx,Guid id,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("DELETE FROM integrations.webhook_oauth_tokens WHERE subscription_id=@id",conn,tx);
        cmd.Parameters.AddWithValue("id",id); await cmd.ExecuteNonQueryAsync(ct);
    }
    private static async Task<IResult> SetEnabledAsync(Guid id,Activation input,bool ingressEnabled,NpgsqlDataSource db,CancellationToken ct)
    {
        if(input.Enabled && !ingressEnabled) return Results.Conflict(new {code="WEBHOOK_INGRESS_DISABLED"});
        await using var conn=await db.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(ct);
        await using var cmd=new NpgsqlCommand("""
            UPDATE integrations.subscriptions s SET enabled=@enabled WHERE id=@id AND auth_method='oauth2'
            AND (NOT @enabled OR EXISTS(SELECT 1 FROM integrations.webhook_oauth_credentials c WHERE c.subscription_id=s.id))
            """,conn,tx);
        cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("enabled",input.Enabled);
        if(await cmd.ExecuteNonQueryAsync(ct)!=1) return Results.Conflict(new {code="WEBHOOK_SUBSCRIPTION_OR_CREDENTIALS_UNAVAILABLE"});
        if(!input.Enabled) await RevokeAsync(conn,tx,id,ct);
        await tx.CommitAsync(ct);
        return Results.Ok(new {id,enabled=input.Enabled});
    }
    private static IResult Error(string error,int status=400)=>Results.Json(new {error},statusCode:status);
    private static async Task<IResult> TokenAsync(HttpContext http,NpgsqlDataSource db,CancellationToken ct)
    {
        NoStore(http);
        if(!http.Request.HasFormContentType || http.Request.ContentType?.StartsWith("application/x-www-form-urlencoded",StringComparison.OrdinalIgnoreCase)!=true)
            return Error("invalid_request");
        if(http.Request.ContentLength>8192) return Error("invalid_request",413);
        var max=http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if(max is {IsReadOnly:false}) max.MaxRequestBodySize=8192;
        IFormCollection form;
        try { form=await http.Request.ReadFormAsync(ct); } catch(InvalidDataException) {return Error("invalid_request");}
        if(form.Any(x=>x.Value.Count!=1)) return Error("invalid_request");
        if(form["grant_type"]!="client_credentials") return Error("unsupported_grant_type");
        if(form.TryGetValue("audience",out var audience) && audience!=Audience) return Error("invalid_target");
        if(form.TryGetValue("scope",out var scope) && scope!="integrations.webhooks.deliver") return Error("invalid_scope");
        var clientId=form["client_id"].ToString(); var secret=form["client_secret"].ToString();
        var header=http.Request.Headers.Authorization.ToString();
        if(header.Length>0)
        {
            if(!header.StartsWith("Basic ",StringComparison.OrdinalIgnoreCase)||clientId.Length!=0||secret.Length!=0) return Error("invalid_client",401);
            try
            {
                var pair=Encoding.UTF8.GetString(Convert.FromBase64String(header[6..])).Split(':',2);
                if(pair.Length!=2)return Error("invalid_client",401);
                clientId=WebUtility.UrlDecode(pair[0]);secret=WebUtility.UrlDecode(pair[1]);
            }
            catch(FormatException){return Error("invalid_client",401);}
        }
        if(!Guid.TryParseExact(clientId,"D",out var id)||!Valid(secret))return Error("invalid_client",401);
        await using var conn=await db.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(ct);
        await using var check=new NpgsqlCommand("""
            SELECT c.secret_hash FROM integrations.subscriptions s JOIN integrations.webhook_oauth_credentials c ON c.subscription_id=s.id
            WHERE s.id=@id AND s.enabled AND s.auth_method='oauth2' FOR UPDATE OF s
            """,conn,tx);
        check.Parameters.AddWithValue("id",id);
        var expected=await check.ExecuteScalarAsync(ct) as byte[];
        if(expected is null||!CryptographicOperations.FixedTimeEquals(expected,Hash(secret)))return Error("invalid_client",401);
        await using var cleanup=new NpgsqlCommand("DELETE FROM integrations.webhook_oauth_tokens WHERE subscription_id=@id AND expires_at<=clock_timestamp()",conn,tx);
        cleanup.Parameters.AddWithValue("id",id);await cleanup.ExecuteNonQueryAsync(ct);
        await using var count=new NpgsqlCommand("SELECT count(*) FROM integrations.webhook_oauth_tokens WHERE subscription_id=@id",conn,tx);
        count.Parameters.AddWithValue("id",id);
        if((long)(await count.ExecuteScalarAsync(ct))!>=100)return Error("temporarily_unavailable",429);
        var token=Secret();
        await using var insert=new NpgsqlCommand("""
            INSERT INTO integrations.webhook_oauth_tokens(token_hash,subscription_id,expires_at)
            VALUES(@hash,@id,clock_timestamp()+interval '300 seconds')
            """,conn,tx);
        insert.Parameters.AddWithValue("hash",Hash(token));insert.Parameters.AddWithValue("id",id);
        await insert.ExecuteNonQueryAsync(ct);await tx.CommitAsync(ct);
        return Results.Ok(new {access_token=token,token_type="Bearer",expires_in=300,scope="integrations.webhooks.deliver"});
    }
    public static async Task<Guid?> AuthenticateAsync(HttpContext http,NpgsqlDataSource db,CancellationToken ct)
    {
        var header=http.Request.Headers.Authorization.ToString();
        if(!header.StartsWith("Bearer ",StringComparison.OrdinalIgnoreCase)||!Valid(header[7..]))return null;
        await using var cmd=db.CreateCommand("""
            SELECT t.subscription_id FROM integrations.webhook_oauth_tokens t JOIN integrations.subscriptions s ON s.id=t.subscription_id
            WHERE t.token_hash=@hash AND t.expires_at>clock_timestamp() AND s.enabled AND s.auth_method='oauth2'
            """);
        cmd.Parameters.AddWithValue("hash",Hash(header[7..]));
        return await cmd.ExecuteScalarAsync(ct) is Guid id ? id : null;
    }
}
