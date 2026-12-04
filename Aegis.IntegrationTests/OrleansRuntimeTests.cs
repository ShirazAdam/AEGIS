using Aegis.Audit;
using Aegis.DataContext;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Aegis.Orleans;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Hosting;
using Orleans.TestingHost;

namespace Aegis.IntegrationTests;

public sealed class OrleansRuntimeTests : IAsyncLifetime
{
    private readonly InMemoryExecutionGraph _graph = new();
    private readonly InMemoryAuditEventStore _auditStore = new();
    private readonly TestCluster _cluster;
    private ExecutionScope _scope = null!;

    public OrleansRuntimeTests()
    {
        RuntimeTestServices.Graph = _graph;
        RuntimeTestServices.AuditStore = _auditStore;
        var builder = new TestClusterBuilder();
        builder.AddSiloBuilderConfigurator<RuntimeSiloConfigurator>();
        _cluster = builder.Build();
    }

    public async Task InitializeAsync()
    {
        var identity = new ExecutionIdentity(
            Guid.NewGuid(),
            "integration-subject",
            GovernanceActorKind.Human,
            "runtime-integration-test");
        var grant = new ExecutionScopeGrant(
            identity,
            permissions:
            [
                new GovernancePermission(GovernanceActions.InvokeTool, GovernanceResourceKind.Tool)
            ],
            resourceBoundaries:
            [
                new GovernanceResourceBoundary(GovernanceResourceKind.Tool, "reports.read")
            ]);
        _scope = await new ScopeManager(
            new FixedIdentityAccessor(identity),
            new FixedGrantResolver(grant)).ResolveAsync(identity.TenantId, identity.SubjectId);
        RuntimeTestServices.Scope = _scope;
        await _cluster.DeployAsync();
    }

    public Task DisposeAsync() => _cluster.DisposeAsync().AsTask();

    [Fact]
    public async Task GoalAndTaskGrainsEnforceVersionedGraphEventsAndRejectCrossTenantCalls()
    {
        var tenantId = _scope.TenantId;
        var executionId = _scope.ExecutionId;
        var goalId = Guid.NewGuid();
        var goal = _cluster.GrainFactory.GetGrain<IGoalGrain>(RuntimeGrainKey.Create(tenantId, goalId));
        var createdAt = DateTimeOffset.UtcNow;

        var created = await goal.UpsertAsync(new RuntimeEntityUpdate(
            tenantId,
            executionId,
            "Prepare report",
            RuntimeEntityStatus.Created,
            0,
            null,
            createdAt));
        Assert.Equal(1, created.Version);

        var running = new RuntimeEntityUpdate(
            tenantId,
            executionId,
            "Prepare report",
            RuntimeEntityStatus.Running,
            created.Version,
            null,
            createdAt.AddSeconds(1));
        var failed = new RuntimeEntityUpdate(
            tenantId,
            executionId,
            "Prepare report",
            RuntimeEntityStatus.Failed,
            created.Version,
            null,
            createdAt.AddSeconds(2));
        var outcomes = await Task.WhenAll(
            TryUpdateAsync(goal, running),
            TryUpdateAsync(goal, failed));
        Assert.Single(outcomes, outcome => outcome);

        var snapshot = await goal.GetAsync(tenantId, executionId);
        Assert.NotNull(snapshot);
        Assert.True(snapshot.Status is RuntimeEntityStatus.Running or RuntimeEntityStatus.Failed);
        Assert.Equal(2, snapshot.Version);

        var graphNodes = await _graph.GetNodesAsync(tenantId);
        Assert.Equal(2, graphNodes.Count);
        Assert.Single(await _graph.GetRelationshipsAsync(
            tenantId,
            goalId,
            ExecutionGraphDirection.Incoming,
            ExecutionRelationshipType.GeneratedBy));
        var events = await _auditStore.GetExecutionEventsAsync(tenantId, executionId);
        Assert.Equal(2, events.Count);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => goal.GetAsync(Guid.NewGuid(), executionId));

        var taskId = Guid.NewGuid();
        var task = _cluster.GrainFactory.GetGrain<ITaskGrain>(RuntimeGrainKey.Create(tenantId, taskId));
        var taskCreated = await task.UpsertAsync(new RuntimeEntityUpdate(
            tenantId,
            executionId,
            "Collect evidence",
            RuntimeEntityStatus.Created,
            0,
            goalId,
            DateTimeOffset.UtcNow));
        var dueAt = DateTimeOffset.UtcNow.AddMinutes(2);
        var scheduledAt = DateTimeOffset.UtcNow;
        var scheduled = await task.ScheduleAsync(
            tenantId,
            executionId,
            taskCreated.Version,
            dueAt,
            scheduledAt);
        Assert.Equal(RuntimeEntityStatus.Scheduled, scheduled.Status);
        Assert.Equal(dueAt, scheduled.ScheduledAt);

        var planner = _cluster.GrainFactory.GetGrain<IPlannerGrain>(RuntimeGrainKey.Create(tenantId, executionId));
        var planRequest = new RuntimePlan(
            tenantId,
            executionId,
            0,
            [new RuntimePlanStep(taskId, Array.Empty<Guid>())],
            DateTimeOffset.UtcNow);
        var savedPlan = await planner.SavePlanAsync(planRequest);
        Assert.Equal(1, savedPlan.ExpectedVersion);
        var retriedPlan = await planner.SavePlanAsync(planRequest);
        Assert.Equal(savedPlan.ExpectedVersion, retriedPlan.ExpectedVersion);
        Assert.Equal(savedPlan.Steps, retriedPlan.Steps);

        var validation = _cluster.GrainFactory.GetGrain<IValidatorGrain>(RuntimeGrainKey.Create(tenantId, executionId));
        var validationResult = await validation.ValidatePlanAsync(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            savedPlan);
        Assert.True(validationResult.IsValid);

        var conversationId = Guid.NewGuid();
        var conversation = _cluster.GrainFactory.GetGrain<IConversationGrain>(
            RuntimeGrainKey.Create(tenantId, conversationId));
        var turn = new ConversationTurnReference(
            Guid.NewGuid(),
            new string('a', 64),
            DateTimeOffset.UtcNow);
        var conversationSnapshot = await conversation.AppendTurnReferenceAsync(tenantId, executionId, turn);
        Assert.Single(conversationSnapshot.Turns);
        Assert.Single((await conversation.GetConversationAsync(tenantId, executionId)).Turns);

        var assetId = Guid.NewGuid();
        var catalogue = _cluster.GrainFactory.GetGrain<IDataCatalogueGrain>(RuntimeGrainKey.Create(tenantId, assetId));
        await catalogue.UpsertAssetAsync(
            executionId,
            new DataAssetMetadata(
                tenantId,
                assetId,
                "Customer metadata",
                "Schema metadata only",
                DataClassification.Internal,
                "crm.customer",
                DateTimeOffset.UtcNow));
        var asset = await catalogue.GetAssetAsync(tenantId, executionId, assetId);
        Assert.NotNull(asset);
        Assert.Equal(1, asset.Version);

        var policy = _cluster.GrainFactory.GetGrain<IPolicyGrain>(RuntimeGrainKey.Create(tenantId, executionId));
        var policyResult = await policy.AuthoriseAsync(
            tenantId,
            executionId,
            GovernanceActions.InvokeTool,
            (int)GovernanceResourceKind.Tool,
            "reports.read");
        Assert.True(policyResult.IsAllowed);

        var audit = _cluster.GrainFactory.GetGrain<IAuditGrain>(RuntimeGrainKey.Create(tenantId, executionId));
        var appendedAudit = await audit.AppendAsync(new RuntimeAuditEvent(
            Guid.NewGuid(),
            tenantId,
            executionId,
            (int)AuditEventKind.Decision,
            "RuntimeIntegrationEvidence",
            _scope.ActorId,
            null,
            (int)AuditEventPhase.Observed,
            DateTimeOffset.UtcNow,
            new Dictionary<string, string> { ["test"] = "passed" },
            0));
        Assert.True(appendedAudit.SequenceNumber > 0);

        var graphGrain = _cluster.GrainFactory.GetGrain<IExecutionGraphGrain>(
            RuntimeGrainKey.Create(tenantId, executionId));
        var nodeId = Guid.NewGuid();
        await graphGrain.AppendNodeAsync(tenantId, executionId, new RuntimeGraphNode(
            nodeId,
            (int)ExecutionNodeType.Artifact,
            "runtime artifact",
            DateTimeOffset.UtcNow,
            new Dictionary<string, string>()));
        Assert.NotNull(await graphGrain.GetNodeAsync(tenantId, executionId, nodeId));
    }

    private static async Task<bool> TryUpdateAsync(IGoalGrain goal, RuntimeEntityUpdate update)
    {
        try
        {
            await goal.UpsertAsync(update);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public sealed class RuntimeSiloConfigurator : ISiloConfigurator
    {
        public void Configure(ISiloBuilder siloBuilder)
        {
            siloBuilder.AddMemoryGrainStorage("AegisRuntime");
            siloBuilder.UseInMemoryReminderService();
            siloBuilder.ConfigureServices(services =>
            {
                services.AddSingleton<IRuntimeOperationAuthorizer, TestRuntimeOperationAuthorizer>();
                services.AddSingleton<IExecutionGraph>(RuntimeTestServices.Graph);
                services.AddSingleton<IAuditEventStore>(RuntimeTestServices.AuditStore);
                services.AddSingleton<ICurrentExecutionScopeAccessor, TestExecutionScopeAccessor>();
                services.AddSingleton<IAuthorisationService>(serviceProvider =>
                    new AuthorisationService(
                        new StaticPolicyEngine(
                            [],
                            [],
                            [
                                new GovernancePolicy(
                                    "runtime-test-policy",
                                    [
                                        new GovernancePolicyRule(
                                            "allow-runtime-test-tool",
                                            new GovernancePermission(
                                                GovernanceActions.InvokeTool,
                                                GovernanceResourceKind.Tool,
                                                "reports.read"),
                                            PolicyEffect.Allow,
                                            "RuntimeIntegrationAllowed")
                                    ])]),
                        new ExecutionGraphAuthorisationAuditSink(
                            serviceProvider.GetRequiredService<IExecutionGraph>(),
                            serviceProvider.GetRequiredService<IAuditEventStore>())));
            });
        }
    }

    private sealed class TestRuntimeOperationAuthorizer : IRuntimeOperationAuthorizer
    {
        public ValueTask<string> GetRequiredActorIdAsync(
            Guid tenantId,
            Guid executionId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(RuntimeTestServices.Scope.ActorId);
        }

        public ValueTask<TResult> ExecuteAsync<TResult>(
            Guid tenantId,
            Guid executionId,
            RuntimeEntityKind entityKind,
            Guid entityId,
            bool write,
            Func<CancellationToken, ValueTask<TResult>> operation,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return operation(cancellationToken);
        }
    }

    private static class RuntimeTestServices
    {
        public static IExecutionGraph Graph { get; set; } = null!;
        public static IAuditEventStore AuditStore { get; set; } = null!;
        public static ExecutionScope Scope { get; set; } = null!;
    }

    private sealed class TestExecutionScopeAccessor : ICurrentExecutionScopeAccessor
    {
        public ValueTask<ExecutionScope?> GetCurrentScopeAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<ExecutionScope?>(RuntimeTestServices.Scope);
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
}
