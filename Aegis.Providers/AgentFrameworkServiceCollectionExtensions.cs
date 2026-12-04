using Aegis.Agents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Aegis.Providers;

public static class AgentFrameworkServiceCollectionExtensions
{
    public static IServiceCollection AddAegisAgentFramework(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<AgentFrameworkAgentFactory>();
        services.TryAddSingleton<ICurrentAgentIdentityAccessor, AgentFrameworkCurrentAgentIdentityAccessor>();
        return services;
    }
}
