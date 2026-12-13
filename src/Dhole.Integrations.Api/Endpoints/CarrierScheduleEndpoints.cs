using System.Security.Cryptography;
using System.Net;
using System.Text.Json;
using Dhole.Integrations.Infrastructure.Carriers;
using Npgsql;

namespace Dhole.Integrations.Api.Endpoints;

// Staff-only explicit connectivity probe; no polling or shipment mutations.
public static class CarrierScheduleEndpoints
{
    private const int MaxBytes = 1024 * 1024;
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = TimeSpan.FromSeconds(15) };

    public static void MapCarrierScheduleEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/integrations/webhooks/carriers/{provider}");
        group.MapGet("/status", StatusAsync).RequireAuthorization(WebhookStaffScopes.CarrierStatus);
        group.MapPut("/credentials", SaveCredentialsAsync).RequireAuthorization(WebhookStaffScopes.CarrierCredentials);
        group.MapPost("/test", TestAsync).RequireAuthorization(WebhookStaffScopes.CarrierTest);
    }

    private static async Task<IResult> StatusAsync(string provider, NpgsqlDataSource db, IWebHostEnvironment env, CancellationToken ct)
    {
        if (!ValidProvider(provider)) return Results.BadRequest(new { code = "INVALID_CARRIER_PROVIDER" });
        var entry = await CarrierCredentialStore.ReadAsync(db, provider, ct);
        var key = CarrierCredentialStore.ReadKey();
        var ready = key is not null;
        var usable = false;
        if (key is not null)
        {
            try { if (entry is not null) { _ = CarrierCredentialStore.Decrypt(entry, key, env, provider); usable = true; } }
            catch (CryptographicException) { }
            catch (JsonException) { }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        return Results.Ok(new
        {
            provider, credentialKind = provider == "maersk" ? "consumer-key" : provider == "hapag-lloyd" ? "client-id" : "key-secret",
            commercialScheduleContract = provider == "hapag-lloyd" ? "1.0.2" : null,
            supportsProbe = provider == "hapag-lloyd",
            configured = entry is not null, enabled = provider == "hapag-lloyd" && env.IsStaging() && usable,
            keyReady = ready, credentialsUsable = usable, revision = entry?.Revision ?? 0,
            updatedAt = entry?.UpdatedAt, environment = env.EnvironmentName,
            maxCallsPerHour = provider == "hapag-lloyd" ? (int?)50 : null,
            maxCallsPerSecond = provider == "hapag-lloyd" ? (int?)1 : null,
            trackingContractVerified = false, webhookIngressSupported = false
        });
    }

    private static bool ValidProvider(string value) => value.Length is > 0 and <= 100 &&
        System.Text.RegularExpressions.Regex.IsMatch(value, @"\A[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\z");

    public sealed record CredentialInput(string? ClientId, string? ClientSecret, long ExpectedRevision, string[]? CustomerCodes = null);
    private static async Task<IResult> SaveCredentialsAsync(string provider, CredentialInput input, HttpContext context,
        IWebHostEnvironment env, NpgsqlDataSource db, CancellationToken ct)
    {
        // Explicit pair replacement only. Do not log or echo input.
        if (!ValidProvider(provider)) return Results.BadRequest(new { code = "INVALID_CARRIER_PROVIDER" });
        if (input.CustomerCodes is { } codes && (codes.Length > 50 || codes.Any(c => c is null || c.Length is < 1 or > 64 || !c.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-' || ch == '_')) || codes.Distinct(StringComparer.Ordinal).Count() != codes.Length))
            return Results.BadRequest(new { code = "INVALID_CUSTOMER_CODES" });
        if (input.ClientId is not { Length: > 0 and <= 512 } || input.ClientSecret is not { Length: > 0 and <= 2048 } ||
            string.IsNullOrWhiteSpace(input.ClientId) || string.IsNullOrWhiteSpace(input.ClientSecret) ||
            input.ClientId.Any(char.IsControl) || input.ClientSecret.Any(char.IsControl) ||
            input.ExpectedRevision < 0 || input.ExpectedRevision >= 9007199254740991L)
            return Results.BadRequest(new { code = "INVALID_CARRIER_CREDENTIALS" });
        var actor = context.User.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(actor) || actor.Length > 200) return Results.Forbid();
        var key = CarrierCredentialStore.ReadKey();
        if (key is null) return Results.Json(new { code = "CARRIER_KEY_UNAVAILABLE" }, statusCode: 503);
        try
        {
            var revision = await CarrierCredentialStore.SaveAsync(db, env, key,
                provider, new CarrierCredentialStore.Credentials(input.ClientId, input.ClientSecret, input.CustomerCodes), input.ExpectedRevision, actor, ct);
            if (revision is null) return Results.Conflict(new { code = "CARRIER_CREDENTIAL_VERSION_CONFLICT" });
            return Results.Ok(new { configured = true, revision });
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public sealed record ConnectivityProbe(string? Receipt, string? Delivery, string? Operation = null, string? Port = null);

    private static async Task<IResult> TestAsync(string provider, ConnectivityProbe input,
        IWebHostEnvironment env, NpgsqlDataSource db, CancellationToken ct)
    {
        if (!ValidProvider(provider)) return Results.BadRequest(new { code = "INVALID_CARRIER_PROVIDER" });
        if (provider != "hapag-lloyd") return Results.Conflict(new { code = "CARRIER_ADAPTER_NOT_AVAILABLE" });
        if (!env.IsStaging()) return Results.Conflict(new { code = "CARRIER_NOT_CONFIGURED_OR_DISABLED" });
        var operation = input.Operation ?? "point-to-point-routes";
        if (operation is not ("point-to-point-routes" or "vessel-schedules"))
            return Results.BadRequest(new { code = "INVALID_CARRIER_OPERATION" });
        var entry = await CarrierCredentialStore.ReadAsync(db, provider, ct);
        var key = CarrierCredentialStore.ReadKey();
        if (key is null) return Results.Conflict(new { code = "CARRIER_NOT_CONFIGURED_OR_DISABLED" });
        HttpRequestMessage request;
        try
        {
            if (entry is null) return Results.Conflict(new { code = "CARRIER_NOT_CONFIGURED_OR_DISABLED" });
            var credentials = CarrierCredentialStore.Decrypt(entry, key, env, provider);
            request = operation == "vessel-schedules"
                ? HapagLloydCommercialScheduleRequest.VesselByPort(input.Port ?? "", credentials.ClientId, credentials.ClientSecret)
                : HapagLloydCommercialScheduleRequest.Routes(input.Receipt ?? "", input.Delivery ?? "",
                    credentials.ClientId, credentials.ClientSecret, limit: 1);
        }
        catch (CryptographicException) { return Results.Conflict(new { code = "CARRIER_CREDENTIALS_UNAVAILABLE" }); }
        catch (JsonException) { return Results.Conflict(new { code = "CARRIER_CREDENTIALS_UNAVAILABLE" }); }
        catch (ArgumentException) { return Results.BadRequest(new { code = "INVALID_CARRIER_REQUEST" }); }
        finally { CryptographicOperations.ZeroMemory(key); }

        using (request)
        {
            // Commit the quota reservation before external I/O. Failed or aborted calls count.
            // Serialize reservations across replicas using the dedicated environment database.
            try
            {
                if (!await ReserveAsync(db, ct))
                    return Results.Json(new { code = "CARRIER_QUOTA_EXCEEDED" }, statusCode: 429);
            }
            catch (NpgsqlException)
            {
                return Results.Json(new { code = "CARRIER_QUOTA_UNAVAILABLE" }, statusCode: 503);
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (!response.IsSuccessStatusCode)
                    return Results.Json(new { code = "CARRIER_REJECTED", carrierStatus = (int)response.StatusCode },
                        statusCode: response.StatusCode == HttpStatusCode.TooManyRequests ? 429 : 502);
                if (response.Content.Headers.ContentLength > MaxBytes)
                    return Results.Json(new { code = "CARRIER_RESPONSE_TOO_LARGE" }, statusCode: 502);
                using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var bytes = new MemoryStream();
                var buffer = new byte[8192];
                int read;
                while ((read = await stream.ReadAsync(buffer.AsMemory(), timeout.Token)) != 0)
                {
                    if (bytes.Length + read > MaxBytes)
                        return Results.Json(new { code = "CARRIER_RESPONSE_TOO_LARGE" }, statusCode: 502);
                    bytes.Write(buffer, 0, read);
                }
                using var doc = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = 64 });
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    return Results.Json(new { code = "CARRIER_INVALID_RESPONSE" }, statusCode: 502);
                // Never return headers, credentials, raw response, or untrusted provider errors.
                var responseFields = doc.RootElement.EnumerateArray().Take(5)
                    .Where(item => item.ValueKind == JsonValueKind.Object)
                    .SelectMany(item => item.EnumerateObject().Select(field => field.Name))
                    .Where(name => name.Length <= 80 && name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_' || ch == '-'))
                    .Distinct(StringComparer.Ordinal).Take(30).ToArray();
                return Results.Ok(new { connected = true, routeCount = doc.RootElement.GetArrayLength(),
                    operation, carrierStatus = (int)response.StatusCode, elapsedMs = stopwatch.ElapsedMilliseconds,
                    responseFields, checkedAt = DateTimeOffset.UtcNow });
            }
            catch (JsonException) { return Results.Json(new { code = "CARRIER_INVALID_RESPONSE" }, statusCode: 502); }
            catch (HttpRequestException) { return Results.Json(new { code = "CARRIER_UNAVAILABLE" }, statusCode: 502); }
            catch (IOException) { return Results.Json(new { code = "CARRIER_UNAVAILABLE" }, statusCode: 502); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { return Results.Json(new { code = "CARRIER_TIMEOUT" }, statusCode: 504); }
        }
    }

    private static async Task<bool> ReserveAsync(NpgsqlDataSource db, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(473827401)", conn, tx);
        await lockCmd.ExecuteNonQueryAsync(ct);
        await using var cleanup = new NpgsqlCommand(
            "DELETE FROM integrations.hapag_schedule_quota WHERE reserved_at <= clock_timestamp() - interval '1 hour'", conn, tx);
        await cleanup.ExecuteNonQueryAsync(ct);
        await using var insert = new NpgsqlCommand("""
            INSERT INTO integrations.hapag_schedule_quota(reserved_at)
            SELECT clock_timestamp()
            WHERE (SELECT count(*) FROM integrations.hapag_schedule_quota) < 50
              AND NOT EXISTS (SELECT 1 FROM integrations.hapag_schedule_quota
                  WHERE reserved_at > clock_timestamp() - interval '1 second')
            """, conn, tx);
        var reserved = await insert.ExecuteNonQueryAsync(ct) == 1;
        await tx.CommitAsync(ct);
        return reserved;
    }
}
