using Aegis.Governance;

namespace Aegis.Orleans;

public sealed class GovernedRuntimeOperationAuthorizer : IRuntimeOperationAuthorizer
{
    private readonly ICurrentExecutionScopeAccessor _scopeAccessor;
    private readonly IGovernedOperationExecutor _operationExecutor;

    public GovernedRuntimeOperationAuthorizer(
        ICurrentExecutionScopeAccessor scopeAccessor,
        IGovernedOperationExecutor operationExecutor)
    {
        _scopeAccessor = scopeAccessor ?? throw new ArgumentNullException(nameof(scopeAccessor));
        _operationExecutor = operationExecutor ?? throw new ArgumentNullException(nameof(operationExecutor));
    }

    public async ValueTask<TResult> ExecuteAsync<TResult>(
        Guid tenantId,
        Guid executionId,
        RuntimeEntityKind entityKind,
        Guid entityId,
        bool write,
        Func<CancellationToken, ValueTask<TResult>> operation,
        CancellationToken cancellationToken = default)
    {
        if (tenantId == Guid.Empty || executionId == Guid.Empty || entityId == Guid.Empty)
        {
            throw new ArgumentException("Runtime operations require tenant, execution and entity identifiers.");
        }

        ArgumentNullException.ThrowIfNull(operation);
        cancellationToken.ThrowIfCancellationRequested();

        var scope = await GetRequiredScopeAsync(tenantId, executionId, cancellationToken);

        var (capability, resourceKind, resourceId) = entityKind switch
        {
            RuntimeEntityKind.DataAsset =>
                (Capability.AccessData, GovernanceResourceKind.DataAsset, entityId.ToString("D")),
            RuntimeEntityKind.GoalDispatch =>
                (Capability.ManageExecution, GovernanceResourceKind.ExecutionEntity,
                    Aegis.Orchestration.GoalSubmissionService.SubmissionResourceId),
            _ =>
                (write ? Capability.ManageExecution : Capability.AccessData,
                    GovernanceResourceKind.ExecutionEntity, $"{entityKind}:{entityId:D}")
        };

        return await _operationExecutor.ExecuteCapabilityAsync(
            scope,
            capability,
            new GovernanceResource(tenantId, resourceKind, resourceId),
            operation,
            cancellationToken: cancellationToken);
    }

    public async ValueTask<string> GetRequiredActorIdAsync(
        Guid tenantId,
        Guid executionId,
        CancellationToken cancellationToken = default)
    {
        var scope = await GetRequiredScopeAsync(tenantId, executionId, cancellationToken);
        return scope.ActorId;
    }

    private async ValueTask<ExecutionScope> GetRequiredScopeAsync(
        Guid tenantId,
        Guid executionId,
        CancellationToken cancellationToken)
    {
        var scope = await _scopeAccessor.GetCurrentScopeAsync(cancellationToken);
        if (scope is null ||
            !scope.IsAuthenticated ||
            scope.TenantId != tenantId ||
            scope.ExecutionId != executionId)
        {
            throw new InvalidOperationException(
                "A trusted, authenticated execution scope matching the runtime request is required.");
        }

        return scope;
    }
}

public static class RuntimeGrainKey
{
    public static string Create(Guid tenantId, Guid entityId)
    {
        if (tenantId == Guid.Empty || entityId == Guid.Empty)
        {
            throw new ArgumentException("Tenant and entity identifiers must not be empty.");
        }

        return $"{tenantId:N}/{entityId:N}";
    }

    public static (Guid TenantId, Guid EntityId) Parse(string value)
    {
        var parts = value.Split('/');
        if (parts.Length != 2 ||
            !Guid.TryParseExact(parts[0], "N", out var tenantId) ||
            !Guid.TryParseExact(parts[1], "N", out var entityId) ||
            tenantId == Guid.Empty ||
            entityId == Guid.Empty)
        {
            throw new InvalidOperationException("The Orleans grain key must contain a tenant and entity GUID.");
        }

        return (tenantId, entityId);
    }
}
