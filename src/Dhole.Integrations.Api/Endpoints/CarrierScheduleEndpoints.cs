using System.Net;
using System.Text.Json;
using Dhole.Integrations.Infrastructure.Carriers;
using Npgsql;

namespace Dhole.Integrations.Api.Endpoints;

// Staff-only explicit connectivity probe; no polling or shipment mutations.
public static class CarrierScheduleEndpoints
{
    private const string Prefix = "Carriers:HapagLloyd:";
    private const int MaxBytes = 1024 * 1024;
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = TimeSpan.FromSeconds(15) };

    private static bool Configured(IConfiguration config) =>
        !string.IsNullOrWhiteSpace(config[Prefix + "ClientId"]) &&
        !string.IsNullOrWhiteSpace(config[Prefix + "ClientSecret"]);
    private static bool Enabled(IConfiguration config, IWebHostEnvironment env) =>
        env.IsStaging() && config.GetValue<bool>(Prefix + "EnableTryout");

    public static void MapCarrierScheduleEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/integrations/webhooks/carriers/hapag-lloyd")
            .RequireAuthorization("WebhookStaffRead");
        group.MapGet("/status", (IConfiguration config, IWebHostEnvironment env) => Results.Ok(new
        {
            provider = "hapag-lloyd", commercialScheduleContract = "1.0.2",
            configured = Configured(config), enabled = Enabled(config, env),
            maxCallsPerHour = 50, maxCallsPerSecond = 1,
            trackingContractVerified = false, webhookIngressSupported = false
        }));
        group.MapPost("/test", TestAsync).RequireAuthorization("WebhookStaffManage");
    }

    public sealed record ConnectivityProbe(string? Receipt, string? Delivery);

    private static async Task<IResult> TestAsync(ConnectivityProbe input, IConfiguration config,
        IWebHostEnvironment env, NpgsqlDataSource db, CancellationToken ct)
    {
        if (!Enabled(config, env) || !Configured(config))
            return Results.Conflict(new { code = "CARRIER_NOT_CONFIGURED_OR_DISABLED" });
        HttpRequestMessage request;
        try
        {
            request = HapagLloydCommercialScheduleRequest.Routes(input.Receipt ?? "", input.Delivery ?? "",
                config[Prefix + "ClientId"]!, config[Prefix + "ClientSecret"]!, limit: 1);
        }
        catch (ArgumentException) { return Results.BadRequest(new { code = "INVALID_CARRIER_REQUEST" }); }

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
                return Results.Ok(new { connected = true, routeCount = doc.RootElement.GetArrayLength(),
                    checkedAt = DateTimeOffset.UtcNow });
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
