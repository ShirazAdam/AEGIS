using Aegis.Agents;
using Aegis.Audit;
using Aegis.DataContext;
using Aegis.DataDiscovery;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Aegis.Providers;

namespace Aegis.UnitTests;

public sealed class ProviderFrameworkTests
{
    [Fact]
    public async Task FrameworkReasoningUsesGovernedProviderAndPreservesOperationIdentity()
    {
        var fixture = await CreateFixture(delegationDepth: 1);
        var operation = Guid.NewGuid();
        var reasoning = new ProviderFrameworkReasoning(fixture.AgentFactory);
        var result = await reasoning.InvokeAsync(
            new ProviderBackedAgentOptions("report-agent", AegisAgentRole.Conversation,
                "test-provider", "test-model", "Instructions"),
            new AgentInvocationRequest(fixture.Scope.TenantId, fixture.Scope.ExecutionId,
                Guid.NewGuid(), "A goal", operationId: operation));
        Assert.Equal("provider answer", result.Output);
        Assert.Equal(1, fixture.Provider.RequestCount);
        Assert.Equal(operation, fixture.Provider.LastRequest!.OperationId);

        var denied = await CreateFixture(allowModel: false, delegationDepth: 1);
        await Assert.ThrowsAsync<AuthorisationDeniedException>(async () =>
            await new ProviderFrameworkReasoning(denied.AgentFactory).InvokeAsync(
                new ProviderBackedAgentOptions("report-agent", AegisAgentRole.Conversation,
                    "test-provider", "test-model", "Instructions"),
                new AgentInvocationRequest(denied.Scope.TenantId, denied.Scope.ExecutionId, Guid.NewGuid(), "A goal")));
        Assert.Equal(0, denied.Provider.RequestCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task FrameworkReasoningProjectsOnlyGovernedContextAndAuditsDataAccess(
        bool failDataAudit,
        bool delegated)
    {
        var tenant = Guid.NewGuid();
        var identity = new ExecutionIdentity(tenant, "subject", GovernanceActorKind.Human, "subject");
        var assetId = Guid.NewGuid();
        var source = new DataSourceReference("sql", "source", DataSourceKind.SqlServer);
        var provenance = new DataMetadataProvenance(source, DataMetadataMethod.NativeSchema, DateTimeOffset.UtcNow, 1);
        var visibleField = new DataField(tenant, assetId, Guid.NewGuid(), "visible", "text", DataClassification.Public, provenance);
        var hiddenField = new DataField(tenant, assetId, Guid.NewGuid(), "hidden", "text", DataClassification.Internal, provenance);
        var permissions = new[]
        {
            new GovernancePermission(GovernanceActions.InvokeAgent, GovernanceResourceKind.Agent, "report-agent"),
            new GovernancePermission(GovernanceActions.SelectModel, GovernanceResourceKind.Model, "test-provider/test-model"),
            new GovernancePermission(GovernanceActions.GenerateDataContext, GovernanceResourceKind.DataAsset, assetId.ToString("D")),
            new GovernancePermission(GovernanceActions.ReadDataField, GovernanceResourceKind.DataField, $"{assetId:D}/{visibleField.Id:D}")
        };
        var boundaries = new[]
        {
            new GovernanceResourceBoundary(GovernanceResourceKind.Agent, "report-agent"),
            new GovernanceResourceBoundary(GovernanceResourceKind.Model, "test-provider/test-model"),
            new GovernanceResourceBoundary(GovernanceResourceKind.DataAsset, assetId.ToString("D")),
            new GovernanceResourceBoundary(GovernanceResourceKind.DataField, $"{assetId:D}/{visibleField.Id:D}")
        };
        var grant = new ExecutionScopeGrant(identity, permissions: permissions, resourceBoundaries: boundaries,
            maximumAgentDelegationDepth: delegated ? 1 : 0,
            maximumDataClassification: DataClassification.Internal);
        var scopeManager = new ScopeManager(new FixedIdentityAccessor(identity), new FixedGrantResolver(grant));
        var scope = await scopeManager.ResolveAsync(tenant, identity.SubjectId);
        var scopes = new FixedExecutionScopeAccessor(scope);
        var audit = new InMemoryAuditEventStore();
        var rules = permissions.Select((permission, index) =>
            new GovernancePolicyRule($"rule-{index}", permission, PolicyEffect.Allow, "Allowed",
                maximumDataClassification: DataClassification.Internal));
        var authorisation = new AuthorisationService(
            new StaticPolicyEngine([], [], [new GovernancePolicy("context-test", rules)]),
            new ExecutionGraphAuthorisationAuditSink(new InMemoryExecutionGraph(), audit));
        var catalogue = new InMemoryDataCatalogue();
        var accessScope = new DataAccessScope(tenant, identity.SubjectId);
        await catalogue.UpsertAsync(accessScope, new DataAsset(
            tenant, assetId, source, "asset", DataClassification.Internal,
            DataDiscoveryStatus.Complete, provenance, [visibleField, hiddenField]));
        var dataAudit = failDataAudit ? new FailDataAuditStore(audit) : (IAuditEventStore)audit;
        var context = new MetadataDataContextProvider(catalogue, new GovernanceDataAuthorisation(scopes, authorisation, dataAudit));
        var provider = new TestExecutionProvider();
        var service = new ProviderExecutionService(new ProviderRegistry([provider]), scopes,
            new GovernedOperationExecutor(authorisation, audit), audit, context,
            delegated ? new ProviderAgentDelegation(scopeManager) : null);
        var reasoning = new ProviderFrameworkReasoning(new ProviderBackedAgentFactory(service));
        var options = new ProviderBackedAgentOptions("report-agent", AegisAgentRole.Conversation,
            "test-provider", "test-model", "Instructions");
        var request = new AgentInvocationRequest(tenant, scope.ExecutionId, Guid.NewGuid(), "Goal",
            new DataContextRequest(accessScope, [assetId]));
        if (failDataAudit)
        {
            await Assert.ThrowsAsync<IOException>(async () => await reasoning.InvokeAsync(options, request));
            Assert.Equal(0, provider.RequestCount);
            return;
        }

        var result = await reasoning.InvokeAsync(
            options, request);

        Assert.Equal("provider answer", result.Output);
        var projected = Assert.Single(provider.LastRequest!.Context!.Assets);
        Assert.Equal(visibleField.Id, Assert.Single(projected.Fields).Id);
        Assert.Equal(1, provider.LastRequest.Context.OmittedFieldCount);
        Assert.Equal(source, projected.Provenance.Source);
        var dataAccessEvents = (await audit.GetExecutionEventsAsync(tenant, scope.ExecutionId))
            .Where(item => item.Kind == AuditEventKind.DataAccess)
            .ToArray();
        Assert.NotEmpty(dataAccessEvents);
        Assert.All(dataAccessEvents, item => Assert.Equal(delegated ? "report-agent" : identity.ActorId, item.ActorId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FrameworkReasoningRejectsDelegatedOrMismatchedContextBeforeDispatch(bool foreignSubject)
    {
        var context = new TestDataContextProvider();
        var delegated = await CreateFixture(dataContextProvider: context, delegationDepth: 1);
        var options = new ProviderBackedAgentOptions("report-agent", AegisAgentRole.Conversation,
            "test-provider", "test-model", "Instructions");
        var request = new DataContextRequest(
            new DataAccessScope(delegated.Scope.TenantId, delegated.Scope.SubjectId), [Guid.NewGuid()]);
        var unsupportedProvider = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ProviderFrameworkReasoning(delegated.AgentFactory).InvokeAsync(options,
                new AgentInvocationRequest(delegated.Scope.TenantId, delegated.Scope.ExecutionId,
                    Guid.NewGuid(), "Goal", request)));
        Assert.Contains("execution-scoped", unsupportedProvider.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(context.LastRequest);
        Assert.Equal(0, delegated.Provider.RequestCount);

        var foreignDelegatedScope = foreignSubject
            ? new DataAccessScope(delegated.Scope.TenantId, "another-subject")
            : new DataAccessScope(Guid.NewGuid(), delegated.Scope.SubjectId);
        var delegatedScopeMismatch = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ProviderFrameworkReasoning(delegated.AgentFactory).InvokeAsync(options,
                new AgentInvocationRequest(delegated.Scope.TenantId, delegated.Scope.ExecutionId,
                    Guid.NewGuid(), "Goal", new DataContextRequest(foreignDelegatedScope, [Guid.NewGuid()]))));
        Assert.Contains("must match", delegatedScopeMismatch.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(context.LastRequest);
        Assert.Equal(0, delegated.Provider.RequestCount);

        var root = await CreateFixture(dataContextProvider: context);
        var foreignScope = foreignSubject
            ? new DataAccessScope(root.Scope.TenantId, "another-subject")
            : new DataAccessScope(Guid.NewGuid(), root.Scope.SubjectId);
        var foreignRequest = new DataContextRequest(foreignScope, [Guid.NewGuid()]);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ProviderFrameworkReasoning(root.AgentFactory).InvokeAsync(options,
                new AgentInvocationRequest(root.Scope.TenantId, root.Scope.ExecutionId,
                    Guid.NewGuid(), "Goal", foreignRequest)));
        Assert.Null(context.LastRequest);
        Assert.Equal(0, root.Provider.RequestCount);
    }

    [Fact]
    public async Task MetadataContextProviderRejectsMissingDelegatedScopeBeforeAuthorisation()
    {
        var provider = new MetadataDataContextProvider(
            new InMemoryDataCatalogue(),
            new UnusedDataAccessAuthoriser());
        var request = new DataContextRequest(
            new DataAccessScope(Guid.NewGuid(), "subject"),
            [Guid.NewGuid()]);

        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await provider.CreateContextAsync(request, null!));
    }

    [Fact]
    public async Task DelegatedProviderUsesAgentIdentityAndRequiresDelegation()
    {
        var fixture = await CreateFixture(delegationDepth: 1);
        var agent = fixture.AgentFactory.Create(new ProviderBackedAgentOptions(
            "report-agent", AegisAgentRole.Conversation, "test-provider", "test-model", "Instructions"));
        await agent.InvokeAsync(new AgentInvocationRequest(
            fixture.Scope.TenantId, fixture.Scope.ExecutionId, Guid.NewGuid(), "Goal"));
        var events = await fixture.AuditStore.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId);
        Assert.Contains(events, item => item.Kind == AuditEventKind.Provider && item.ActorId == "report-agent");

        var denied = await CreateFixture(delegationDepth: 0);
        var deniedAgent = denied.AgentFactory.Create(new ProviderBackedAgentOptions(
            "report-agent", AegisAgentRole.Conversation, "test-provider", "test-model", "Instructions"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await deniedAgent.InvokeAsync(new AgentInvocationRequest(
                denied.Scope.TenantId, denied.Scope.ExecutionId, Guid.NewGuid(), "Goal")));
        Assert.Equal(0, denied.Provider.RequestCount);
    }

    [Fact]
    public async Task ProviderBackedAgentRequiresGovernanceAndRecordsUsageAndCost()
    {
        var fixture = await CreateFixture();
        var operationId = Guid.NewGuid();
        var providerAgent = fixture.AgentFactory.Create(new ProviderBackedAgentOptions(
            "report-agent",
            AegisAgentRole.Conversation,
            "test-provider",
            "test-model",
            "Answer the request using the assigned agent role."));

        var result = await providerAgent.InvokeAsync(new AgentInvocationRequest(
            fixture.Scope.TenantId,
            fixture.Scope.ExecutionId,
            Guid.NewGuid(),
            "private prompt",
            operationId: operationId));

        Assert.Equal("provider answer", result.Output);
        Assert.Equal(1, fixture.Provider.RequestCount);
        var events = await fixture.AuditStore.GetExecutionEventsAsync(
            fixture.Scope.TenantId,
            fixture.Scope.ExecutionId);
        var providerEvents = events
            .Where(auditEvent => auditEvent.Kind == AuditEventKind.Provider)
            .ToArray();
        Assert.Collection(
            providerEvents,
            started =>
            {
                Assert.Equal(AuditEventPhase.Started, started.Phase);
                Assert.Equal("Started", started.Attributes["outcome"]);
                Assert.True(AuditEventIntegrity.IsHash(started.Attributes["inputHash"]));
            },
            completed =>
            {
                Assert.Equal(AuditEventPhase.Completed, completed.Phase);
                Assert.Equal("Reported", completed.Attributes["costKnowledge"]);
                Assert.Equal("0.0042", completed.Attributes["costAmount"]);
                Assert.Equal("USD", completed.Attributes["costCurrency"]);
                Assert.Equal("125", completed.Attributes["inputTokens"]);
                Assert.Equal("private prompt", fixture.Provider.LastRequest?.Input);
                Assert.Equal(
                    "Answer the request using the assigned agent role.",
                    fixture.Provider.LastRequest?.Instructions);
                Assert.DoesNotContain("private prompt", string.Join("|", completed.Attributes.Values));
            });
    }

    [Fact]
    public async Task MissingModelAuthorisationPreventsProviderInvocation()
    {
        var fixture = await CreateFixture(allowModel: false);
        var providerAgent = fixture.AgentFactory.Create(new ProviderBackedAgentOptions(
            "report-agent",
            AegisAgentRole.Conversation,
            "test-provider",
            "test-model",
            "Answer the request using the assigned agent role."));

        await Assert.ThrowsAsync<AuthorisationDeniedException>(() => providerAgent.InvokeAsync(
            new AgentInvocationRequest(
                fixture.Scope.TenantId,
                fixture.Scope.ExecutionId,
                Guid.NewGuid(),
                "do not send")).AsTask());

        Assert.Equal(0, fixture.Provider.RequestCount);
        Assert.Contains(
            await fixture.AuditStore.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId),
            auditEvent =>
                auditEvent.Kind == AuditEventKind.Governance &&
                auditEvent.Attributes.TryGetValue("allowed", out var allowed) &&
                allowed == "False");
    }

    [Fact]
    public async Task DuplicateAndUncertainOperationsAreNotDispatchedAgain()
    {
        var fixture = await CreateFixture();
        fixture.Provider.ThrowOnExecution = true;
        var providerAgent = fixture.AgentFactory.Create(new ProviderBackedAgentOptions(
            "report-agent",
            AegisAgentRole.Conversation,
            "test-provider",
            "test-model",
            "Answer the request using the assigned agent role."));
        var invocation = new AgentInvocationRequest(
            fixture.Scope.TenantId,
            fixture.Scope.ExecutionId,
            Guid.NewGuid(),
            "possibly submitted",
            operationId: Guid.NewGuid());

        var uncertain = await Assert.ThrowsAsync<ProviderExecutionException>(
            () => providerAgent.InvokeAsync(invocation).AsTask());
        Assert.Equal(ProviderExecutionOutcome.Uncertain, uncertain.Outcome);
        Assert.Equal("ProviderOutcomeUnknown", uncertain.ErrorCode);
        Assert.Equal(1, fixture.Provider.RequestCount);

        var duplicate = await Assert.ThrowsAsync<ProviderExecutionException>(
            () => providerAgent.InvokeAsync(invocation).AsTask());
        Assert.Equal(ProviderExecutionOutcome.Rejected, duplicate.Outcome);
        Assert.Equal("DuplicateOperation", duplicate.ErrorCode);
        Assert.Equal(1, fixture.Provider.RequestCount);
    }

    [Fact]
    public async Task TenantMismatchAndUnavailableContextProviderFailBeforeDispatch()
    {
        var fixture = await CreateFixture();
        var providerAgent = fixture.AgentFactory.Create(new ProviderBackedAgentOptions(
            "report-agent",
            AegisAgentRole.Conversation,
            "test-provider",
            "test-model",
            "Answer the request using the assigned agent role."));
        var contextRequest = new DataContextRequest(
            new DataAccessScope(fixture.Scope.TenantId, fixture.Scope.SubjectId),
            [Guid.NewGuid()]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => providerAgent.InvokeAsync(
            new AgentInvocationRequest(
                Guid.NewGuid(),
                fixture.Scope.ExecutionId,
                Guid.NewGuid(),
                "tenant mismatch")).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => providerAgent.InvokeAsync(
            new AgentInvocationRequest(
                fixture.Scope.TenantId,
                fixture.Scope.ExecutionId,
                Guid.NewGuid(),
                "context provider unavailable",
                contextRequest)).AsTask());
        Assert.Equal(0, fixture.Provider.RequestCount);
    }

    [Fact]
    public async Task ContextMetadataIsObtainedUnderTheTrustedSubjectScope()
    {
        var contextProvider = new TestDataContextProvider();
        var fixture = await CreateFixture(dataContextProvider: contextProvider);
        var providerAgent = fixture.AgentFactory.Create(new ProviderBackedAgentOptions(
            "report-agent",
            AegisAgentRole.Conversation,
            "test-provider",
            "test-model",
            "Answer the request using the assigned agent role."));
        var contextRequest = new DataContextRequest(
            new DataAccessScope(fixture.Scope.TenantId, fixture.Scope.SubjectId),
            [Guid.NewGuid()]);

        _ = await providerAgent.InvokeAsync(new AgentInvocationRequest(
            fixture.Scope.TenantId,
            fixture.Scope.ExecutionId,
            Guid.NewGuid(),
            "use contextual metadata",
            contextRequest));

        Assert.NotNull(contextProvider.LastRequest);
        Assert.Equal(fixture.Scope.TenantId, contextProvider.LastRequest.Scope.TenantId);
        Assert.Equal(fixture.Scope.SubjectId, contextProvider.LastRequest.Scope.SubjectId);
        Assert.NotNull(fixture.Provider.LastRequest?.Context);
    }

    [Fact]
    public async Task MissingProviderStartAuditFailsClosed()
    {
        var innerAudit = new InMemoryAuditEventStore();
        var failingAudit = new FailProviderStartAuditStore(innerAudit);
        var fixture = await CreateFixture(auditStore: failingAudit);
        var providerAgent = fixture.AgentFactory.Create(new ProviderBackedAgentOptions(
            "report-agent",
            AegisAgentRole.Conversation,
            "test-provider",
            "test-model",
            "Answer the request using the assigned agent role."));

        await Assert.ThrowsAsync<IOException>(() => providerAgent.InvokeAsync(new AgentInvocationRequest(
            fixture.Scope.TenantId,
            fixture.Scope.ExecutionId,
            Guid.NewGuid(),
            "must not be dispatched")).AsTask());

        Assert.Equal(0, fixture.Provider.RequestCount);
        Assert.DoesNotContain(
            await innerAudit.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId),
            auditEvent => auditEvent.Kind == AuditEventKind.Provider);
    }

    [Fact]
    public async Task TerminalAuditFailureProducesUncertainOutcomeAndPreventsDuplicateDispatch()
    {
        var innerAudit = new InMemoryAuditEventStore();
        var failingAudit = new FailProviderCompletionAuditStore(innerAudit);
        var fixture = await CreateFixture(auditStore: failingAudit);
        var providerAgent = fixture.AgentFactory.Create(new ProviderBackedAgentOptions(
            "report-agent",
            AegisAgentRole.Conversation,
            "test-provider",
            "test-model",
            "Answer the request using the assigned agent role."));
        var invocation = new AgentInvocationRequest(
            fixture.Scope.TenantId,
            fixture.Scope.ExecutionId,
            Guid.NewGuid(),
            "provider may have completed",
            operationId: Guid.NewGuid());

        var failure = await Assert.ThrowsAsync<ProviderExecutionException>(
            () => providerAgent.InvokeAsync(invocation).AsTask());
        Assert.Equal(ProviderExecutionOutcome.Uncertain, failure.Outcome);
        Assert.Equal(1, fixture.Provider.RequestCount);
        var duplicate = await Assert.ThrowsAsync<ProviderExecutionException>(
            () => providerAgent.InvokeAsync(invocation).AsTask());
        Assert.Equal("DuplicateOperation", duplicate.ErrorCode);
        Assert.Equal(1, fixture.Provider.RequestCount);

        var providerEvents = (await innerAudit.GetExecutionEventsAsync(
                fixture.Scope.TenantId,
                fixture.Scope.ExecutionId))
            .Where(auditEvent => auditEvent.Kind == AuditEventKind.Provider)
            .ToArray();
        Assert.Contains(providerEvents, auditEvent =>
            auditEvent.Phase == AuditEventPhase.Failed &&
            auditEvent.Attributes.TryGetValue("outcome", out var outcome) &&
            outcome == "Uncertain");
    }

    [Fact]
    public void RegistryAdvertisesCapabilitiesAndRejectsDuplicateProviderIds()
    {
        var provider = new TestExecutionProvider();
        var registry = new ProviderRegistry([provider]);

        var advertised = Assert.Single(registry.Discover());

        Assert.Equal(provider.Capabilities.ProviderId, advertised.ProviderId);
        Assert.Contains("test-model", advertised.ModelIds);
        Assert.True(advertised.SupportsIdempotency);
        Assert.True(registry.TryGetCapabilities("test-provider", out _));
        Assert.Throws<InvalidOperationException>(() => registry.Register(new TestExecutionProvider()));
        Assert.Throws<ArgumentException>(() => new ProviderCost(ProviderCostKnowledge.Reported, 0.1m, "usd"));
        Assert.Equal(ProviderCostKnowledge.Unknown, ProviderCost.Unknown.Knowledge);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("refused")]
    [InlineData("tenant")]
    [InlineData("execution")]
    [InlineData("operation")]
    [InlineData("model")]
    [InlineData("provider")]
    [InlineData("digest")]
    public async Task UnconfirmedLookupNeverBecomesPermissionToExecute(string mismatch)
    {
        var ledger = new RecordingLedger(lookup: true, pinnedHash: mismatch == "digest" ? new string('A', 64) : null);
        var provider = new LookupProvider(mismatch);
        var fixture = await CreateFixture(ledger: ledger, executionProvider: provider);
        var failure = await Assert.ThrowsAsync<ProviderExecutionException>(() => InvokeAsync(fixture));
        Assert.Equal(ProviderExecutionOutcome.Uncertain, failure.Outcome);
        Assert.Equal(ProviderExecutionOutcome.Uncertain, ledger.Terminal);
        Assert.Equal(1, provider.LookupCount);
        Assert.Equal(0, provider.RequestCount);
    }

    [Theory]
    [InlineData(AuditEventKind.Model)]
    [InlineData(AuditEventKind.Agent)]
    public async Task EnclosingTerminalAuditFailurePreventsDurableCompletion(AuditEventKind kind)
    {
        var ledger = new RecordingLedger();
        var fixture = await CreateFixture(ledger: ledger,
            auditStore: new FailProviderCompletionAuditStore(new InMemoryAuditEventStore(), kind));

        var failure = await Assert.ThrowsAsync<ProviderExecutionException>(() => InvokeAsync(fixture));
        Assert.Equal(ProviderExecutionOutcome.Uncertain, failure.Outcome);
        Assert.Equal(ProviderExecutionOutcome.Uncertain, ledger.Terminal);
        Assert.False(ledger.CanReconcile); // Advertising idempotency alone is not a retrieval contract.
        Assert.Equal(1, fixture.Provider.RequestCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LostProviderFencePreventsSubmissionOrWithholdsCompletedOutput(bool started)
    {
        var ledger = new RecordingLedger(started: started, finished: false);
        var fixture = await CreateFixture(ledger: ledger);
        var failure = await Assert.ThrowsAsync<ProviderExecutionException>(() => InvokeAsync(fixture));
        Assert.Equal(ProviderExecutionOutcome.Uncertain, failure.Outcome);
        Assert.Equal(started ? 1 : 0, fixture.Provider.RequestCount);
    }

    private static Task<AgentInvocationResult> InvokeAsync(Fixture fixture) =>
        fixture.AgentFactory.Create(new ProviderBackedAgentOptions("report-agent", AegisAgentRole.Conversation,
            "test-provider", "test-model", "Instructions")).InvokeAsync(new AgentInvocationRequest(
            fixture.Scope.TenantId, fixture.Scope.ExecutionId, Guid.NewGuid(), "sensitive input")).AsTask();

    private static async Task<Fixture> CreateFixture(
        bool allowModel = true,
        IAuditEventStore? auditStore = null,
        IDataContextProvider? dataContextProvider = null,
        int? delegationDepth = null,
        IProviderExecutionLedger? ledger = null,
        TestExecutionProvider? executionProvider = null)
    {
        var tenantId = Guid.NewGuid();
        var providerId = "test-provider";
        var modelId = "test-model";
        var agentId = "report-agent";
        var modelResourceId = $"{providerId}/{modelId}";
        var identity = new ExecutionIdentity(
            tenantId,
            "provider-test-subject",
            GovernanceActorKind.Human,
            "provider-framework-test");
        var permissions = new List<GovernancePermission>
        {
            new(GovernanceActions.InvokeAgent, GovernanceResourceKind.Agent, agentId)
        };
        var boundaries = new List<GovernanceResourceBoundary>
        {
            new(GovernanceResourceKind.Agent, agentId)
        };
        if (allowModel)
        {
            permissions.Add(new GovernancePermission(
                GovernanceActions.SelectModel,
                GovernanceResourceKind.Model,
                modelResourceId));
            boundaries.Add(new GovernanceResourceBoundary(
                GovernanceResourceKind.Model,
                modelResourceId));
        }

        var grant = new ExecutionScopeGrant(identity, permissions: permissions, resourceBoundaries: boundaries,
            maximumAgentDelegationDepth: delegationDepth ?? 0);
        var scopeManager = new ScopeManager(
            new FixedIdentityAccessor(identity),
            new FixedGrantResolver(grant));
        var scope = await scopeManager.ResolveAsync(tenantId, identity.SubjectId);
        var eventStore = auditStore ?? new InMemoryAuditEventStore();
        var authorisationService = new AuthorisationService(
            new StaticPolicyEngine(
                [],
                [],
                [
                    new GovernancePolicy(
                        "provider-test-policy",
                        [
                            new GovernancePolicyRule(
                                "allow-provider-agent",
                                new GovernancePermission(
                                    GovernanceActions.InvokeAgent,
                                    GovernanceResourceKind.Agent,
                                    agentId),
                                PolicyEffect.Allow,
                                "ProviderAgentAllowed"),
                            new GovernancePolicyRule(
                                "allow-provider-model",
                                new GovernancePermission(
                                    GovernanceActions.SelectModel,
                                    GovernanceResourceKind.Model,
                                    modelResourceId),
                                PolicyEffect.Allow,
                                "ProviderModelAllowed")
                        ])
                ]),
            new ExecutionGraphAuthorisationAuditSink(new InMemoryExecutionGraph(), eventStore));
        var operationExecutor = new GovernedOperationExecutor(authorisationService, eventStore);
        var provider = executionProvider ?? new TestExecutionProvider();
        var registry = new ProviderRegistry([provider]);
        var executionService = new ProviderExecutionService(
            registry,
            new FixedExecutionScopeAccessor(scope),
            operationExecutor,
            eventStore,
            dataContextProvider,
            delegationDepth.HasValue ? new ProviderAgentDelegation(scopeManager) : null,
            ledger);

        return new Fixture(
            scope,
            eventStore,
            provider,
            new ProviderBackedAgentFactory(executionService));
    }

    private sealed record Fixture(
        ExecutionScope Scope,
        IAuditEventStore AuditStore,
        TestExecutionProvider Provider,
        ProviderBackedAgentFactory AgentFactory);

    private sealed class RecordingLedger(
        bool lookup = false, string? pinnedHash = null, bool started = true, bool finished = true) : IProviderExecutionLedger
    {
        public bool CanReconcile { get; private set; }
        public ProviderExecutionOutcome? Terminal { get; private set; }

        public ValueTask<ProviderExecutionClaim?> ClaimAsync(
            ProviderOperationKey key, string requestHash, bool canReconcile, Guid? goalLeaseToken,
            bool allowRejectedRetry = true, CancellationToken cancellationToken = default)
        {
            CanReconcile = canReconcile;
            Assert.True(AuditEventIntegrity.IsHash(requestHash));
            return ValueTask.FromResult<ProviderExecutionClaim?>(
                new(key, Guid.NewGuid(), goalLeaseToken, lookup ? 2 : 1, lookup, pinnedHash));
        }

        public ValueTask<bool> MarkStartedAsync(ProviderExecutionClaim claim, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(started);

        public ValueTask<bool> FinishAsync(
            ProviderExecutionClaim claim, ProviderExecutionOutcome outcome, string? outputHash,
            CancellationToken cancellationToken = default)
        {
            Terminal = outcome;
            return ValueTask.FromResult(finished);
        }
    }

    private sealed class LookupProvider(string mismatch) : TestExecutionProvider, IProviderOperationReconciler
    {
        public int LookupCount { get; private set; }
        public string RecoveryNamespace => "fixture";

        public ValueTask<ProviderOperationResult?> RetrieveAsync(
            ProviderOperationKey key, string modelId, CancellationToken cancellationToken = default)
        {
            LookupCount++;
            var response = mismatch == "refused"
                ? new ProviderExecutionResponse(key.OperationId, ProviderId, ProviderExecutionOutcome.Rejected,
                    ProviderCost.Unknown, errorCode: OpenAiCompatibleProvider.ProviderAuthenticationRejectedErrorCode)
                : new ProviderExecutionResponse(mismatch == "operation" ? Guid.NewGuid() : key.OperationId,
                    mismatch == "provider" ? "another" : ProviderId, ProviderExecutionOutcome.Completed,
                    ProviderCost.Unknown, "retrieved output");
            return ValueTask.FromResult<ProviderOperationResult?>(mismatch == "missing" ? null : new(
                mismatch switch
                {
                    "tenant" => key with { TenantId = Guid.NewGuid() },
                    "execution" => key with { ExecutionId = Guid.NewGuid() },
                    _ => key
                }, mismatch == "model" ? "another" : modelId, response));
        }
    }

    private class TestExecutionProvider : IExecutionProvider
    {
        public string ProviderId => "test-provider";
        public ProviderCapabilities Capabilities { get; } = new(
            "test-provider",
            ["test-model"],
            supportsIdempotency: true,
            reportsUsage: true,
            ProviderCostReporting.Reported);
        public int RequestCount { get; private set; }
        public ProviderExecutionRequest? LastRequest { get; private set; }
        public bool ThrowOnExecution { get; set; }

        public ValueTask<ProviderExecutionResponse> ExecuteAsync(
            ProviderExecutionRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequestCount++;
            LastRequest = request;
            if (ThrowOnExecution)
            {
                return ValueTask.FromException<ProviderExecutionResponse>(
                    new IOException("Provider connection ended without a final response."));
            }

            return ValueTask.FromResult(new ProviderExecutionResponse(
                request.OperationId,
                ProviderId,
                ProviderExecutionOutcome.Completed,
                new ProviderCost(ProviderCostKnowledge.Reported, 0.0042m, "USD"),
                output: "provider answer",
                usage: new ProviderUsage(125, 24),
                providerRequestId: "test-request-1"));
        }
    }

    private sealed class FixedExecutionScopeAccessor(ExecutionScope scope) : ICurrentExecutionScopeAccessor
    {
        public ValueTask<ExecutionScope?> GetCurrentScopeAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<ExecutionScope?>(scope);
        }
    }

    private sealed class FixedIdentityAccessor(ExecutionIdentity identity) : ITrustedExecutionIdentityAccessor
    {
        public ValueTask<ExecutionIdentity?> GetCurrentIdentityAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<ExecutionIdentity?>(identity);
        }
    }

    private sealed class FixedGrantResolver(ExecutionScopeGrant grant) : IExecutionScopeGrantResolver
    {
        public ValueTask<ExecutionScopeGrant?> ResolveAsync(
            ExecutionIdentity identity,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<ExecutionScopeGrant?>(
                identity == grant.Identity ? grant : null);
        }
    }

    private sealed class FailProviderStartAuditStore(IAuditEventStore inner) : IAuditEventStore
    {
        public ValueTask<AuditEvent> AppendAsync(
            AuditEvent auditEvent,
            CancellationToken cancellationToken = default) =>
            auditEvent.Kind == AuditEventKind.Provider && auditEvent.Phase == AuditEventPhase.Started
                ? ValueTask.FromException<AuditEvent>(new IOException("Provider audit is unavailable."))
                : inner.AppendAsync(auditEvent, cancellationToken);

        public ValueTask<IReadOnlyList<AuditEvent>> GetExecutionEventsAsync(
            Guid tenantId,
            Guid executionId,
            CancellationToken cancellationToken = default) =>
            inner.GetExecutionEventsAsync(tenantId, executionId, cancellationToken);
    }

    private sealed class FailDataAuditStore(IAuditEventStore inner) : IAuditEventStore
    {
        public ValueTask<AuditEvent> AppendAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default) =>
            auditEvent.Kind == AuditEventKind.DataAccess
                ? ValueTask.FromException<AuditEvent>(new IOException("Data access audit is unavailable."))
                : inner.AppendAsync(auditEvent, cancellationToken);

        public ValueTask<IReadOnlyList<AuditEvent>> GetExecutionEventsAsync(
            Guid tenantId, Guid executionId, CancellationToken cancellationToken = default) =>
            inner.GetExecutionEventsAsync(tenantId, executionId, cancellationToken);
    }

    private sealed class FailProviderCompletionAuditStore(
        IAuditEventStore inner, AuditEventKind kind = AuditEventKind.Provider) : IAuditEventStore
    {
        private bool _failed;

        public ValueTask<AuditEvent> AppendAsync(
            AuditEvent auditEvent,
            CancellationToken cancellationToken = default)
        {
            if (!_failed &&
                auditEvent.Kind == kind &&
                auditEvent.Phase == AuditEventPhase.Completed)
            {
                _failed = true;
                return ValueTask.FromException<AuditEvent>(new IOException("Provider completion audit failed."));
            }

            return inner.AppendAsync(auditEvent, cancellationToken);
        }

        public ValueTask<IReadOnlyList<AuditEvent>> GetExecutionEventsAsync(
            Guid tenantId,
            Guid executionId,
            CancellationToken cancellationToken = default) =>
            inner.GetExecutionEventsAsync(tenantId, executionId, cancellationToken);
    }

    private sealed class TestDataContextProvider : IDataContextProvider
    {
        public DataContextRequest? LastRequest { get; private set; }

        public ValueTask<DataContextDocument> CreateContextAsync(
            DataContextRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastRequest = request;
            return ValueTask.FromResult(new DataContextDocument(
                [],
                request.AssetIds.Count,
                0,
                [],
                DateTimeOffset.UtcNow,
                isComplete: false));
        }
    }

    private sealed class UnusedDataAccessAuthoriser : IDataAccessAuthoriser
    {
        public ValueTask<DataAuthorisationDecision> AuthoriseAsync(
            DataAuthorisationRequest request,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("A missing delegated scope must be rejected before authorisation.");
    }
}
