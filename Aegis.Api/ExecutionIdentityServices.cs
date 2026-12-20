using System.Security.Claims;
using Aegis.DataContext;
using Aegis.Governance;
using Microsoft.AspNetCore.Http;

namespace Aegis.Api;

public sealed class ExecutionIdentityAccessor : ITrustedExecutionIdentityAccessor
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly AsyncLocal<ExecutionIdentity?> _ambientIdentity = new();
    private readonly string _tenantClaim;
    private readonly string _subjectClaim;

    public ExecutionIdentityAccessor(
        IHttpContextAccessor httpContextAccessor,
        IConfiguration configuration)
    {
        _httpContextAccessor = httpContextAccessor ?? throw new ArgumentNullException(nameof(httpContextAccessor));
        ArgumentNullException.ThrowIfNull(configuration);
        _tenantClaim = configuration["Aegis:Authentication:TenantClaim"] ?? "tenant_id";
        _subjectClaim = configuration["Aegis:Authentication:SubjectClaim"] ?? "sub";
        if (string.IsNullOrWhiteSpace(_tenantClaim) || string.IsNullOrWhiteSpace(_subjectClaim))
        {
            throw new InvalidOperationException("Tenant and subject claim names must be configured or use their safe defaults.");
        }
    }

    public ValueTask<ExecutionIdentity?> GetCurrentIdentityAsync(
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(GetCurrentIdentity(cancellationToken).Identity);

    internal (ExecutionIdentity? Identity, ExecutionIdentityRejection? Rejection) GetCurrentIdentity(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_ambientIdentity.Value is { } ambient)
        {
            return (ambient, null);
        }

        var principal = _httpContextAccessor.HttpContext?.User;
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return (null, null);
        }

        var tenantValues = principal.FindAll(_tenantClaim).Select(claim => claim.Value).ToArray();
        if (tenantValues.Length != 1)
        {
            return (null, tenantValues.Length == 0
                ? ExecutionIdentityRejection.MissingTenantClaim
                : ExecutionIdentityRejection.DuplicateTenantClaim);
        }

        if (!Guid.TryParse(tenantValues[0], out var tenantId) || tenantId == Guid.Empty)
        {
            return (null, ExecutionIdentityRejection.InvalidTenantClaim);
        }

        var subjectValues = principal.FindAll(_subjectClaim).Select(claim => claim.Value).ToArray();
        if (subjectValues.Length != 1)
        {
            return (null, subjectValues.Length == 0
                ? ExecutionIdentityRejection.MissingSubjectClaim
                : ExecutionIdentityRejection.DuplicateSubjectClaim);
        }

        var subject = subjectValues[0];
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > 256)
        {
            return (null, ExecutionIdentityRejection.InvalidSubjectClaim);
        }

        return (new ExecutionIdentity(tenantId, subject, GovernanceActorKind.Human, subject), null);
    }

    public IDisposable Enter(ExecutionIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var previous = _ambientIdentity.Value;
        _ambientIdentity.Value = identity;
        return new IdentityLease(_ambientIdentity, previous);
    }

    private sealed class IdentityLease(AsyncLocal<ExecutionIdentity?> context, ExecutionIdentity? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            context.Value = previous;
            _disposed = true;
        }
    }
}

internal enum ExecutionIdentityRejection
{
    MissingTenantClaim,
    DuplicateTenantClaim,
    InvalidTenantClaim,
    MissingSubjectClaim,
    DuplicateSubjectClaim,
    InvalidSubjectClaim
}

public sealed class ConfiguredExecutionGrants : IExecutionScopeGrantResolver, IPolicyEngine
{
    private readonly IReadOnlyDictionary<(Guid TenantId, string SubjectId), ExecutionScopeGrant> _grants;
    private readonly StaticPolicyEngine _policyEngine;

    public ConfiguredExecutionGrants(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var entries = configuration.GetSection("Aegis:Authorization:Grants").Get<ConfiguredGrant[]>() ?? [];
        var grants = new Dictionary<(Guid TenantId, string SubjectId), ExecutionScopeGrant>();
        var rules = new List<GovernancePolicyRule>();
        var ruleNumber = 0;
        foreach (var entry in entries)
        {
            if (!Guid.TryParse(entry.TenantId, out var tenantId) ||
                tenantId == Guid.Empty ||
                string.IsNullOrWhiteSpace(entry.SubjectId) ||
                entry.SubjectId.Length > 256)
            {
                throw new InvalidOperationException("Each configured execution grant requires a valid tenant ID and subject ID.");
            }

            var identity = new ExecutionIdentity(
                tenantId,
                entry.SubjectId,
                GovernanceActorKind.Human,
                entry.SubjectId);
            var permissions = (entry.Permissions ?? [])
                .Select(permission =>
                {
                    if (!Enum.TryParse<GovernanceResourceKind>(permission.ResourceKind, ignoreCase: false, out var kind) ||
                        !Enum.IsDefined(kind) ||
                        string.IsNullOrWhiteSpace(permission.ResourceId))
                    {
                        throw new InvalidOperationException(
                            "Configured permissions require a valid resource kind and an exact resource identifier.");
                    }

                    var value = new GovernancePermission(permission.Action, kind, permission.ResourceId);
                    rules.Add(new GovernancePolicyRule(
                        $"configured-grant-{++ruleNumber}",
                        value,
                        PolicyEffect.Allow,
                        "ConfiguredGrantAllowed"));
                    return value;
                })
                .ToArray();
            if (permissions.Length == 0)
            {
                continue;
            }

            if (!Enum.TryParse<DataClassification>(entry.MaximumDataClassification, out var ceiling) ||
                ceiling == DataClassification.Unknown || Enum.GetName(ceiling) != entry.MaximumDataClassification)
            {
                throw new InvalidOperationException("Execution grants require a named, known data classification ceiling.");
            }

            var grant = new ExecutionScopeGrant(
                identity,
                permissions: permissions,
                resourceBoundaries: permissions
                    .Where(permission => permission.ResourceId is not null)
                    .Select(permission => new GovernanceResourceBoundary(
                        permission.ResourceKind,
                        permission.ResourceId!)),
                maximumAgentDelegationDepth: entry.MaximumAgentDelegationDepth,
                maximumDataClassification: ceiling);
            if (!grants.TryAdd((tenantId, entry.SubjectId), grant))
            {
                throw new InvalidOperationException("Duplicate tenant and subject entries are not allowed in configured execution grants.");
            }
        }

        _grants = grants;
        _policyEngine = new StaticPolicyEngine(
            Array.Empty<CapabilityDefinition>(),
            Array.Empty<GovernanceRole>(),
            rules.Count == 0 ? [] : [new GovernancePolicy("configured-execution-grants", rules)]);
    }

    public ValueTask<ExecutionScopeGrant?> ResolveAsync(
        ExecutionIdentity identity,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(identity);
        return ValueTask.FromResult(
            _grants.TryGetValue((identity.TenantId, identity.SubjectId), out var grant)
                ? grant
                : null);
    }

    public ValueTask<PolicyEvaluationResult> EvaluateAsync(
        PolicyEvaluationRequest request,
        CancellationToken cancellationToken = default) =>
        _policyEngine.EvaluateAsync(request, cancellationToken);

    private sealed class ConfiguredGrant
    {
        public string TenantId { get; set; } = string.Empty;
        public string SubjectId { get; set; } = string.Empty;
        public int MaximumAgentDelegationDepth { get; set; }
        public string MaximumDataClassification { get; set; } = nameof(DataClassification.Public);
        public ConfiguredPermission[]? Permissions { get; set; }
    }

    private sealed class ConfiguredPermission
    {
        public string Action { get; set; } = string.Empty;
        public string ResourceKind { get; set; } = string.Empty;
        public string? ResourceId { get; set; }
    }
}
