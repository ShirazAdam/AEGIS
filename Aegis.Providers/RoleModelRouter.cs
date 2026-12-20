using System.Globalization;
using Aegis.Audit;
using Aegis.DataContext;
using Aegis.Governance;
using Aegis.Models;

namespace Aegis.Providers;

public sealed record ModelRoleRoutingRequest
{
    public string Role { get; }
    public DataClassification DataClassification { get; }
    public RoutingPolicy? Policy { get; }

    /// <param name="role">An operator-defined roster role.</param>
    /// <param name="dataClassification">
    /// The highest classification of data in the request. <see cref="DataClassification.Unknown"/> is treated as
    /// <see cref="DataClassification.Restricted"/>.
    /// </param>
    /// <param name="policy">
    /// Optional hard constraints (context window, latency, tool support, maximum cost). Its ranking order is not
    /// used: the role's operator priority is a strict total order.
    /// </param>
    public ModelRoleRoutingRequest(string role, DataClassification dataClassification, RoutingPolicy? policy = null)
    {
        if (!ModelRoster.IsValidRoleName(role))
        {
            throw new ArgumentException("The role name is invalid.", nameof(role));
        }

        if (!Enum.IsDefined(dataClassification))
        {
            throw new ArgumentOutOfRangeException(nameof(dataClassification));
        }

        Role = role;
        DataClassification = ModelDataClassification.Effective(dataClassification);
        Policy = policy;
    }
}

public enum ModelRouteCandidateOutcome
{
    Eligible,
    ClassificationExceeded,
    ProviderNotRegistered,
    ModelNotAdvertised,
    CostCapExceeded,
    PolicyRejected,
    Unauthorised
}

public sealed record ModelRouteCandidate(
    int PriorityPosition,
    string ProviderId,
    string ModelId,
    ModelRouteCandidateOutcome Outcome,
    int HistoryBudgetCharacters);

public sealed record ModelRoleSelection
{
    public Guid SelectionId { get; }
    public string Role { get; }
    public DataClassification DataClassification { get; }
    public string? PolicyId { get; }
    public ModelSelectionStatus Status { get; }
    public string ReasonCode { get; }
    public IReadOnlyList<ModelRouteCandidate> Candidates { get; }
    public IReadOnlyList<ModelRouteCandidate> EligibleRoutes { get; }
    public ModelRouteCandidate? SelectedRoute => EligibleRoutes.Count == 0 ? null : EligibleRoutes[0];

    internal ModelRoleSelection(
        Guid selectionId,
        string role,
        DataClassification dataClassification,
        string? policyId,
        string reasonCode,
        IReadOnlyList<ModelRouteCandidate> candidates)
    {
        SelectionId = selectionId;
        Role = role;
        DataClassification = dataClassification;
        PolicyId = policyId;
        Candidates = candidates;
        EligibleRoutes = candidates.Where(candidate => candidate.Outcome == ModelRouteCandidateOutcome.Eligible)
            .ToArray()
            .AsReadOnly();
        Status = EligibleRoutes.Count == 0 ? ModelSelectionStatus.NoEligibleRoute : ModelSelectionStatus.Selected;
        ReasonCode = reasonCode;
    }
}

/// <summary>
/// Selects routes for an operator-defined role. Candidates are taken in the role's priority order and each is
/// checked, in order, for data classification, provider registration, model advertisement, cost cap, policy
/// constraints and Aegis model authorisation (the same rules as <see cref="ModelRouter"/>). Eligible routes keep
/// their priority order; the first is selected and the rest are the only permitted fallbacks. Every decision,
/// including skipped candidates and their reasons, is audited before it is returned.
/// </summary>
public sealed class RoleModelRouter
{
    private readonly ModelRoster _roster;
    private readonly ProviderRegistry _providerRegistry;
    private readonly ICurrentExecutionScopeAccessor _scopeAccessor;
    private readonly IModelAuthorisation _modelAuthorisation;
    private readonly IAuditEventStore _auditEventStore;

    public RoleModelRouter(
        ModelRoster roster,
        ProviderRegistry providerRegistry,
        ICurrentExecutionScopeAccessor scopeAccessor,
        IModelAuthorisation modelAuthorisation,
        IAuditEventStore auditEventStore)
    {
        _roster = roster ?? throw new ArgumentNullException(nameof(roster));
        _providerRegistry = providerRegistry ?? throw new ArgumentNullException(nameof(providerRegistry));
        _scopeAccessor = scopeAccessor ?? throw new ArgumentNullException(nameof(scopeAccessor));
        _modelAuthorisation = modelAuthorisation ?? throw new ArgumentNullException(nameof(modelAuthorisation));
        _auditEventStore = auditEventStore ?? throw new ArgumentNullException(nameof(auditEventStore));
    }

    public async ValueTask<ModelRoleSelection> SelectAsync(
        ModelRoleRoutingRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var scope = await _scopeAccessor.GetCurrentScopeAsync(cancellationToken);
        if (scope is null || !scope.IsAuthenticated)
        {
            throw new InvalidOperationException("A trusted, authenticated execution scope is required for model routing.");
        }

        var candidates = new List<ModelRouteCandidate>();
        var reasonCode = "UnknownRole";
        if (_roster.TryGetRole(request.Role, out var role) && role is not null)
        {
            for (var index = 0; index < role.Priority.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var model = role.Priority[index];
                var outcome = await EvaluateAsync(model, request, scope, cancellationToken);
                candidates.Add(new ModelRouteCandidate(
                    index + 1, model.ProviderId, model.ModelId, outcome, model.HistoryBudgetCharacters));
            }

            reasonCode = candidates.Any(candidate => candidate.Outcome == ModelRouteCandidateOutcome.Eligible)
                ? "Selected"
                : "NoEligibleRoute";
        }

        var selection = new ModelRoleSelection(
            Guid.NewGuid(),
            request.Role,
            request.DataClassification,
            request.Policy?.Id,
            reasonCode,
            candidates.AsReadOnly());
        var selected = selection.SelectedRoute;
        var auditEvent = new ModelRoleRoutingEvent(
            selection.SelectionId,
            selection.Role,
            selection.DataClassification.ToString(),
            selection.PolicyId,
            selection.Status.ToString(),
            selection.ReasonCode,
            selection.Candidates.Count,
            selection.EligibleRoutes.Count,
            string.Join(';', selection.Candidates.Select(candidate => string.Create(
                CultureInfo.InvariantCulture,
                $"{candidate.PriorityPosition}:{candidate.ProviderId}/{candidate.ModelId}:{candidate.Outcome}"))),
            selected?.ProviderId,
            selected?.ModelId,
            selected?.PriorityPosition)
            .ToAuditEvent(scope.TenantId, scope.ExecutionId, scope.ActorId);
        await _auditEventStore.AppendAsync(auditEvent, CancellationToken.None);
        return selection;
    }

    private async ValueTask<ModelRouteCandidateOutcome> EvaluateAsync(
        ModelRosterModel model,
        ModelRoleRoutingRequest request,
        ExecutionScope scope,
        CancellationToken cancellationToken)
    {
        if (!ModelDataClassification.Permits(model.MaximumDataClassification, request.DataClassification))
        {
            return ModelRouteCandidateOutcome.ClassificationExceeded;
        }

        if (!_providerRegistry.TryGetCapabilities(model.ProviderId, out var capabilities) || capabilities is null)
        {
            return ModelRouteCandidateOutcome.ProviderNotRegistered;
        }

        if (!capabilities.ModelIds.Contains(model.ModelId))
        {
            return ModelRouteCandidateOutcome.ModelNotAdvertised;
        }

        if (model.CostCap is { } cap &&
            (model.Capability.Cost is not { } cost ||
             !StringComparer.Ordinal.Equals(cost.Currency, cap.Currency) ||
             !StringComparer.Ordinal.Equals(cost.Unit, cap.Unit) ||
             cost.Amount > cap.Amount))
        {
            return ModelRouteCandidateOutcome.CostCapExceeded;
        }

        if (request.Policy is { } policy && !ModelRouter.MeetsPolicy(model.Capability, policy))
        {
            return ModelRouteCandidateOutcome.PolicyRejected;
        }

        var resourceId = model.RouteId;
        var decision = await _modelAuthorisation.AuthoriseAsync(scope, resourceId, cancellationToken: cancellationToken);
        if (!ModelRouter.IsDecisionForRoute(decision, scope, resourceId))
        {
            throw new InvalidOperationException("Model authorisation returned a decision for a different scope or route.");
        }

        return decision.IsAllowed ? ModelRouteCandidateOutcome.Eligible : ModelRouteCandidateOutcome.Unauthorised;
    }
}
