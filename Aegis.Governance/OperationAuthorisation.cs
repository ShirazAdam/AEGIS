namespace Aegis.Governance;

public sealed class OperationAuthorisation :
    IToolAuthorisation,
    IAgentAuthorisation,
    IModelAuthorisation,
    IMcpServerAuthorisation
{
    private readonly CapabilityGuard _capabilityGuard;

    public OperationAuthorisation(IAuthorisationService authorisationService) =>
        _capabilityGuard = new CapabilityGuard(authorisationService);

    public ValueTask<AuthorisationDecision> AuthoriseAsync(
        ExecutionScope scope,
        string toolId,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default) =>
        AuthoriseAsync(scope, Capability.InvokeTool, GovernanceResourceKind.Tool, toolId, executionNodeId, cancellationToken);

    ValueTask<AuthorisationDecision> IAgentAuthorisation.AuthoriseAsync(
        ExecutionScope scope,
        string agentId,
        Guid? executionNodeId,
        CancellationToken cancellationToken) =>
        AuthoriseAsync(scope, Capability.InvokeAgent, GovernanceResourceKind.Agent, agentId, executionNodeId, cancellationToken);

    ValueTask<AuthorisationDecision> IModelAuthorisation.AuthoriseAsync(
        ExecutionScope scope,
        string modelId,
        Guid? executionNodeId,
        CancellationToken cancellationToken) =>
        AuthoriseAsync(scope, Capability.SelectModel, GovernanceResourceKind.Model, modelId, executionNodeId, cancellationToken);

    ValueTask<AuthorisationDecision> IMcpServerAuthorisation.AuthoriseAsync(
        ExecutionScope scope,
        string serverId,
        Guid? executionNodeId,
        CancellationToken cancellationToken) =>
        AuthoriseAsync(scope, Capability.UseMcpServer, GovernanceResourceKind.McpServer, serverId, executionNodeId, cancellationToken);

    private ValueTask<AuthorisationDecision> AuthoriseAsync(
        ExecutionScope scope,
        Capability capability,
        GovernanceResourceKind resourceKind,
        string resourceId,
        Guid? executionNodeId,
        CancellationToken cancellationToken) =>
        _capabilityGuard.AuthoriseAsync(
            scope,
            capability,
            Resource(scope, resourceKind, resourceId),
            executionNodeId,
            cancellationToken);

    private static GovernanceResource Resource(
        ExecutionScope scope,
        GovernanceResourceKind resourceKind,
        string resourceId)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return new GovernanceResource(scope.TenantId, resourceKind, resourceId);
    }
}

public sealed class GovernedOperationExecutor : IGovernedOperationExecutor
{
    private readonly IAuthorisationService _authorisationService;
    private readonly CapabilityGuard _capabilityGuard;

    public GovernedOperationExecutor(IAuthorisationService authorisationService)
    {
        _authorisationService = authorisationService ?? throw new ArgumentNullException(nameof(authorisationService));
        _capabilityGuard = new CapabilityGuard(authorisationService);
    }

    public ValueTask<TResult> ExecuteAsync<TResult>(
        AuthorisationRequest request,
        Func<CancellationToken, ValueTask<TResult>> operation,
        CancellationToken cancellationToken = default) =>
        ExecuteAfterAuthorisationAsync(
            token => _authorisationService.AuthoriseAsync(request, token),
            operation,
            cancellationToken);

    public ValueTask<TResult> ExecuteCapabilityAsync<TResult>(
        ExecutionScope scope,
        Capability capability,
        GovernanceResource resource,
        Func<CancellationToken, ValueTask<TResult>> operation,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default) =>
        ExecuteAfterAuthorisationAsync(
            token => _capabilityGuard.AuthoriseAsync(scope, capability, resource, executionNodeId, token),
            operation,
            cancellationToken);

    public ValueTask<TResult> ExecuteToolAsync<TResult>(
        ExecutionScope scope,
        string toolId,
        Func<CancellationToken, ValueTask<TResult>> operation,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default) =>
        ExecuteCapabilityAsync(
            scope,
            Capability.InvokeTool,
            Resource(scope, GovernanceResourceKind.Tool, toolId),
            operation,
            executionNodeId,
            cancellationToken);

    public ValueTask<TResult> ExecuteDataAsync<TResult>(
        ExecutionScope scope,
        GovernanceResource resource,
        Func<CancellationToken, ValueTask<TResult>> operation,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default) =>
        ExecuteCapabilityAsync(
            scope,
            Capability.AccessData,
            resource,
            operation,
            executionNodeId,
            cancellationToken);

    public ValueTask<TResult> ExecuteAgentAsync<TResult>(
        ExecutionScope scope,
        string agentId,
        Func<CancellationToken, ValueTask<TResult>> operation,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default) =>
        ExecuteCapabilityAsync(
            scope,
            Capability.InvokeAgent,
            Resource(scope, GovernanceResourceKind.Agent, agentId),
            operation,
            executionNodeId,
            cancellationToken);

    public ValueTask<TResult> ExecuteModelSelectionAsync<TResult>(
        ExecutionScope scope,
        string modelId,
        Func<CancellationToken, ValueTask<TResult>> operation,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default) =>
        ExecuteCapabilityAsync(
            scope,
            Capability.SelectModel,
            Resource(scope, GovernanceResourceKind.Model, modelId),
            operation,
            executionNodeId,
            cancellationToken);

    public ValueTask<TResult> ExecuteMcpServerAsync<TResult>(
        ExecutionScope scope,
        string serverId,
        Func<CancellationToken, ValueTask<TResult>> operation,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default) =>
        ExecuteCapabilityAsync(
            scope,
            Capability.UseMcpServer,
            Resource(scope, GovernanceResourceKind.McpServer, serverId),
            operation,
            executionNodeId,
            cancellationToken);

    private async ValueTask<TResult> ExecuteAfterAuthorisationAsync<TResult>(
        Func<CancellationToken, ValueTask<AuthorisationDecision>> authorise,
        Func<CancellationToken, ValueTask<TResult>> operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authorise);
        ArgumentNullException.ThrowIfNull(operation);
        cancellationToken.ThrowIfCancellationRequested();
        var decision = await authorise(cancellationToken);
        if (!decision.IsAllowed)
        {
            throw new AuthorisationDeniedException(decision);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return await operation(cancellationToken);
    }

    private static GovernanceResource Resource(
        ExecutionScope scope,
        GovernanceResourceKind resourceKind,
        string resourceId)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return new GovernanceResource(scope.TenantId, resourceKind, resourceId);
    }
}
