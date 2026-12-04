using Aegis.DataContext;

namespace Aegis.Governance;

public sealed class StaticPolicyEngine : IPolicyEngine
{
    private readonly IReadOnlyDictionary<string, CapabilityDefinition> _capabilities;
    private readonly IReadOnlyDictionary<string, GovernanceRole> _roles;
    private readonly IReadOnlyList<(GovernancePolicy Policy, GovernancePolicyRule Rule)> _rules;

    public StaticPolicyEngine(
        IEnumerable<CapabilityDefinition> capabilities,
        IEnumerable<GovernanceRole> roles,
        IEnumerable<GovernancePolicy> policies)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(roles);
        ArgumentNullException.ThrowIfNull(policies);
        _capabilities = UniqueById(capabilities, capability => capability.Id, nameof(capabilities));
        _roles = UniqueById(roles, role => role.Id, nameof(roles));
        var policyMap = UniqueById(policies, policy => policy.Id, nameof(policies));
        _rules = policyMap.Values
            .SelectMany(policy => policy.Rules.Select(rule => (Policy: policy, Rule: rule)))
            .OrderBy(entry => entry.Policy.Id, StringComparer.Ordinal)
            .ThenBy(entry => entry.Rule.Id, StringComparer.Ordinal)
            .ToArray();

        foreach (var role in _roles.Values)
        {
            if (role.CapabilityIds.Any(capabilityId => !_capabilities.ContainsKey(capabilityId)))
            {
                throw new ArgumentException($"Role '{role.Id}' references an unregistered capability.", nameof(roles));
            }
        }

        foreach (var (_, rule) in _rules)
        {
            if (rule.RequiredRoleIds.Any(roleId => !_roles.ContainsKey(roleId)) ||
                rule.RequiredCapabilityIds.Any(capabilityId => !_capabilities.ContainsKey(capabilityId)))
            {
                throw new ArgumentException($"Policy rule '{rule.Id}' references an unregistered role or capability.", nameof(policies));
            }
        }
    }

    public ValueTask<PolicyEvaluationResult> EvaluateAsync(
        PolicyEvaluationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var authorisation = request.Authorisation;
        var scope = authorisation.Scope;
        var resource = authorisation.Resource;

        if (!scope.IsAuthenticated)
        {
            return Deny("IdentityNotAuthenticated");
        }

        if (scope.TenantId != resource.TenantId)
        {
            return Deny("TenantBoundaryDenied");
        }

        if (!scope.Contains(resource))
        {
            return Deny("ScopeBoundaryDenied");
        }

        if (scope.RoleIds.Any(roleId => !_roles.ContainsKey(roleId)) ||
            scope.CapabilityIds.Any(capabilityId => !_capabilities.ContainsKey(capabilityId)))
        {
            return Deny("UnregisteredScopeGrant");
        }

        var effectivePermissions = scope.Permissions
            .Concat(scope.CapabilityIds.SelectMany(capabilityId => _capabilities[capabilityId].Permissions))
            .Concat(scope.RoleIds.SelectMany(roleId =>
                _roles[roleId].Permissions.Concat(
                    _roles[roleId].CapabilityIds.SelectMany(capabilityId => _capabilities[capabilityId].Permissions))))
            .ToArray();

        var effectiveCapabilities = scope.CapabilityIds
            .Concat(scope.RoleIds.SelectMany(roleId => _roles[roleId].CapabilityIds))
            .ToHashSet(StringComparer.Ordinal);
        var matchingRules = _rules
            .Where(entry =>
                entry.Rule.Permission.Matches(authorisation.Action, resource) &&
                entry.Rule.RequiredRoleIds.IsSubsetOf(scope.RoleIds) &&
                entry.Rule.RequiredCapabilityIds.IsSubsetOf(effectiveCapabilities))
            .ToArray();
        var explicitDeny = matchingRules.FirstOrDefault(entry => entry.Rule.Effect == PolicyEffect.Deny);
        if (explicitDeny.Rule is not null)
        {
            return ValueTask.FromResult(new PolicyEvaluationResult(
                PolicyEffect.Deny,
                explicitDeny.Rule.ReasonCode,
                explicitDeny.Policy.Id));
        }

        if (!effectivePermissions.Any(permission => permission.Matches(authorisation.Action, resource)))
        {
            return Deny("PermissionNotGranted");
        }

        var allowRules = matchingRules
            .Where(entry => entry.Rule.Effect == PolicyEffect.Allow)
            .ToArray();
        if (allowRules.Length == 0)
        {
            return Deny("NoMatchingAllowPolicy");
        }

        var maximumClassification = allowRules
            .Select(entry => entry.Rule.MaximumDataClassification ?? scope.MaximumDataClassification)
            .Append(scope.MaximumDataClassification)
            .Min();
        var selected = allowRules[0];
        return ValueTask.FromResult(new PolicyEvaluationResult(
            PolicyEffect.Allow,
            selected.Rule.ReasonCode,
            selected.Policy.Id,
            maximumClassification));
    }

    private static ValueTask<PolicyEvaluationResult> Deny(string reasonCode) =>
        ValueTask.FromResult(new PolicyEvaluationResult(PolicyEffect.Deny, reasonCode));

    private static IReadOnlyDictionary<string, T> UniqueById<T>(
        IEnumerable<T> values,
        Func<T, string> getId,
        string parameterName)
    {
        var items = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var item in values)
        {
            ArgumentNullException.ThrowIfNull(item);
            if (!items.TryAdd(getId(item), item))
            {
                throw new ArgumentException($"Identifier '{getId(item)}' is registered more than once.", parameterName);
            }
        }

        return items;
    }
}
