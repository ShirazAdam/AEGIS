using Aegis.Audit;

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
    private readonly IAuditEventStore _auditEventStore;

    public GovernedOperationExecutor(
        IAuthorisationService authorisationService,
        IAuditEventStore auditEventStore)
    {
        _authorisationService = authorisationService ?? throw new ArgumentNullException(nameof(authorisationService));
        _auditEventStore = auditEventStore ?? throw new ArgumentNullException(nameof(auditEventStore));
        _capabilityGuard = new CapabilityGuard(authorisationService);
    }

    public ValueTask<TResult> ExecuteAsync<TResult>(
        AuthorisationRequest request,
        Func<CancellationToken, ValueTask<TResult>> operation,
        CancellationToken cancellationToken = default) =>
        ExecuteAfterAuthorisationAsync(
            token => _authorisationService.AuthoriseAsync(request, token),
            request.Scope,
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
            scope,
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
        ExecutionScope scope,
        Func<CancellationToken, ValueTask<TResult>> operation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authorise);
        ArgumentNullException.ThrowIfNull(operation);
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(scope);
        var decision = await authorise(cancellationToken);
        if (!decision.IsAllowed)
        {
            throw new AuthorisationDeniedException(decision);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var request = decision.Request;
        var operationId = Guid.NewGuid();
        var kind = EventKind(request.Resource.Kind);
        var started = new GovernedOperationEvent(
            kind,
            request.Action,
            request.Resource.Kind.ToString(),
            request.Resource.Id,
            operationId,
            AuditEventPhase.Started).ToAuditEvent(scope.TenantId, scope.ExecutionId, scope.ActorId);
        await _auditEventStore.AppendAsync(started, cancellationToken);

        try
        {
            var result = await operation(cancellationToken);
            await _auditEventStore.AppendAsync(
                new GovernedOperationEvent(
                    kind,
                    request.Action,
                    request.Resource.Kind.ToString(),
                    request.Resource.Id,
                    operationId,
                    AuditEventPhase.Completed)
                    .ToAuditEvent(scope.TenantId, scope.ExecutionId, scope.ActorId),
                CancellationToken.None);
            return result;
        }
        catch (Exception operationException)
        {
            try
            {
                await _auditEventStore.AppendAsync(
                    new GovernedOperationEvent(
                        kind,
                        request.Action,
                        request.Resource.Kind.ToString(),
                        request.Resource.Id,
                        operationId,
                        AuditEventPhase.Failed,
                        operationException is OperationCanceledException ? "Cancelled" : "Failed")
                        .ToAuditEvent(scope.TenantId, scope.ExecutionId, scope.ActorId),
                    CancellationToken.None);
            }
            catch (Exception auditException)
            {
                throw new AggregateException(
                    "The governed operation failed and its terminal audit event could not be persisted.",
                    operationException,
                    auditException);
            }

            throw;
        }
    }

    private static AuditEventKind EventKind(GovernanceResourceKind resourceKind) =>
        resourceKind switch
        {
            GovernanceResourceKind.Tool => AuditEventKind.Tool,
            GovernanceResourceKind.DataSource or GovernanceResourceKind.DataAsset or GovernanceResourceKind.DataField =>
                AuditEventKind.DataAccess,
            GovernanceResourceKind.Agent => AuditEventKind.Agent,
            GovernanceResourceKind.Model => AuditEventKind.Model,
            GovernanceResourceKind.McpServer => AuditEventKind.Mcp,
            GovernanceResourceKind.ExecutionEntity => AuditEventKind.Task,
            _ => throw new ArgumentOutOfRangeException(nameof(resourceKind))
        };

    private static GovernanceResource Resource(
        ExecutionScope scope,
        GovernanceResourceKind resourceKind,
        string resourceId)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return new GovernanceResource(scope.TenantId, resourceKind, resourceId);
    }
}
