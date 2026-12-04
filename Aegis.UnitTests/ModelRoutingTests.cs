using Aegis.Agents;
using Aegis.Audit;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Aegis.Models;
using Aegis.Providers;

namespace Aegis.UnitTests;

public sealed class ModelRoutingTests
{
    private static readonly RoutingCriterion[] AllCriteria =
    [
        RoutingCriterion.Cost,
        RoutingCriterion.Latency,
        RoutingCriterion.ContextWindow,
        RoutingCriterion.ReasoningQuality,
        RoutingCriterion.ToolSupport,
        RoutingCriterion.CodeGenerationQuality
    ];

    [Fact]
    public async Task SelectAsyncFiltersUnauthorisedAndUnregisteredRoutesBeforeRanking()
    {
        var profiles = new[]
        {
            Capability("test-provider", "cheap", cost: Quote(0.10m), latency: 400, context: 8_000, reasoning: 60, tools: true, code: 55),
            Capability("test-provider", "expensive", cost: Quote(0.50m), latency: 100, context: 32_000, reasoning: 95, tools: true, code: 90),
            Capability("restricted-provider", "denied", cost: Quote(0.01m), latency: 1, context: 1_000_000, reasoning: 100, tools: true, code: 100),
            Capability("missing-provider", "missing", cost: Quote(0.001m), latency: 1, context: 1_000_000, reasoning: 100, tools: true, code: 100)
        };
        var fixture = await CreateFixture(profiles, ["test-provider", "restricted-provider"], ["test-provider/cheap", "test-provider/expensive"]);

        var selection = await fixture.Router.SelectAsync(CostFirstPolicy());

        Assert.Equal(ModelSelectionStatus.Selected, selection.Status);
        Assert.Equal("cheap", selection.SelectedModel?.ModelId);
        Assert.Equal(2, selection.EligibleCandidateCount);
        Assert.Equal(1, selection.UnauthorisedCandidateCount);
        Assert.Equal(1, selection.UnavailableProviderCount);

        var routingEvent = Assert.Single(
            await fixture.AuditStore.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId),
            auditEvent => auditEvent.Name == "ModelRoutingSelection");
        Assert.Equal(AuditEventKind.Model, routingEvent.Kind);
        Assert.Equal("Selected", routingEvent.Attributes["outcome"]);
        Assert.Equal("test-provider", routingEvent.Attributes["providerId"]);
        Assert.Equal("cheap", routingEvent.Attributes["modelId"]);
        Assert.Equal("1", routingEvent.Attributes["unauthorisedCandidateCount"]);
    }

    [Fact]
    public async Task SelectAsyncUsesOnlyComparableCostsAndReportsUnknownCriteria()
    {
        var profiles = new[]
        {
            Capability("test-provider", "usd-quoted", cost: Quote(0.30m)),
            Capability("test-provider", "foreign-unit", cost: Quote(0.001m, "EUR", "per-million-input-tokens")),
            Capability("test-provider", "unknown", cost: null)
        };
        var fixture = await CreateFixture(
            profiles,
            ["test-provider"],
            profiles.Select(RouteId));
        var policy = CostFirstPolicy();

        var selection = await fixture.Router.SelectAsync(policy);

        Assert.Equal("usd-quoted", selection.SelectedModel?.ModelId);
        Assert.Contains(RoutingCriterion.Latency, selection.UnavailableRankingCriteria);
        Assert.Equal(3, selection.EligibleCandidateCount);

        var cappedSelection = await fixture.Router.SelectAsync(new RoutingPolicy(
            "cost-ceiling",
            AllCriteria,
            costPreference: new ModelCostPreference(
                "USD",
                "per-million-input-tokens",
                maximumAmount: 0.20m)));
        Assert.Equal(ModelSelectionStatus.NoEligibleRoute, cappedSelection.Status);
        Assert.Equal(3, cappedSelection.PolicyRejectedCandidateCount);
    }

    [Fact]
    public async Task SelectAsyncFiltersUnknownHardRequirementsAndAuditsNoSelection()
    {
        var profiles = new[]
        {
            Capability("test-provider", "unknown-context", latency: 100, tools: true),
            Capability("test-provider", "too-small", latency: 100, context: 1_000, tools: true),
            Capability("test-provider", "too-slow", latency: 900, context: 20_000, tools: true),
            Capability("test-provider", "no-tools", latency: 100, context: 20_000, tools: false)
        };
        var fixture = await CreateFixture(profiles, ["test-provider"], profiles.Select(RouteId));
        var policy = new RoutingPolicy(
            "large-context",
            AllCriteria,
            minimumContextWindowTokens: 10_000,
            maximumLatencyMilliseconds: 500,
            requireToolSupport: true,
            costPreference: new ModelCostPreference("USD", "per-million-input-tokens"));

        var selection = await fixture.Router.SelectAsync(policy);

        Assert.Equal(ModelSelectionStatus.NoEligibleRoute, selection.Status);
        Assert.Null(selection.SelectedModel);
        Assert.Equal("NoEligibleRoute", selection.ReasonCode);
        Assert.Equal(4, selection.PolicyRejectedCandidateCount);

        var routingEvent = Assert.Single(
            await fixture.AuditStore.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId),
            auditEvent => auditEvent.Name == "ModelRoutingSelection");
        Assert.Equal("NoEligibleRoute", routingEvent.Attributes["outcome"]);
        Assert.Equal("4", routingEvent.Attributes["policyRejectedCandidateCount"]);
        Assert.False(routingEvent.Attributes.ContainsKey("modelId"));
    }

    [Fact]
    public async Task SelectAsyncUsesOrdinalTieBreakWhenAllCapabilityValuesAreUnknown()
    {
        var profiles = new[]
        {
            Capability("test-provider", "zeta"),
            Capability("test-provider", "alpha")
        };
        var fixture = await CreateFixture(profiles, ["test-provider"], profiles.Select(RouteId));

        var selection = await fixture.Router.SelectAsync(UnknownValuesPolicy("unknowns"));

        Assert.Equal("alpha", selection.SelectedModel?.ModelId);
        Assert.Equal(AllCriteria.Length, selection.UnavailableRankingCriteria.Count);
    }

    [Fact]
    public async Task SelectAsyncFailsClosedWhenDurableSelectionAuditFails()
    {
        var profiles = new[] { Capability("test-provider", "only-route") };
        var innerAudit = new InMemoryAuditEventStore();
        var fixture = await CreateFixture(
            profiles,
            ["test-provider"],
            profiles.Select(RouteId),
            new FailRoutingAuditStore(innerAudit));

        await Assert.ThrowsAsync<IOException>(() =>
            fixture.Router.SelectAsync(UnknownValuesPolicy("no-metrics")).AsTask());
        Assert.DoesNotContain(
            await innerAudit.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId),
            auditEvent => auditEvent.Name == "ModelRoutingSelection");
    }

    [Fact]
    public async Task SelectAsyncRequiresAnAuthenticatedCurrentScope()
    {
        var profiles = new[] { Capability("test-provider", "only-route") };
        var fixture = await CreateFixture(
            profiles,
            ["test-provider"],
            profiles.Select(RouteId),
            returnNullScope: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Router.SelectAsync(UnknownValuesPolicy("no-scope")).AsTask());
        Assert.Empty(await fixture.AuditStore.GetExecutionEventsAsync(
            fixture.Scope.TenantId,
            fixture.Scope.ExecutionId));
    }

    private static RoutingPolicy CostFirstPolicy() =>
        new(
            "cost-first",
            AllCriteria,
            costPreference: new ModelCostPreference("USD", "per-million-input-tokens"));

    private static RoutingPolicy UnknownValuesPolicy(string id) =>
        new(
            id,
            AllCriteria,
            costPreference: new ModelCostPreference("USD", "per-million-input-tokens"));

    private static ModelCapability Capability(
        string providerId,
        string modelId,
        ModelCostQuote? cost = null,
        int? latency = null,
        long? context = null,
        decimal? reasoning = null,
        bool? tools = null,
        decimal? code = null) =>
        new(
            providerId,
            modelId,
            ModelFamily.Other,
            cost,
            latency,
            context,
            reasoning,
            tools,
            code);

    private static ModelCostQuote Quote(
        decimal amount,
        string currency = "USD",
        string unit = "per-million-input-tokens") =>
        new(amount, currency, unit);

    private static string RouteId(ModelCapability capability) =>
        $"{capability.ProviderId}/{capability.ModelId}";

    private static async Task<Fixture> CreateFixture(
        IReadOnlyList<ModelCapability> profiles,
        IEnumerable<string> registeredProviderIds,
        IEnumerable<string> allowedRoutes,
        IAuditEventStore? auditStore = null,
        ExecutionScope? scope = null,
        bool returnNullScope = false)
    {
        var tenantId = Guid.NewGuid();
        var identity = new ExecutionIdentity(
            tenantId,
            "routing-test-subject",
            GovernanceActorKind.Human,
            "model-routing-test");
        var innerAudit = auditStore ?? new InMemoryAuditEventStore();
        var allowedRouteSet = allowedRoutes.ToHashSet(StringComparer.Ordinal);
        var grants = allowedRouteSet
            .Select(route => new GovernancePermission(
                GovernanceActions.SelectModel,
                GovernanceResourceKind.Model,
                route))
            .ToArray();
        var boundaries = allowedRouteSet
            .Select(route => new GovernanceResourceBoundary(GovernanceResourceKind.Model, route))
            .ToArray();
        var grant = new ExecutionScopeGrant(
            identity,
            permissions: grants,
            resourceBoundaries: boundaries);
        var resolvedScope = await new ScopeManager(
            new FixedIdentityAccessor(identity),
            new FixedGrantResolver(grant)).ResolveAsync(tenantId, identity.SubjectId);
        var activeScope = returnNullScope ? null : scope ?? resolvedScope;
        var policyRules = allowedRouteSet
            .Select((route, index) => new GovernancePolicyRule(
                $"allow-model-{index}",
                new GovernancePermission(GovernanceActions.SelectModel, GovernanceResourceKind.Model, route),
                PolicyEffect.Allow,
                "ModelAllowed"))
            .ToArray();
        var authorisationService = new AuthorisationService(
            new StaticPolicyEngine([], [], [new GovernancePolicy("routing-test-policy", policyRules)]),
            new ExecutionGraphAuthorisationAuditSink(new InMemoryExecutionGraph(), innerAudit));
        var modelAuthorisation = new OperationAuthorisation(authorisationService);
        var providers = registeredProviderIds
            .Distinct(StringComparer.Ordinal)
            .Select(providerId => new TestExecutionProvider(
                providerId,
                profiles.Where(profile => StringComparer.Ordinal.Equals(profile.ProviderId, providerId))
                    .Select(profile => profile.ModelId)))
            .ToArray();
        var router = new ModelRouter(
            new ProviderRegistry(providers),
            new FixedScopeAccessor(activeScope),
            modelAuthorisation,
            innerAudit,
            new ModelCapabilityCatalogue(profiles));
        return new Fixture(resolvedScope, innerAudit, router);
    }

    private sealed record Fixture(ExecutionScope Scope, IAuditEventStore AuditStore, IModelRouter Router);

    private sealed class TestExecutionProvider(string providerId, IEnumerable<string> modelIds) : IExecutionProvider
    {
        public string ProviderId => providerId;
        public ProviderCapabilities Capabilities { get; } = new(
            providerId,
            modelIds,
            supportsIdempotency: false,
            reportsUsage: false,
            ProviderCostReporting.None);

        public ValueTask<ProviderExecutionResponse> ExecuteAsync(
            ProviderExecutionRequest request,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException<ProviderExecutionResponse>(
                new NotSupportedException("Routing tests do not execute providers."));
    }

    private sealed class FixedScopeAccessor(ExecutionScope? scope) : ICurrentExecutionScopeAccessor
    {
        public ValueTask<ExecutionScope?> GetCurrentScopeAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(scope);
        }
    }

    private sealed class FixedIdentityAccessor(ExecutionIdentity identity) : ITrustedExecutionIdentityAccessor
    {
        public ValueTask<ExecutionIdentity?> GetCurrentIdentityAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ExecutionIdentity?>(identity);
    }

    private sealed class FixedGrantResolver(ExecutionScopeGrant grant) : IExecutionScopeGrantResolver
    {
        public ValueTask<ExecutionScopeGrant?> ResolveAsync(
            ExecutionIdentity identity,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ExecutionScopeGrant?>(identity == grant.Identity ? grant : null);
    }

    private sealed class FailRoutingAuditStore(IAuditEventStore inner) : IAuditEventStore
    {
        public ValueTask<AuditEvent> AppendAsync(
            AuditEvent auditEvent,
            CancellationToken cancellationToken = default) =>
            auditEvent.Name == "ModelRoutingSelection"
                ? ValueTask.FromException<AuditEvent>(new IOException("Model routing audit is unavailable."))
                : inner.AppendAsync(auditEvent, cancellationToken);

        public ValueTask<IReadOnlyList<AuditEvent>> GetExecutionEventsAsync(
            Guid tenantId,
            Guid executionId,
            CancellationToken cancellationToken = default) =>
            inner.GetExecutionEventsAsync(tenantId, executionId, cancellationToken);
    }
}
