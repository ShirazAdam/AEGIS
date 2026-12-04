namespace Aegis.Governance;

public sealed class OperationAuthorisation :
    IToolAuthorisation,
    IAgentAuthorisation,
    IModelAuthorisation,
    IMcpServerAuthorisation
{
    private readonly IAuthorisationService _authorisationService;

    public OperationAuthorisation(IAuthorisationService authorisationService) =>
        _authorisationService = authorisationService ?? throw new ArgumentNullException(nameof(authorisationService));

    public ValueTask<AuthorisationDecision> AuthoriseAsync(
        ExecutionScope scope,
        string toolId,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default) =>
        AuthoriseAsync(scope, GovernanceActions.InvokeTool, GovernanceResourceKind.Tool, toolId, executionNodeId, cancellationToken);

    ValueTask<AuthorisationDecision> IAgentAuthorisation.AuthoriseAsync(
        ExecutionScope scope,
        string agentId,
        Guid? executionNodeId,
        CancellationToken cancellationToken) =>
        AuthoriseAsync(scope, GovernanceActions.InvokeAgent, GovernanceResourceKind.Agent, agentId, executionNodeId, cancellationToken);

    ValueTask<AuthorisationDecision> IModelAuthorisation.AuthoriseAsync(
        ExecutionScope scope,
        string modelId,
        Guid? executionNodeId,
        CancellationToken cancellationToken) =>
        AuthoriseAsync(scope, GovernanceActions.SelectModel, GovernanceResourceKind.Model, modelId, executionNodeId, cancellationToken);

    ValueTask<AuthorisationDecision> IMcpServerAuthorisation.AuthoriseAsync(
        ExecutionScope scope,
        string serverId,
        Guid? executionNodeId,
        CancellationToken cancellationToken) =>
        AuthoriseAsync(scope, GovernanceActions.UseMcpServer, GovernanceResourceKind.McpServer, serverId, executionNodeId, cancellationToken);

    private ValueTask<AuthorisationDecision> AuthoriseAsync(
        ExecutionScope scope,
        string action,
        GovernanceResourceKind resourceKind,
        string resourceId,
        Guid? executionNodeId,
        CancellationToken cancellationToken) =>
        _authorisationService.AuthoriseAsync(
            new AuthorisationRequest(
                scope,
                action,
                Resource(scope, resourceKind, resourceId),
                executionNodeId),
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

    public GovernedOperationExecutor(IAuthorisationService authorisationService) =>
        _authorisationService = authorisationService ?? throw new ArgumentNullException(nameof(authorisationService));

    public ValueTask<TResult> ExecuteAsync<TResult>(
        AuthorisationRequest request,
        Func<CancellationToken, ValueTask<TResult>> operation,
        CancellationToken cancellationToken = default) =>
        ExecuteAfterAuthorisationAsync(request, operation, cancellationToken);

    public ValueTask<TResult> ExecuteToolAsync<TResult>(
        ExecutionScope scope,
        string toolId,
        Func<CancellationToken, ValueTask<TResult>> operation,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(
            new AuthorisationRequest(
                scope,
                GovernanceActions.InvokeTool,
                Resource(scope, GovernanceResourceKind.Tool, toolId),
                executionNodeId),
            operation,
            cancellationToken);

    public ValueTask<TResult> ExecuteDataAsync<TResult>(
        ExecutionScope scope,
        GovernanceResource resource,
        Func<CancellationToken, ValueTask<TResult>> operation,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(
            new AuthorisationRequest(scope, GovernanceActions.AccessData, resource, executionNodeId),
            operation,
            cancellationToken);

    public ValueTask<TResult> ExecuteAgentAsync<TResult>(
        ExecutionScope scope,
        string agentId,
        Func<CancellationToken, ValueTask<TResult>> operation,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(
            new AuthorisationRequest(
                scope,
                GovernanceActions.InvokeAgent,
                Resource(scope, GovernanceResourceKind.Agent, agentId),
                executionNodeId),
            operation,
            cancellationToken);

    public ValueTask<TResult> ExecuteModelSelectionAsync<TResult>(
        ExecutionScope scope,
        string modelId,
        Func<CancellationToken, ValueTask<TResult>> operation,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(
            new AuthorisationRequest(
                scope,
                GovernanceActions.SelectModel,
                Resource(scope, GovernanceResourceKind.Model, modelId),
                executionNodeId),
            operation,
            cancellationToken);

    public ValueTask<TResult> ExecuteMcpServerAsync<TResult>(
        ExecutionScope scope,
        string serverId,
        Func<CancellationToken, ValueTask<TResult>> operation,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(
            new AuthorisationRequest(
                scope,
                GovernanceActions.UseMcpServer,
                Resource(scope, GovernanceResourceKind.McpServer, serverId),
                executionNodeId),
            operation,
            cancellationToken);

    private async ValueTask<TResult> ExecuteAfterAuthorisationAsync<TResult>(
        AuthorisationRequest request,
        Func<CancellationToken, ValueTask<TResult>> operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        cancellationToken.ThrowIfCancellationRequested();
        var decision = await _authorisationService.AuthoriseAsync(request, cancellationToken);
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
