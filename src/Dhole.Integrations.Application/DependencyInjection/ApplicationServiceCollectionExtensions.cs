using CustomCodeFramework.Cqrs.DependencyInjection;
using CustomCodeFramework.Validation.DependencyInjection;
using Dhole.Integrations.Application.Features.Webhooks;
using Microsoft.Extensions.DependencyInjection;
namespace Dhole.Integrations.Application.DependencyInjection;
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        var assembly = typeof(ServiceCollectionExtensions).Assembly;
        services.AddCustomCodeValidation(assembly);
        services.AddCustomCodeCqrs(assembly);
        services.AddCustomCodeCqrsBehaviors();
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<WebhookReceiver>();
        return services;
    }
}
