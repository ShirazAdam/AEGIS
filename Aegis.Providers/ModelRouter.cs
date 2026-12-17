using Aegis.Audit;
using Aegis.Governance;
using Aegis.Models;

namespace Aegis.Providers;

public sealed class ModelCapabilityCatalogue
{
    private readonly IReadOnlyList<ModelCapability> _capabilities;

    public ModelCapabilityCatalogue(IEnumerable<ModelCapability> capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var profiles = capabilities.ToArray();
        if (profiles.Any(capability => capability is null))
        {
            throw new ArgumentException("Model capability profiles cannot contain null entries.", nameof(capabilities));
        }

        var keys = new HashSet<(string ProviderId, string ModelId)>();
        foreach (var capability in profiles)
        {
            if (!keys.Add((capability.ProviderId, capability.ModelId)))
            {
                throw new ArgumentException(
                    $"A capability profile for '{capability.ProviderId}/{capability.ModelId}' is already configured.",
                    nameof(capabilities));
            }
        }

        _capabilities = Array.AsReadOnly(profiles
            .OrderBy(capability => capability.ProviderId, StringComparer.Ordinal)
            .ThenBy(capability => capability.ModelId, StringComparer.Ordinal)
            .ToArray());
    }

    public IReadOnlyList<ModelCapability> Capabilities => _capabilities;
}

public sealed class ModelRouter : IModelRouter
{
    private readonly ProviderRegistry _providerRegistry;
    private readonly ICurrentExecutionScopeAccessor _scopeAccessor;
    private readonly IModelAuthorisation _modelAuthorisation;
    private readonly IAuditEventStore _auditEventStore;
    private readonly ModelCapabilityCatalogue _catalogue;

    public ModelRouter(
        ProviderRegistry providerRegistry,
        ICurrentExecutionScopeAccessor scopeAccessor,
        IModelAuthorisation modelAuthorisation,
        IAuditEventStore auditEventStore,
        ModelCapabilityCatalogue catalogue)
    {
        _providerRegistry = providerRegistry ?? throw new ArgumentNullException(nameof(providerRegistry));
        _scopeAccessor = scopeAccessor ?? throw new ArgumentNullException(nameof(scopeAccessor));
        _modelAuthorisation = modelAuthorisation ?? throw new ArgumentNullException(nameof(modelAuthorisation));
        _auditEventStore = auditEventStore ?? throw new ArgumentNullException(nameof(auditEventStore));
        _catalogue = catalogue ?? throw new ArgumentNullException(nameof(catalogue));
    }

    public async ValueTask<ModelSelection> SelectAsync(
        RoutingPolicy policy,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        cancellationToken.ThrowIfCancellationRequested();
        var scope = await _scopeAccessor.GetCurrentScopeAsync(cancellationToken);
        if (scope is null || !scope.IsAuthenticated)
        {
            throw new InvalidOperationException("A trusted, authenticated execution scope is required for model routing.");
        }

        var eligible = new List<ModelCapability>();
        var unauthorisedCount = 0;
        var unavailableProviderCount = 0;
        var unadvertisedModelCount = 0;
        var policyRejectedCount = 0;
        foreach (var capability in _catalogue.Capabilities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_providerRegistry.TryGetCapabilities(capability.ProviderId, out var providerCapabilities) ||
                providerCapabilities is null)
            {
                unavailableProviderCount++;
                continue;
            }

            if (!providerCapabilities.ModelIds.Contains(capability.ModelId))
            {
                unadvertisedModelCount++;
                continue;
            }

            if (!MeetsPolicy(capability, policy))
            {
                policyRejectedCount++;
                continue;
            }

            var resourceId = $"{capability.ProviderId}/{capability.ModelId}";
            var decision = await _modelAuthorisation.AuthoriseAsync(
                scope,
                resourceId,
                cancellationToken: cancellationToken);
            if (!IsDecisionForRoute(decision, scope, resourceId))
            {
                throw new InvalidOperationException(
                    "Model authorisation returned a decision for a different scope or route.");
            }

            if (!decision.IsAllowed)
            {
                unauthorisedCount++;
                continue;
            }

            eligible.Add(capability);
        }

        eligible.Sort((left, right) => Compare(left, right, policy));
        var selectedModel = eligible.FirstOrDefault();
        var selectionId = Guid.NewGuid();
        var result = new ModelSelection(
            selectionId,
            policy.Id,
            selectedModel is null ? ModelSelectionStatus.NoEligibleRoute : ModelSelectionStatus.Selected,
            selectedModel is null
                ? _catalogue.Capabilities.Count == 0 ? "NoConfiguredCandidates" : "NoEligibleRoute"
                : "Selected",
            selectedModel,
            _catalogue.Capabilities.Count,
            eligible.Count,
            unauthorisedCount,
            unavailableProviderCount,
            unadvertisedModelCount,
            policyRejectedCount,
            selectedModel is null ? [] : UnavailableCriteria(selectedModel, policy));

        var auditEvent = new ModelRoutingEvent(
            result.SelectionId,
            policy.Id,
            result.Status.ToString(),
            result.ReasonCode,
            result.ConfiguredCandidateCount,
            result.EligibleCandidateCount,
            result.UnauthorisedCandidateCount,
            result.UnavailableProviderCount,
            result.UnadvertisedModelCount,
            result.PolicyRejectedCandidateCount,
            string.Join(',', policy.RankingOrder),
            selectedModel?.ProviderId,
            selectedModel?.ModelId,
            string.Join(',', result.UnavailableRankingCriteria))
            .ToAuditEvent(scope.TenantId, scope.ExecutionId, scope.ActorId);

        await _auditEventStore.AppendAsync(auditEvent, CancellationToken.None);
        return result;
    }

    internal static bool IsDecisionForRoute(
        AuthorisationDecision decision,
        ExecutionScope scope,
        string resourceId) =>
        decision.Request.Scope.Id == scope.Id &&
        decision.Request.Resource.TenantId == scope.TenantId &&
        decision.Request.Resource.Kind == GovernanceResourceKind.Model &&
        StringComparer.Ordinal.Equals(decision.Request.Resource.Id, resourceId) &&
        StringComparer.Ordinal.Equals(decision.Request.Action, GovernanceActions.SelectModel);

    internal static bool MeetsPolicy(ModelCapability capability, RoutingPolicy policy)
    {
        if (policy.MinimumContextWindowTokens is { } minimumContext &&
            (capability.ContextWindowTokens is null || capability.ContextWindowTokens < minimumContext))
        {
            return false;
        }

        if (policy.MaximumLatencyMilliseconds is { } maximumLatency &&
            (capability.LatencyMilliseconds is null || capability.LatencyMilliseconds > maximumLatency))
        {
            return false;
        }

        if (policy.RequireToolSupport && capability.SupportsTools != true)
        {
            return false;
        }

        if (policy.CostPreference is { MaximumAmount: { } maximumCost } preference &&
            (capability.Cost is not { } cost ||
             !IsComparableCost(cost, preference) ||
             cost.Amount > maximumCost))
        {
            return false;
        }

        return true;
    }

    private static int Compare(ModelCapability left, ModelCapability right, RoutingPolicy policy)
    {
        foreach (var criterion in policy.RankingOrder)
        {
            var comparison = criterion switch
            {
                RoutingCriterion.Cost =>
                    CompareNullable(ComparableCost(left, policy), ComparableCost(right, policy), (a, b) => a.CompareTo(b)),
                RoutingCriterion.Latency =>
                    CompareNullable(left.LatencyMilliseconds, right.LatencyMilliseconds, (a, b) => a.CompareTo(b)),
                RoutingCriterion.ContextWindow =>
                    CompareNullable(left.ContextWindowTokens, right.ContextWindowTokens, (a, b) => b.CompareTo(a)),
                RoutingCriterion.ReasoningQuality =>
                    CompareNullable(left.ReasoningQuality, right.ReasoningQuality, (a, b) => b.CompareTo(a)),
                RoutingCriterion.ToolSupport =>
                    CompareNullable(left.SupportsTools, right.SupportsTools, (a, b) => b.CompareTo(a)),
                RoutingCriterion.CodeGenerationQuality =>
                    CompareNullable(left.CodeGenerationQuality, right.CodeGenerationQuality, (a, b) => b.CompareTo(a)),
                _ => throw new ArgumentOutOfRangeException(nameof(policy))
            };
            if (comparison != 0)
            {
                return comparison;
            }
        }

        var providerComparison = StringComparer.Ordinal.Compare(left.ProviderId, right.ProviderId);
        return providerComparison != 0
            ? providerComparison
            : StringComparer.Ordinal.Compare(left.ModelId, right.ModelId);
    }

    private static int CompareNullable<T>(T? left, T? right, Comparison<T> compare)
        where T : struct
    {
        if (!left.HasValue)
        {
            return right.HasValue ? 1 : 0;
        }

        if (!right.HasValue)
        {
            return -1;
        }

        return compare(left.Value, right.Value);
    }

    private static decimal? ComparableCost(ModelCapability capability, RoutingPolicy policy) =>
        policy.CostPreference is { } preference &&
        capability.Cost is { } cost &&
        IsComparableCost(cost, preference)
            ? cost.Amount
            : null;

    internal static bool IsComparableCost(ModelCostQuote cost, ModelCostPreference preference) =>
        StringComparer.Ordinal.Equals(cost.Currency, preference.Currency) &&
        StringComparer.Ordinal.Equals(cost.Unit, preference.Unit);

    private static IReadOnlyList<RoutingCriterion> UnavailableCriteria(
        ModelCapability capability,
        RoutingPolicy policy)
    {
        var unavailable = new List<RoutingCriterion>();
        foreach (var criterion in policy.RankingOrder)
        {
            var available = criterion switch
            {
                RoutingCriterion.Cost => ComparableCost(capability, policy) is not null,
                RoutingCriterion.Latency => capability.LatencyMilliseconds is not null,
                RoutingCriterion.ContextWindow => capability.ContextWindowTokens is not null,
                RoutingCriterion.ReasoningQuality => capability.ReasoningQuality is not null,
                RoutingCriterion.ToolSupport => capability.SupportsTools is not null,
                RoutingCriterion.CodeGenerationQuality => capability.CodeGenerationQuality is not null,
                _ => throw new ArgumentOutOfRangeException(nameof(policy))
            };
            if (!available)
            {
                unavailable.Add(criterion);
            }
        }

        return unavailable.AsReadOnly();
    }
}
