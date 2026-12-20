namespace Aegis.Governance;

public sealed class ScopeManager : IScopeManager
{
    private readonly ITrustedExecutionIdentityAccessor _identityAccessor;
    private readonly IExecutionScopeGrantResolver _grantResolver;

    public ScopeManager(
        ITrustedExecutionIdentityAccessor identityAccessor,
        IExecutionScopeGrantResolver grantResolver)
    {
        _identityAccessor = identityAccessor ?? throw new ArgumentNullException(nameof(identityAccessor));
        _grantResolver = grantResolver ?? throw new ArgumentNullException(nameof(grantResolver));
    }

    public async ValueTask<ExecutionScope> ResolveAsync(
        Guid tenantId,
        string subjectId,
        CancellationToken cancellationToken = default)
    {
        return await ResolveCoreAsync(tenantId, subjectId, null, cancellationToken);
    }

    public async ValueTask<ExecutionScope> ResolveForExecutionAsync(
        Guid tenantId,
        string subjectId,
        Guid executionId,
        CancellationToken cancellationToken = default)
    {
        if (executionId == Guid.Empty)
        {
            throw new ArgumentException("An execution identifier is required.", nameof(executionId));
        }

        return await ResolveCoreAsync(tenantId, subjectId, executionId, cancellationToken);
    }

    private async ValueTask<ExecutionScope> ResolveCoreAsync(
        Guid tenantId,
        string subjectId,
        Guid? executionId,
        CancellationToken cancellationToken)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("A tenant identifier is required.", nameof(tenantId));
        }

        GovernanceValidation.Required(subjectId, nameof(subjectId));
        cancellationToken.ThrowIfCancellationRequested();

        var currentIdentity = await _identityAccessor.GetCurrentIdentityAsync(cancellationToken);
        if (currentIdentity is null ||
            currentIdentity.TenantId != tenantId ||
            !StringComparer.Ordinal.Equals(currentIdentity.SubjectId, subjectId))
        {
            return ExecutionScope.Denied(tenantId, subjectId, executionId);
        }

        var grant = await _grantResolver.ResolveAsync(currentIdentity, cancellationToken);
        if (grant is null)
        {
            return ExecutionScope.Denied(tenantId, subjectId, executionId);
        }

        if (grant.Identity.TenantId != tenantId ||
            !StringComparer.Ordinal.Equals(grant.Identity.SubjectId, subjectId) ||
            grant.Identity.ActorKind != currentIdentity.ActorKind ||
            !StringComparer.Ordinal.Equals(grant.Identity.ActorId, currentIdentity.ActorId))
        {
            throw new InvalidOperationException("The trusted grant resolver returned a mismatched tenant or subject.");
        }

        var identity = grant.Identity;
        var agentBoundary = identity.ActorKind == GovernanceActorKind.Agent
            ? new AgentBoundary(
                identity.ActorId,
                grant.AllowedChildAgentIds,
                delegationDepth: 0,
                grant.MaximumAgentDelegationDepth)
            : null;

        return new ExecutionScope(
            Guid.NewGuid(),
            executionId ?? Guid.NewGuid(),
            parentScopeId: null,
            identity,
            isAuthenticated: true,
            grant.RoleIds,
            grant.CapabilityIds,
            grant.Permissions,
            grant.ResourceBoundaries,
            agentBoundary,
            grant.MaximumAgentDelegationDepth,
            grant.MaximumDataClassification);
    }

    public ExecutionScope CreateAgentScope(ExecutionScope parent, AgentScopeDelegationRequest request)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(request);
        return CreateAgentScope(
            parent,
            new AgentIdentity(parent.TenantId, parent.SubjectId, request.AgentId),
            request);
    }

    public ExecutionScope CreateAgentScope(
        ExecutionScope parent,
        AgentIdentity agentIdentity,
        AgentScopeDelegationRequest request)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(agentIdentity);
        ArgumentNullException.ThrowIfNull(request);
        if (!parent.IsAuthenticated)
        {
            throw new InvalidOperationException("Unauthenticated scopes cannot delegate agent authority.");
        }

        if (agentIdentity.TenantId != parent.TenantId ||
            !StringComparer.Ordinal.Equals(agentIdentity.SubjectId, parent.SubjectId) ||
            !StringComparer.Ordinal.Equals(agentIdentity.AgentId, request.AgentId))
        {
            throw new InvalidOperationException("The agent identity must remain within the parent tenant, subject and requested agent.");
        }

        var target = new GovernanceResourceBoundary(GovernanceResourceKind.Agent, request.AgentId);
        if (!parent.ResourceBoundaries.Contains(target))
        {
            throw new InvalidOperationException("The parent scope does not contain the requested agent boundary.");
        }

        var depth = parent.AgentBoundary?.DelegationDepth ?? 0;
        var maximumDepth = parent.AgentBoundary?.MaximumDelegationDepth ?? parent.MaximumAgentDelegationDepth;
        if (depth >= maximumDepth)
        {
            throw new InvalidOperationException("The maximum agent delegation depth has been reached.");
        }

        if (parent.ActorKind == GovernanceActorKind.Agent &&
            (parent.AgentBoundary is null || !parent.AgentBoundary.AllowsChild(request.AgentId)))
        {
            throw new InvalidOperationException("An agent cannot delegate outside its assigned child-agent boundary.");
        }

        RequireSubset(request.RoleIds, parent.RoleIds, "Role");
        RequireSubset(request.CapabilityIds, parent.CapabilityIds, "Capability");
        RequirePermissionSubset(request.Permissions, parent.Permissions);
        RequireSubset(request.ResourceBoundaries, parent.ResourceBoundaries, "Resource");
        if (request.AllowedChildAgentIds.Any(childId =>
                !parent.ResourceBoundaries.Contains(new GovernanceResourceBoundary(GovernanceResourceKind.Agent, childId))) ||
            (parent.AgentBoundary is not null &&
             request.AllowedChildAgentIds.Any(childId => !parent.AgentBoundary.AllowedChildAgentIds.Contains(childId))))
        {
            throw new InvalidOperationException("A delegated agent cannot receive child-agent boundaries absent from its parent.");
        }

        if (request.MaximumDataClassification > parent.MaximumDataClassification)
        {
            throw new InvalidOperationException("A delegated agent cannot raise its data-classification ceiling.");
        }

        var childIdentity = agentIdentity.ToExecutionIdentity();
        var childBoundary = new AgentBoundary(
            request.AgentId,
            request.AllowedChildAgentIds,
            depth + 1,
            maximumDepth);

        return new ExecutionScope(
            Guid.NewGuid(),
            parent.ExecutionId,
            parent.Id,
            childIdentity,
            isAuthenticated: true,
            request.RoleIds,
            request.CapabilityIds,
            request.Permissions,
            request.ResourceBoundaries,
            childBoundary,
            maximumDepth,
            request.MaximumDataClassification);
    }

    private static void RequireSubset<T>(IReadOnlySet<T> requested, IReadOnlySet<T> granted, string name)
    {
        if (requested.Any(item => !granted.Contains(item)))
        {
            throw new InvalidOperationException($"A delegated agent cannot receive {name.ToLowerInvariant()}s absent from its parent.");
        }
    }

    private static void RequirePermissionSubset(
        IReadOnlySet<GovernancePermission> requested,
        IReadOnlySet<GovernancePermission> granted)
    {
        if (requested.Any(permission => !granted.Any(permission.IsSubsetOf)))
        {
            throw new InvalidOperationException("A delegated agent cannot receive permissions broader than its parent.");
        }
    }
}
