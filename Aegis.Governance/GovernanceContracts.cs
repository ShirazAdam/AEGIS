using System.Collections.Frozen;
using System.Collections.ObjectModel;
using Aegis.DataContext;

namespace Aegis.Governance;

public enum GovernanceResourceKind
{
    Tool,
    DataSource,
    DataAsset,
    DataField,
    Agent,
    Model,
    McpServer,
    ExecutionEntity
}

public enum GovernanceActorKind
{
    Unauthenticated,
    Human,
    Service,
    Agent
}

public enum PolicyEffect
{
    Deny,
    Allow
}

public enum Capability
{
    DiscoverDataSources,
    GenerateDataContext,
    ReadDataField,
    AccessData,
    InvokeTool,
    InvokeAgent,
    SelectModel,
    UseMcpServer,
    ManageExecution
}

public sealed record GovernanceResource
{
    public Guid TenantId { get; }
    public GovernanceResourceKind Kind { get; }
    public string Id { get; }
    public IReadOnlyDictionary<string, string> Attributes { get; }

    public GovernanceResource(
        Guid tenantId,
        GovernanceResourceKind kind,
        string id,
        IReadOnlyDictionary<string, string>? attributes = null)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("A resource tenant identifier is required.", nameof(tenantId));
        }

        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown governance resource kind.");
        }

        TenantId = tenantId;
        Kind = kind;
        Id = GovernanceValidation.Required(id, nameof(id));
        Attributes = GovernanceValidation.Snapshot(attributes);
    }
}

public sealed record GovernanceResourceBoundary
{
    public GovernanceResourceKind Kind { get; }
    public string ResourceId { get; }

    public GovernanceResourceBoundary(GovernanceResourceKind kind, string resourceId)
    {
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown governance resource kind.");
        }

        Kind = kind;
        ResourceId = GovernanceValidation.Required(resourceId, nameof(resourceId));
    }

    public bool Contains(GovernanceResource resource) =>
        Kind == resource.Kind && StringComparer.Ordinal.Equals(ResourceId, resource.Id);
}

public sealed record GovernancePermission
{
    public string Action { get; }
    public GovernanceResourceKind ResourceKind { get; }
    public string? ResourceId { get; }

    public GovernancePermission(string action, GovernanceResourceKind resourceKind, string? resourceId = null)
    {
        Action = GovernanceValidation.Token(action, nameof(action));
        if (!Enum.IsDefined(resourceKind))
        {
            throw new ArgumentOutOfRangeException(nameof(resourceKind), resourceKind, "Unknown governance resource kind.");
        }

        ResourceKind = resourceKind;
        ResourceId = resourceId is null ? null : GovernanceValidation.Required(resourceId, nameof(resourceId));
    }

    public bool Matches(string action, GovernanceResource resource) =>
        StringComparer.Ordinal.Equals(Action, action) &&
        ResourceKind == resource.Kind &&
        (ResourceId is null || StringComparer.Ordinal.Equals(ResourceId, resource.Id));

    internal bool IsSubsetOf(GovernancePermission parent) =>
        StringComparer.Ordinal.Equals(Action, parent.Action) &&
        ResourceKind == parent.ResourceKind &&
        (parent.ResourceId is null || StringComparer.Ordinal.Equals(ResourceId, parent.ResourceId));
}

public sealed record CapabilityDefinition
{
    public string Id { get; }
    public IReadOnlySet<GovernancePermission> Permissions { get; }

    public CapabilityDefinition(string id, IEnumerable<GovernancePermission> permissions)
    {
        Id = GovernanceValidation.Token(id, nameof(id));
        Permissions = GovernanceValidation.Snapshot(permissions).ToFrozenSet();
    }
}

public sealed record GovernanceRole
{
    public string Id { get; }
    public IReadOnlySet<string> CapabilityIds { get; }
    public IReadOnlySet<GovernancePermission> Permissions { get; }

    public GovernanceRole(
        string id,
        IEnumerable<string>? capabilityIds = null,
        IEnumerable<GovernancePermission>? permissions = null)
    {
        Id = GovernanceValidation.Token(id, nameof(id));
        CapabilityIds = GovernanceValidation.Snapshot(capabilityIds)
            .Select(capabilityId => GovernanceValidation.Token(capabilityId, nameof(capabilityIds)))
            .ToFrozenSet(StringComparer.Ordinal);
        Permissions = GovernanceValidation.Snapshot(permissions).ToFrozenSet();
    }
}

public sealed record GovernancePolicyRule
{
    public string Id { get; }
    public GovernancePermission Permission { get; }
    public PolicyEffect Effect { get; }
    public IReadOnlySet<string> RequiredRoleIds { get; }
    public IReadOnlySet<string> RequiredCapabilityIds { get; }
    public DataClassification? MaximumDataClassification { get; }
    public string ReasonCode { get; }

    public GovernancePolicyRule(
        string id,
        GovernancePermission permission,
        PolicyEffect effect,
        string reasonCode,
        IEnumerable<string>? requiredRoleIds = null,
        IEnumerable<string>? requiredCapabilityIds = null,
        DataClassification? maximumDataClassification = null)
    {
        Id = GovernanceValidation.Token(id, nameof(id));
        Permission = permission ?? throw new ArgumentNullException(nameof(permission));
        if (!Enum.IsDefined(effect))
        {
            throw new ArgumentOutOfRangeException(nameof(effect), effect, "Unknown policy effect.");
        }

        if (maximumDataClassification is { } classification &&
            (!Enum.IsDefined(classification) || classification == DataClassification.Unknown))
        {
            throw new ArgumentOutOfRangeException(nameof(maximumDataClassification));
        }

        Effect = effect;
        ReasonCode = GovernanceValidation.SafeCode(reasonCode, nameof(reasonCode));
        RequiredRoleIds = GovernanceValidation.Snapshot(requiredRoleIds)
            .Select(roleId => GovernanceValidation.Token(roleId, nameof(requiredRoleIds)))
            .ToFrozenSet(StringComparer.Ordinal);
        RequiredCapabilityIds = GovernanceValidation.Snapshot(requiredCapabilityIds)
            .Select(capabilityId => GovernanceValidation.Token(capabilityId, nameof(requiredCapabilityIds)))
            .ToFrozenSet(StringComparer.Ordinal);
        MaximumDataClassification = maximumDataClassification;
    }
}

public sealed record GovernancePolicy
{
    public string Id { get; }
    public IReadOnlyList<GovernancePolicyRule> Rules { get; }

    public GovernancePolicy(string id, IEnumerable<GovernancePolicyRule> rules)
    {
        Id = GovernanceValidation.Token(id, nameof(id));
        Rules = GovernanceValidation.Snapshot(rules);
        if (Rules.Count == 0)
        {
            throw new ArgumentException("A policy must contain at least one rule.", nameof(rules));
        }
    }
}

public sealed record ExecutionIdentity
{
    public Guid TenantId { get; }
    public string SubjectId { get; }
    public GovernanceActorKind ActorKind { get; }
    public string ActorId { get; }

    public ExecutionIdentity(Guid tenantId, string subjectId, GovernanceActorKind actorKind, string actorId)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("An identity tenant identifier is required.", nameof(tenantId));
        }

        if (!Enum.IsDefined(actorKind) || actorKind == GovernanceActorKind.Unauthenticated)
        {
            throw new ArgumentOutOfRangeException(nameof(actorKind), actorKind, "A trusted identity must have an authenticated actor kind.");
        }

        TenantId = tenantId;
        SubjectId = GovernanceValidation.Required(subjectId, nameof(subjectId));
        ActorKind = actorKind;
        ActorId = GovernanceValidation.Required(actorId, nameof(actorId));
    }
}

public sealed record AgentIdentity
{
    public Guid TenantId { get; }
    public string SubjectId { get; }
    public string AgentId { get; }

    public AgentIdentity(Guid tenantId, string subjectId, string agentId)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("An agent tenant identifier is required.", nameof(tenantId));
        }

        TenantId = tenantId;
        SubjectId = GovernanceValidation.Required(subjectId, nameof(subjectId));
        AgentId = GovernanceValidation.Required(agentId, nameof(agentId));
    }

    public ExecutionIdentity ToExecutionIdentity() =>
        new(TenantId, SubjectId, GovernanceActorKind.Agent, AgentId);
}

public sealed record AgentBoundary
{
    public string AgentId { get; }
    public IReadOnlySet<string> AllowedChildAgentIds { get; }
    public int DelegationDepth { get; }
    public int MaximumDelegationDepth { get; }

    public AgentBoundary(
        string agentId,
        IEnumerable<string> allowedChildAgentIds,
        int delegationDepth,
        int maximumDelegationDepth)
    {
        AgentId = GovernanceValidation.Required(agentId, nameof(agentId));
        AllowedChildAgentIds = GovernanceValidation.Snapshot(allowedChildAgentIds)
            .Select(childId => GovernanceValidation.Required(childId, nameof(allowedChildAgentIds)))
            .ToFrozenSet(StringComparer.Ordinal);
        if (delegationDepth < 0 || maximumDelegationDepth < delegationDepth)
        {
            throw new ArgumentOutOfRangeException(nameof(delegationDepth));
        }

        DelegationDepth = delegationDepth;
        MaximumDelegationDepth = maximumDelegationDepth;
    }

    public bool AllowsChild(string agentId) =>
        DelegationDepth < MaximumDelegationDepth &&
        AllowedChildAgentIds.Contains(agentId);
}

public sealed record ExecutionScopeGrant
{
    public ExecutionIdentity Identity { get; }
    public IReadOnlySet<string> RoleIds { get; }
    public IReadOnlySet<string> CapabilityIds { get; }
    public IReadOnlySet<GovernancePermission> Permissions { get; }
    public IReadOnlySet<GovernanceResourceBoundary> ResourceBoundaries { get; }
    public IReadOnlySet<string> AllowedChildAgentIds { get; }
    public int MaximumAgentDelegationDepth { get; }
    public DataClassification MaximumDataClassification { get; }

    public ExecutionScopeGrant(
        ExecutionIdentity identity,
        IEnumerable<string>? roleIds = null,
        IEnumerable<string>? capabilityIds = null,
        IEnumerable<GovernancePermission>? permissions = null,
        IEnumerable<GovernanceResourceBoundary>? resourceBoundaries = null,
        IEnumerable<string>? allowedChildAgentIds = null,
        int maximumAgentDelegationDepth = 0,
        DataClassification maximumDataClassification = DataClassification.Public)
    {
        Identity = identity ?? throw new ArgumentNullException(nameof(identity));
        RoleIds = GovernanceValidation.Snapshot(roleIds)
            .Select(roleId => GovernanceValidation.Token(roleId, nameof(roleIds)))
            .ToFrozenSet(StringComparer.Ordinal);
        CapabilityIds = GovernanceValidation.Snapshot(capabilityIds)
            .Select(capabilityId => GovernanceValidation.Token(capabilityId, nameof(capabilityIds)))
            .ToFrozenSet(StringComparer.Ordinal);
        Permissions = GovernanceValidation.Snapshot(permissions).ToFrozenSet();
        ResourceBoundaries = GovernanceValidation.Snapshot(resourceBoundaries).ToFrozenSet();
        AllowedChildAgentIds = GovernanceValidation.Snapshot(allowedChildAgentIds)
            .Select(agentId => GovernanceValidation.Required(agentId, nameof(allowedChildAgentIds)))
            .ToFrozenSet(StringComparer.Ordinal);
        if (maximumAgentDelegationDepth < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumAgentDelegationDepth));
        }

        if (!Enum.IsDefined(maximumDataClassification) || maximumDataClassification == DataClassification.Unknown)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumDataClassification));
        }

        MaximumAgentDelegationDepth = maximumAgentDelegationDepth;
        MaximumDataClassification = maximumDataClassification;
    }
}

public sealed class ExecutionScope
{
    public Guid Id { get; }
    public Guid ExecutionId { get; }
    public Guid? ParentScopeId { get; }
    public Guid TenantId { get; }
    public string SubjectId { get; }
    public GovernanceActorKind ActorKind { get; }
    public string ActorId { get; }
    public bool IsAuthenticated { get; }
    public IReadOnlySet<string> RoleIds { get; }
    public IReadOnlySet<string> CapabilityIds { get; }
    public IReadOnlySet<GovernancePermission> Permissions { get; }
    public IReadOnlySet<GovernanceResourceBoundary> ResourceBoundaries { get; }
    public AgentBoundary? AgentBoundary { get; }
    public int MaximumAgentDelegationDepth { get; }
    public DataClassification MaximumDataClassification { get; }

    internal ExecutionScope(
        Guid id,
        Guid executionId,
        Guid? parentScopeId,
        ExecutionIdentity identity,
        bool isAuthenticated,
        IEnumerable<string> roleIds,
        IEnumerable<string> capabilityIds,
        IEnumerable<GovernancePermission> permissions,
        IEnumerable<GovernanceResourceBoundary> resourceBoundaries,
        AgentBoundary? agentBoundary,
        int maximumAgentDelegationDepth,
        DataClassification maximumDataClassification)
    {
        if (id == Guid.Empty || executionId == Guid.Empty || parentScopeId == Guid.Empty)
        {
            throw new ArgumentException("Scope and execution identifiers must not be empty.");
        }

        Id = id;
        ExecutionId = executionId;
        ParentScopeId = parentScopeId;
        TenantId = identity.TenantId;
        SubjectId = identity.SubjectId;
        ActorKind = identity.ActorKind;
        ActorId = identity.ActorId;
        IsAuthenticated = isAuthenticated;
        RoleIds = GovernanceValidation.Snapshot(roleIds).ToFrozenSet(StringComparer.Ordinal);
        CapabilityIds = GovernanceValidation.Snapshot(capabilityIds).ToFrozenSet(StringComparer.Ordinal);
        Permissions = GovernanceValidation.Snapshot(permissions).ToFrozenSet();
        ResourceBoundaries = GovernanceValidation.Snapshot(resourceBoundaries).ToFrozenSet();
        AgentBoundary = agentBoundary;
        MaximumAgentDelegationDepth = maximumAgentDelegationDepth;
        MaximumDataClassification = maximumDataClassification;
    }

    internal static ExecutionScope Denied(Guid tenantId, string subjectId, Guid? requestedExecutionId = null)
    {
        var executionId = requestedExecutionId ?? Guid.NewGuid();
        return new ExecutionScope(
            Guid.NewGuid(),
            executionId,
            null,
            new ExecutionIdentityPlaceholder(tenantId, subjectId).Identity,
            isAuthenticated: false,
            Array.Empty<string>(),
            Array.Empty<string>(),
            Array.Empty<GovernancePermission>(),
            Array.Empty<GovernanceResourceBoundary>(),
            agentBoundary: null,
            maximumAgentDelegationDepth: 0,
            DataClassification.Public);
    }

    public bool Contains(GovernanceResource resource) =>
        TenantId == resource.TenantId &&
        ResourceBoundaries.Any(boundary => boundary.Contains(resource));
}

public sealed record AgentScopeDelegationRequest
{
    public string AgentId { get; }
    public IReadOnlySet<string> RoleIds { get; }
    public IReadOnlySet<string> CapabilityIds { get; }
    public IReadOnlySet<GovernancePermission> Permissions { get; }
    public IReadOnlySet<GovernanceResourceBoundary> ResourceBoundaries { get; }
    public IReadOnlySet<string> AllowedChildAgentIds { get; }
    public DataClassification MaximumDataClassification { get; }

    public AgentScopeDelegationRequest(
        string agentId,
        IEnumerable<string>? roleIds = null,
        IEnumerable<string>? capabilityIds = null,
        IEnumerable<GovernancePermission>? permissions = null,
        IEnumerable<GovernanceResourceBoundary>? resourceBoundaries = null,
        IEnumerable<string>? allowedChildAgentIds = null,
        DataClassification maximumDataClassification = DataClassification.Public)
    {
        AgentId = GovernanceValidation.Required(agentId, nameof(agentId));
        RoleIds = GovernanceValidation.Snapshot(roleIds)
            .Select(roleId => GovernanceValidation.Token(roleId, nameof(roleIds)))
            .ToFrozenSet(StringComparer.Ordinal);
        CapabilityIds = GovernanceValidation.Snapshot(capabilityIds)
            .Select(capabilityId => GovernanceValidation.Token(capabilityId, nameof(capabilityIds)))
            .ToFrozenSet(StringComparer.Ordinal);
        Permissions = GovernanceValidation.Snapshot(permissions).ToFrozenSet();
        ResourceBoundaries = GovernanceValidation.Snapshot(resourceBoundaries).ToFrozenSet();
        AllowedChildAgentIds = GovernanceValidation.Snapshot(allowedChildAgentIds)
            .Select(childId => GovernanceValidation.Required(childId, nameof(allowedChildAgentIds)))
            .ToFrozenSet(StringComparer.Ordinal);
        if (!Enum.IsDefined(maximumDataClassification) || maximumDataClassification == DataClassification.Unknown)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumDataClassification));
        }

        MaximumDataClassification = maximumDataClassification;
    }
}

public interface IExecutionScopeGrantResolver
{
    ValueTask<ExecutionScopeGrant?> ResolveAsync(
        ExecutionIdentity identity,
        CancellationToken cancellationToken = default);
}

public interface ITrustedExecutionIdentityAccessor
{
    ValueTask<ExecutionIdentity?> GetCurrentIdentityAsync(
        CancellationToken cancellationToken = default);
}

public interface ICurrentExecutionScopeAccessor
{
    ValueTask<ExecutionScope?> GetCurrentScopeAsync(
        CancellationToken cancellationToken = default);
}

public interface IScopeManager
{
    ValueTask<ExecutionScope> ResolveAsync(
        Guid tenantId,
        string subjectId,
        CancellationToken cancellationToken = default);

    ValueTask<ExecutionScope> ResolveForExecutionAsync(
        Guid tenantId,
        string subjectId,
        Guid executionId,
        CancellationToken cancellationToken = default);

    ExecutionScope CreateAgentScope(ExecutionScope parent, AgentScopeDelegationRequest request);

    ExecutionScope CreateAgentScope(
        ExecutionScope parent,
        AgentIdentity agentIdentity,
        AgentScopeDelegationRequest request);
}

public sealed record AuthorisationRequest
{
    public ExecutionScope Scope { get; }
    public string Action { get; }
    public GovernanceResource Resource { get; }
    public Guid? ExecutionNodeId { get; }

    public AuthorisationRequest(
        ExecutionScope scope,
        string action,
        GovernanceResource resource,
        Guid? executionNodeId = null)
    {
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        Action = GovernanceValidation.Token(action, nameof(action));
        Resource = resource ?? throw new ArgumentNullException(nameof(resource));
        if (executionNodeId == Guid.Empty)
        {
            throw new ArgumentException("Execution node identifiers must not be empty.", nameof(executionNodeId));
        }

        ExecutionNodeId = executionNodeId;
    }
}

public sealed record PolicyEvaluationRequest(AuthorisationRequest Authorisation);

public sealed record PolicyEvaluationResult
{
    public PolicyEffect Effect { get; }
    public string? PolicyId { get; }
    public string ReasonCode { get; }
    public DataClassification? MaximumDataClassification { get; }

    public PolicyEvaluationResult(
        PolicyEffect effect,
        string reasonCode,
        string? policyId = null,
        DataClassification? maximumDataClassification = null)
    {
        if (!Enum.IsDefined(effect))
        {
            throw new ArgumentOutOfRangeException(nameof(effect), effect, "Unknown policy effect.");
        }

        if (maximumDataClassification is { } classification &&
            (!Enum.IsDefined(classification) || classification == DataClassification.Unknown))
        {
            throw new ArgumentOutOfRangeException(nameof(maximumDataClassification));
        }

        Effect = effect;
        PolicyId = policyId is null ? null : GovernanceValidation.Token(policyId, nameof(policyId));
        ReasonCode = GovernanceValidation.SafeCode(reasonCode, nameof(reasonCode));
        MaximumDataClassification = maximumDataClassification;
    }
}

public interface IPolicyEngine
{
    ValueTask<PolicyEvaluationResult> EvaluateAsync(
        PolicyEvaluationRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record AuthorisationDecision
{
    public Guid Id { get; }
    public AuthorisationRequest Request { get; }
    public bool IsAllowed { get; }
    public string? PolicyId { get; }
    public string ReasonCode { get; }
    public DateTimeOffset EvaluatedAt { get; }
    public DataClassification MaximumDataClassification { get; }

    internal AuthorisationDecision(
        Guid id,
        AuthorisationRequest request,
        bool isAllowed,
        string? policyId,
        string reasonCode,
        DateTimeOffset evaluatedAt,
        DataClassification maximumDataClassification)
    {
        Id = id;
        Request = request;
        IsAllowed = isAllowed;
        PolicyId = policyId;
        ReasonCode = reasonCode;
        EvaluatedAt = evaluatedAt.ToUniversalTime();
        MaximumDataClassification = maximumDataClassification;
    }
}

public interface IAuthorisationAuditSink
{
    ValueTask WriteAsync(AuthorisationDecision decision, CancellationToken cancellationToken = default);
}

public interface IAuthorisationService
{
    ValueTask<AuthorisationDecision> AuthoriseAsync(
        AuthorisationRequest request,
        CancellationToken cancellationToken = default);
}

public interface IToolAuthorisation
{
    ValueTask<AuthorisationDecision> AuthoriseAsync(
        ExecutionScope scope,
        string toolId,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default);
}

public interface IAgentAuthorisation
{
    ValueTask<AuthorisationDecision> AuthoriseAsync(
        ExecutionScope scope,
        string agentId,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default);
}

public interface IModelAuthorisation
{
    ValueTask<AuthorisationDecision> AuthoriseAsync(
        ExecutionScope scope,
        string modelId,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default);
}

public interface IMcpServerAuthorisation
{
    ValueTask<AuthorisationDecision> AuthoriseAsync(
        ExecutionScope scope,
        string serverId,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default);
}

public interface IDataAuthorisation : IDataAccessAuthoriser
{
    ValueTask<AuthorisationDecision> AuthoriseResourceAsync(
        ExecutionScope scope,
        GovernanceResource resource,
        string action,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default);
}

public interface IExecutionScopedDataAccessAuthoriser : IDataAccessAuthoriser
{
    ValueTask<DataAuthorisationDecision> AuthoriseAsync(
        DataAuthorisationRequest request,
        ExecutionScope scope,
        CancellationToken cancellationToken = default);
}

public interface IExecutionScopedDataContextProvider : IDataContextProvider
{
    ValueTask<DataContextDocument> CreateContextAsync(
        DataContextRequest request,
        ExecutionScope scope,
        CancellationToken cancellationToken = default);
}

public interface IGovernedOperationExecutor
{
    ValueTask<TResult> ExecuteAsync<TResult>(
        AuthorisationRequest request,
        Func<CancellationToken, ValueTask<TResult>> operation,
        CancellationToken cancellationToken = default);

    ValueTask<TResult> ExecuteCapabilityAsync<TResult>(
        ExecutionScope scope,
        Capability capability,
        GovernanceResource resource,
        Func<CancellationToken, ValueTask<TResult>> operation,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default);

    ValueTask<TResult> ExecuteToolAsync<TResult>(
        ExecutionScope scope,
        string toolId,
        Func<CancellationToken, ValueTask<TResult>> operation,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default);

    ValueTask<TResult> ExecuteDataAsync<TResult>(
        ExecutionScope scope,
        GovernanceResource resource,
        Func<CancellationToken, ValueTask<TResult>> operation,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default);

    ValueTask<TResult> ExecuteAgentAsync<TResult>(
        ExecutionScope scope,
        string agentId,
        Func<CancellationToken, ValueTask<TResult>> operation,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default);

    ValueTask<TResult> ExecuteModelSelectionAsync<TResult>(
        ExecutionScope scope,
        string modelId,
        Func<CancellationToken, ValueTask<TResult>> operation,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default);

    ValueTask<TResult> ExecuteMcpServerAsync<TResult>(
        ExecutionScope scope,
        string serverId,
        Func<CancellationToken, ValueTask<TResult>> operation,
        Guid? executionNodeId = null,
        CancellationToken cancellationToken = default);
}

public sealed class AuthorisationDeniedException(AuthorisationDecision decision)
    : InvalidOperationException($"The operation was denied: {decision.ReasonCode}.")
{
    public AuthorisationDecision Decision { get; } = decision;
}

public sealed class AuthorisationAuditException(Exception innerException)
    : InvalidOperationException("The authorisation decision could not be audited; the operation was not permitted.", innerException);

public static class GovernanceActions
{
    public const string InvokeTool = "tool.invoke";
    public const string AccessData = "data.access";
    public const string DiscoverData = "data.discover";
    public const string ManageDataDiscovery = "data.discovery.manage";
    public const string GenerateDataContext = "data.context.generate";
    public const string ReadDataField = "data.field.read";
    public const string InvokeAgent = "agent.invoke";
    public const string SelectModel = "model.select";
    public const string UseMcpServer = "mcp.server.use";
    public const string ManageExecution = "execution.manage";
}

internal sealed class ExecutionIdentityPlaceholder
{
    public ExecutionIdentity Identity { get; }

    public ExecutionIdentityPlaceholder(Guid tenantId, string subjectId) =>
        Identity = new ExecutionIdentity(tenantId, subjectId, GovernanceActorKind.Service, "unauthenticated");
}

internal static class GovernanceValidation
{
    public static string Required(string value, string parameterName) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("A non-empty value is required.", parameterName)
            : value;

    public static string Token(string value, string parameterName)
    {
        Required(value, parameterName);
        if (value.Length > 128 ||
            value.Any(character =>
                !char.IsAsciiLetterOrDigit(character) &&
                character is not '.' and not '_' and not '-'))
        {
            throw new ArgumentException("Identifiers may contain only letters, digits, periods, underscores and hyphens.", parameterName);
        }

        return value;
    }

    public static string SafeCode(string value, string parameterName) => Token(value, parameterName);

    public static IReadOnlyList<T> Snapshot<T>(IEnumerable<T>? values) =>
        Array.AsReadOnly((values ?? Array.Empty<T>()).ToArray());

    public static IReadOnlyDictionary<string, string> Snapshot(
        IReadOnlyDictionary<string, string>? values)
    {
        var copy = new Dictionary<string, string>(StringComparer.Ordinal);
        if (values is not null)
        {
            foreach (var (key, value) in values)
            {
                copy.Add(Token(key, nameof(values)), value ?? throw new ArgumentException("Attribute values must not be null."));
            }
        }

        return new ReadOnlyDictionary<string, string>(copy);
    }
}
