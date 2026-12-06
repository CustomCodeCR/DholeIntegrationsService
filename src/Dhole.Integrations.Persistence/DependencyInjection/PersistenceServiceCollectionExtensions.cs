using Dhole.Integrations.Application.Features.Webhooks;
using Dhole.Integrations.Persistence.Repositories;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
namespace Dhole.Integrations.Persistence.DependencyInjection;
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPersistence(this IServiceCollection services, IConfiguration config)
    {
        var connectionString = config["Postgres:ConnectionString"];
        if (string.IsNullOrWhiteSpace(connectionString)) throw new InvalidOperationException("Postgres connection required.");
        services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
        services.AddScoped<IWebhookReceiptStore, PostgresWebhookRepository>();
        services.AddScoped<ISubscriptionReader, PostgresWebhookRepository>();
        return services;
    }
}
