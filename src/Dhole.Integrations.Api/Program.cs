using CustomCodeFramework.Api.DependencyInjection;
using CustomCodeFramework.Api.Swagger;
using Dhole.Integrations.Api.Endpoints;
using Dhole.Integrations.Application.DependencyInjection;
using Dhole.Integrations.Persistence.DependencyInjection;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCustomCodeApiWithSwagger(title: "Dhole Integrations Service", version: "v1");
builder.Services.AddApplication();
builder.Services.AddPersistence(builder.Configuration);
// Independent provider-token validation. Never authorize an employee JWT as a webhook client.
var enabled = builder.Configuration.GetValue<bool>("Webhooks:Enabled");
var staffKey = builder.Configuration["Auth:Jwt:SecretKey"];
if (string.IsNullOrWhiteSpace(staffKey) || System.Text.Encoding.UTF8.GetByteCount(staffKey) < 32)
    throw new InvalidOperationException("Employee JWT signing key required");
var staffIssuer = builder.Configuration["Auth:Jwt:Issuer"] ?? "DholeAuthService";
var staffAudience = builder.Configuration["Auth:Jwt:Audience"] ?? "DholeEcosystem";
builder.Services.AddAuthentication().AddJwtBearer("WebhookStaff", options =>
{
    options.MapInboundClaims = false;
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true, ValidIssuer = staffIssuer,
        ValidateAudience = true, ValidAudience = staffAudience,
        ValidateIssuerSigningKey = true, IssuerSigningKey = new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(staffKey)),
        ValidateLifetime = true, RequireExpirationTime = true, RequireSignedTokens = true,
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256], ClockSkew = TimeSpan.FromSeconds(30)
    };
});
builder.Services.AddAuthorization(options => options.AddPolicy("WebhookStaffRead", policy =>
{
    policy.AddAuthenticationSchemes("WebhookStaff");
    policy.RequireAuthenticatedUser();
    policy.RequireAssertion(ctx => !ctx.User.HasClaim("token_use", "webhook_client") &&
        ctx.User.Claims.Where(c => c.Type is "scope" or "scp" or "scopes")
            .SelectMany(c => c.Value.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries))
            .Contains("integrations.webhooks.read", StringComparer.Ordinal));
}));
builder.Services.AddAuthorization(options => options.AddPolicy("WebhookStaffManage", policy =>
{
    policy.AddAuthenticationSchemes("WebhookStaff");
    policy.RequireAuthenticatedUser();
    policy.RequireAssertion(ctx => !ctx.User.HasClaim("token_use", "webhook_client") &&
        ctx.User.Claims.Where(c => c.Type is "scope" or "scp" or "scopes")
            .SelectMany(c => c.Value.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries))
            .Contains("integrations.webhooks.manage", StringComparer.Ordinal));
}));
var legacyJwtEnabled = enabled && !string.IsNullOrWhiteSpace(builder.Configuration["Webhooks:SigningKeyBase64"]);
if (legacyJwtEnabled)
{
    var issuer = builder.Configuration["Webhooks:Issuer"] ?? throw new InvalidOperationException("Webhook issuer required");
    var audience = builder.Configuration["Webhooks:Audience"] ?? throw new InvalidOperationException("Webhook audience required");
    var key = Convert.FromBase64String(builder.Configuration["Webhooks:SigningKeyBase64"] ?? throw new InvalidOperationException("Webhook signing key required"));
    if (key.Length < 32) throw new InvalidOperationException("Webhook signing key too short");
    builder.Services.AddAuthentication().AddJwtBearer("WebhookClient", options =>
    {
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true, ValidIssuer = issuer,
            ValidateAudience = true, ValidAudience = audience,
            ValidateIssuerSigningKey = true, IssuerSigningKey = new SymmetricSecurityKey(key),
            ValidateLifetime = true, RequireExpirationTime = true, RequireSignedTokens = true,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256], ClockSkew = TimeSpan.FromSeconds(30)
        };
    });
}
else builder.Services.AddAuthentication();
builder.Services.AddAuthorization(options => options.AddPolicy("WebhookClient", policy =>
{
    if (legacyJwtEnabled) policy.AddAuthenticationSchemes("WebhookClient");
    policy.RequireAuthenticatedUser();
    policy.RequireAssertion(ctx => legacyJwtEnabled &&
        ctx.User.FindAll("scope").SelectMany(c=>c.Value.Split(' ',StringSplitOptions.RemoveEmptyEntries))
            .Contains("integrations.webhooks.deliver",StringComparer.Ordinal) &&
        ctx.User.HasClaim("token_use","webhook_client"));
}));
var app = builder.Build();
app.UseCustomCodeApi();
app.UseAuthentication();
app.UseAuthorization();
var runtimeVersion = typeof(Program).Assembly.GetName().Version!.ToString(3);
object HealthResponse(string status) => new { service = "DholeIntegrationsService", status, version = runtimeVersion, webhookIngressEnabled = enabled };
app.MapGet("/health", () => Results.Ok(HealthResponse("Healthy"))).AllowAnonymous();
app.MapGet("/ready", async (NpgsqlDataSource db, CancellationToken ct) =>
{
    try { await using var cmd = db.CreateCommand("SELECT to_regclass('integrations.webhook_oauth_credentials') IS NOT NULL AND to_regclass('integrations.webhook_oauth_tokens') IS NOT NULL AND to_regclass('integrations.subscriptions') IS NOT NULL"); if (await cmd.ExecuteScalarAsync(ct) is not true) return Results.Json(HealthResponse("Unhealthy"), statusCode: StatusCodes.Status503ServiceUnavailable); return Results.Ok(HealthResponse("Healthy")); }
    catch (NpgsqlException) { return Results.Json(HealthResponse("Unhealthy"), statusCode: StatusCodes.Status503ServiceUnavailable); }
}).AllowAnonymous();
app.MapWebhookManagementEndpoints(enabled, runtimeVersion);
app.MapCarrierScheduleEndpoints();
if (enabled) { app.MapWebhookTokenEndpoint(); app.MapWebhookEndpoints(legacyJwtEnabled); }
if (app.Environment.IsDevelopment()) app.UseCustomCodeSwagger();
app.Run();
public partial class Program { }
