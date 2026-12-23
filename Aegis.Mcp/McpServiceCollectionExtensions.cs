using Aegis.Agents;
using Aegis.Audit;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Aegis.Mcp;

public static class McpServiceCollectionExtensions
{
    public static IServiceCollection AddAegisMcp(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<OperationAuthorisation>();
        services.TryAddSingleton<IAgentAuthorisation>(provider =>
            provider.GetRequiredService<OperationAuthorisation>());
        services.TryAddSingleton<IMcpServerAuthorisation>(provider =>
            provider.GetRequiredService<OperationAuthorisation>());
        services.TryAddSingleton<IToolAuthorisation>(provider =>
            provider.GetRequiredService<OperationAuthorisation>());
        services.TryAddSingleton<IMcpRegistry>(provider => new McpRegistry(
            provider.GetServices<IMcpServer>(),
            provider.GetRequiredService<ICurrentExecutionScopeAccessor>(),
            provider.GetRequiredService<ICurrentAgentIdentityAccessor>(),
            provider.GetRequiredService<IAgentAuthorisation>(),
            provider.GetRequiredService<IMcpServerAuthorisation>(),
            provider.GetRequiredService<IToolAuthorisation>(),
            provider.GetRequiredService<IGovernedOperationExecutor>(),
            provider.GetRequiredService<IAuditEventStore>(),
            provider.GetService<IExecutionGraph>()));
        return services;
    }
}
