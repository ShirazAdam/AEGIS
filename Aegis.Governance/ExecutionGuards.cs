namespace Aegis.Governance;

public sealed class ScopeGuard
{
    public string? GetDenialReason(AuthorisationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var scope = request.Scope;
        var resource = request.Resource;

        if (!scope.IsAuthenticated)
        {
            return "IdentityNotAuthenticated";
        }

        if (scope.TenantId != resource.TenantId)
        {
            return "TenantBoundaryDenied";
        }

        if (!scope.Contains(resource))
        {
            return "ScopeBoundaryDenied";
        }

        if (scope.ActorKind == GovernanceActorKind.Agent &&
            request.Action == GovernanceActions.InvokeAgent &&
            (scope.AgentBoundary is null || !scope.AgentBoundary.AllowsChild(resource.Id)))
        {
            return "AgentBoundaryDenied";
        }

        return null;
    }
}

public sealed class CapabilityGuard
{
    private readonly IAuthorisationService _authorisationService;

    public CapabilityGuard(IAuthorisationService authorisationService) =>
        _authorisationService = authorisationService ?? throw new ArgumentNullException(nameof(authorisationService));

    public ValueTask<AuthorisationDecision> AuthoriseAsync(
        ExecutionScope scope,
        Capability capability,
        GovernanceResource resource,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(resource);
        var action = GetAction(capability, resource.Kind);
        return _authorisationService.AuthoriseAsync(
            new AuthorisationRequest(scope, action, resource, executionNodeId),
            cancellationToken);
    }

    public async ValueTask<AuthorisationDecision> DemandAsync(
        ExecutionScope scope,
        Capability capability,
        GovernanceResource resource,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default)
    {
        var decision = await AuthoriseAsync(
            scope,
            capability,
            resource,
            executionNodeId,
            cancellationToken);
        if (!decision.IsAllowed)
        {
            throw new AuthorisationDeniedException(decision);
        }

        return decision;
    }

    private static string GetAction(Capability capability, GovernanceResourceKind resourceKind) =>
        capability switch
        {
            Capability.DiscoverDataSources when resourceKind == GovernanceResourceKind.DataSource =>
                GovernanceActions.DiscoverData,
            Capability.GenerateDataContext when resourceKind == GovernanceResourceKind.DataAsset =>
                GovernanceActions.GenerateDataContext,
            Capability.ReadDataField when resourceKind == GovernanceResourceKind.DataField =>
                GovernanceActions.ReadDataField,
            Capability.AccessData when resourceKind is
                GovernanceResourceKind.DataSource or
                GovernanceResourceKind.DataAsset or
                GovernanceResourceKind.DataField or
                GovernanceResourceKind.ExecutionEntity =>
                GovernanceActions.AccessData,
            Capability.ManageExecution when resourceKind == GovernanceResourceKind.ExecutionEntity =>
                GovernanceActions.ManageExecution,
            Capability.InvokeTool when resourceKind == GovernanceResourceKind.Tool =>
                GovernanceActions.InvokeTool,
            Capability.InvokeAgent when resourceKind == GovernanceResourceKind.Agent =>
                GovernanceActions.InvokeAgent,
            Capability.SelectModel when resourceKind == GovernanceResourceKind.Model =>
                GovernanceActions.SelectModel,
            Capability.UseMcpServer when resourceKind == GovernanceResourceKind.McpServer =>
                GovernanceActions.UseMcpServer,
            _ => throw new ArgumentException(
                $"Capability '{capability}' cannot be used with resource kind '{resourceKind}'.",
                nameof(resourceKind))
        };
}
