using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Aegis.Models;

namespace Aegis.Providers;

public static class ProviderServiceCollectionExtensions
{
    public static IServiceCollection AddAegisProviderFramework(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<ProviderRegistry>();
        services.TryAddSingleton<ProviderExecutionService>();
        services.TryAddSingleton<ProviderBackedAgentFactory>();
        services.TryAddSingleton<ProviderFrameworkReasoning>();
        return services;
    }

    public static IServiceCollection AddAegisModelRouting(
        this IServiceCollection services,
        IEnumerable<ModelCapability> capabilityProfiles)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(capabilityProfiles);
        services.AddAegisProviderFramework();
        services.TryAddSingleton(new ModelCapabilityCatalogue(capabilityProfiles));
        services.TryAddSingleton<IModelRouter, ModelRouter>();
        return services;
    }
}
