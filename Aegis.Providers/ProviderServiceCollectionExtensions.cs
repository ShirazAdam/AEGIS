using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Aegis.Providers;

public static class ProviderServiceCollectionExtensions
{
    public static IServiceCollection AddAegisProviderFramework(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<ProviderRegistry>();
        services.TryAddSingleton<ProviderExecutionService>();
        services.TryAddSingleton<ProviderBackedAgentFactory>();
        return services;
    }
}
