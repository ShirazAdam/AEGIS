using Aegis.Audit;
using Aegis.Agents;
using Aegis.DataContext;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Aegis.Orleans;
using Aegis.Providers;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Hosting;
using Orleans.TestingHost;

namespace Aegis.IntegrationTests;

public sealed class OrleansRuntimeTests : IAsyncLifetime
{
    private readonly InMemoryExecutionGraph _graph = new();
    private readonly InMemoryAuditEventStore _auditStore = new();
    private readonly FaultInjectingAuditEventStore _grainAuditStore;
    private readonly TestCluster _cluster;
    private ExecutionScope _scope = null!;

    public OrleansRuntimeTests()
    {
        RuntimeTestServices.Graph = _graph;
        _grainAuditStore = new FaultInjectingAuditEventStore(_auditStore);
        RuntimeTestServices.AuditStore = _grainAuditStore;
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

        var agentId = "conversation-agent";
        var toolAgentId = "tool-agent";
        var modelId = "test-model";
        var identity = new ExecutionIdentity(
            tenantId,
            "integration-subject",
            GovernanceActorKind.Human,
            "runtime-integration-test");
        var grant = new ExecutionScopeGrant(
            identity,
            permissions:
            [
                new GovernancePermission(GovernanceActions.InvokeTool, GovernanceResourceKind.Tool, "reports.read"),
                new GovernancePermission(GovernanceActions.InvokeAgent, GovernanceResourceKind.Agent, agentId),
                new GovernancePermission(GovernanceActions.InvokeAgent, GovernanceResourceKind.Agent, toolAgentId),
                new GovernancePermission(GovernanceActions.SelectModel, GovernanceResourceKind.Model, modelId)
            ],
            resourceBoundaries:
            [
                new GovernanceResourceBoundary(GovernanceResourceKind.Tool, "reports.read"),
                new GovernanceResourceBoundary(GovernanceResourceKind.Agent, agentId),
                new GovernanceResourceBoundary(GovernanceResourceKind.Agent, toolAgentId),
                new GovernanceResourceBoundary(GovernanceResourceKind.Model, modelId)
            ]);
        var agentScope = await new ScopeManager(
            new FixedIdentityAccessor(identity),
            new FixedGrantResolver(grant)).ResolveAsync(identity.TenantId, identity.SubjectId);
        RuntimeTestServices.Scope = agentScope;

        var agentPolicies = new StaticPolicyEngine(
            [],
            [],
            [
                new GovernancePolicy(
                    "agent-framework-test",
                    [
                        new GovernancePolicyRule(
                            "allow-conversation-agent",
                            new GovernancePermission(GovernanceActions.InvokeAgent, GovernanceResourceKind.Agent, agentId),
                            PolicyEffect.Allow,
                            "AgentInvocationAllowed"),
                        new GovernancePolicyRule(
                            "allow-tool-test-agent",
                            new GovernancePermission(GovernanceActions.InvokeAgent, GovernanceResourceKind.Agent, toolAgentId),
                            PolicyEffect.Allow,
                            "AgentInvocationAllowed"),
                        new GovernancePolicyRule(
                            "allow-test-model",
                            new GovernancePermission(GovernanceActions.SelectModel, GovernanceResourceKind.Model, modelId),
                            PolicyEffect.Allow,
                            "ModelSelectionAllowed")
                    ])
            ]);
        var operationExecutor = new GovernedOperationExecutor(
            new AuthorisationService(
                agentPolicies,
                new ExecutionGraphAuthorisationAuditSink(_graph, _auditStore)),
            _auditStore);
        var agentFactory = new AgentFrameworkAgentFactory(
            new TestExecutionScopeAccessor(),
            operationExecutor,
            _auditStore,
            _cluster.GrainFactory);
        var responseClient = new TestChatClient(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "first answer")),
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "second answer")));
        var conversationAgent = agentFactory.CreateConversationAgent(
            responseClient,
            new AgentFrameworkAgentOptions(agentId, modelId, "Answer clearly."));
        var conversationIdForAgent = Guid.NewGuid();

        var firstResponse = await conversationAgent.InvokeAsync(new AgentInvocationRequest(
            tenantId,
            agentScope.ExecutionId,
            conversationIdForAgent,
            "first question"));
        var secondResponse = await conversationAgent.InvokeAsync(new AgentInvocationRequest(
            tenantId,
            agentScope.ExecutionId,
            conversationIdForAgent,
            "second question"));
        Assert.Equal("first answer", firstResponse.Output);
        Assert.Equal("second answer", secondResponse.Output);
        Assert.Equal(AegisAgentRole.Conversation, firstResponse.Role);

        var contextAssetId = Guid.NewGuid();
        var contextRequest = new DataContextRequest(
            new DataAccessScope(tenantId, agentScope.SubjectId),
            [contextAssetId]);
        var dataContextProvider = new TestDataContextProvider();
        var contextualClient = new TestChatClient(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "contextual answer")));
        var contextualFactory = new AgentFrameworkAgentFactory(
            new TestExecutionScopeAccessor(),
            operationExecutor,
            _auditStore,
            _cluster.GrainFactory,
            dataContextProvider);
        var contextualAgent = contextualFactory.CreateConversationAgent(
            contextualClient,
            new AgentFrameworkAgentOptions(agentId, modelId, "Use authorised context."));
        _ = await contextualAgent.InvokeAsync(new AgentInvocationRequest(
            tenantId,
            agentScope.ExecutionId,
            Guid.NewGuid(),
            "summarise the asset",
            contextRequest));
        Assert.NotNull(dataContextProvider.Request);
        Assert.Equal(agentScope.TenantId, dataContextProvider.Request.Scope.TenantId);
        Assert.Equal(agentScope.SubjectId, dataContextProvider.Request.Scope.SubjectId);
        Assert.Equal([contextAssetId], dataContextProvider.Request.AssetIds);

        var unavailableContextClient = new TestChatClient(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "must not run")));
        var unavailableContextAgent = agentFactory.CreateConversationAgent(
            unavailableContextClient,
            new AgentFrameworkAgentOptions(agentId, modelId, "Use authorised context."));
        await Assert.ThrowsAsync<InvalidOperationException>(() => unavailableContextAgent.InvokeAsync(
            new AgentInvocationRequest(
                tenantId,
                agentScope.ExecutionId,
                Guid.NewGuid(),
                "request unavailable context",
                contextRequest)).AsTask());
        Assert.Equal(0, unavailableContextClient.RequestCount);

        var storedConversation = _cluster.GrainFactory.GetGrain<IConversationGrain>(
            RuntimeGrainKey.Create(tenantId, conversationIdForAgent));
        var agentSession = await storedConversation.GetAgentSessionAsync(
            tenantId,
            agentScope.ExecutionId,
            agentId);
        Assert.NotNull(agentSession);
        Assert.Equal(2, agentSession.Version);
        await Assert.ThrowsAsync<InvalidOperationException>(() => storedConversation.SaveAgentSessionAsync(
            tenantId,
            agentScope.ExecutionId,
            agentId,
            1,
            "{\"stale\":true}",
            DateTimeOffset.UtcNow));
        Assert.Equal(2, (await storedConversation.GetAgentSessionAsync(
            tenantId,
            agentScope.ExecutionId,
            agentId))?.Version);
        const string recoveredSession = "{\"recovered\":true}";
        var recoveryTime = DateTimeOffset.UtcNow;
        _grainAuditStore.FailNextAgentSessionCompletion = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => storedConversation.SaveAgentSessionAsync(
            tenantId,
            agentScope.ExecutionId,
            agentId,
            2,
            recoveredSession,
            recoveryTime));
        Assert.Equal(3, (await storedConversation.GetAgentSessionAsync(
            tenantId,
            agentScope.ExecutionId,
            agentId))?.Version);
        await storedConversation.SaveAgentSessionAsync(
            tenantId,
            agentScope.ExecutionId,
            agentId,
            2,
            recoveredSession,
            recoveryTime.AddSeconds(1));
        var recoveredSessionEvents = await _auditStore.GetExecutionEventsAsync(
            tenantId,
            agentScope.ExecutionId);
        Assert.Single(
            recoveredSessionEvents,
            auditEvent =>
                auditEvent.Name == "AgentSessionPersistence" &&
                auditEvent.Phase == AuditEventPhase.Completed &&
                auditEvent.Attributes.TryGetValue("sessionVersion", out var version) &&
                version == "3");
        Assert.Equal(4, (await storedConversation.GetConversationAsync(
            tenantId,
            agentScope.ExecutionId)).Turns.Count);

        var noScopeClient = new TestChatClient(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "must not run")));
        var noScopeFactory = new AgentFrameworkAgentFactory(
            new MissingExecutionScopeAccessor(),
            operationExecutor,
            _auditStore,
            _cluster.GrainFactory);
        var noScopeAgent = noScopeFactory.CreatePlannerAgent(
            noScopeClient,
            new AgentFrameworkAgentOptions("no-scope-agent", modelId, "Do not run."));
        await Assert.ThrowsAsync<InvalidOperationException>(() => noScopeAgent.InvokeAsync(
            new AgentInvocationRequest(
                tenantId,
                agentScope.ExecutionId,
                Guid.NewGuid(),
                "should be rejected")).AsTask());
        Assert.Equal(0, noScopeClient.RequestCount);

        var toolInvoked = false;
        var deniedToolClient = new TestChatClient(
            new ChatResponse(new ChatMessage(
                ChatRole.Assistant,
                [new FunctionCallContent("call-1", "unapproved-tool", new Dictionary<string, object?>())])),
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "tool call rejected")));
        var toolAgent = agentFactory.CreateSmeAgent(
            deniedToolClient,
            new AgentFrameworkAgentOptions(toolAgentId, modelId, "Use only authorised tools."),
            [
                AIFunctionFactory.Create(
                    () =>
                    {
                        toolInvoked = true;
                        return "should not run";
                    },
                    name: "unapproved-tool")
            ]);
        _ = await toolAgent.InvokeAsync(
            new AgentInvocationRequest(
                tenantId,
                agentScope.ExecutionId,
                Guid.NewGuid(),
                "run the tool"));
        Assert.False(toolInvoked);

        var agentEvents = await _auditStore.GetExecutionEventsAsync(tenantId, agentScope.ExecutionId);
        var modelEventCount = agentEvents.Count(auditEvent =>
            auditEvent.Name == "ModelExecution" &&
            auditEvent.Phase is AuditEventPhase.Started or AuditEventPhase.Completed);
        Assert.Equal(
            2 * (responseClient.RequestCount + contextualClient.RequestCount + deniedToolClient.RequestCount),
            modelEventCount);
        Assert.Contains(agentEvents, auditEvent =>
            auditEvent.Kind == AuditEventKind.Governance &&
            auditEvent.Attributes.TryGetValue("action", out var action) &&
            action == GovernanceActions.InvokeTool &&
            auditEvent.Attributes.TryGetValue("resourceId", out var resource) &&
            resource == "unapproved-tool" &&
            auditEvent.Attributes.TryGetValue("allowed", out var allowed) &&
            allowed == "False");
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

    private sealed class TestChatClient(params ChatResponse[] responses) : IChatClient
    {
        private readonly Queue<ChatResponse> _responses = new(responses);
        public int RequestCount { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequestCount++;
            return Task.FromResult(_responses.Dequeue());
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.CompletedTask;
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose()
        {
        }
    }

    private sealed class TestDataContextProvider : IDataContextProvider
    {
        public DataContextRequest? Request { get; private set; }

        public ValueTask<DataContextDocument> CreateContextAsync(
            DataContextRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Request = request;
            return ValueTask.FromResult(new DataContextDocument(
                [],
                request.AssetIds.Count,
                0,
                [],
                DateTimeOffset.UtcNow,
                isComplete: false));
        }
    }

    private sealed class FaultInjectingAuditEventStore(IAuditEventStore inner) : IAuditEventStore
    {
        public bool FailNextAgentSessionCompletion { get; set; }

        public ValueTask<AuditEvent> AppendAsync(
            AuditEvent auditEvent,
            CancellationToken cancellationToken = default)
        {
            if (FailNextAgentSessionCompletion &&
                auditEvent.Name == "AgentSessionPersistence" &&
                auditEvent.Phase == AuditEventPhase.Completed)
            {
                FailNextAgentSessionCompletion = false;
                throw new InvalidOperationException("Injected terminal audit failure.");
            }

            return inner.AppendAsync(auditEvent, cancellationToken);
        }

        public ValueTask<IReadOnlyList<AuditEvent>> GetExecutionEventsAsync(
            Guid tenantId,
            Guid executionId,
            CancellationToken cancellationToken = default) =>
            inner.GetExecutionEventsAsync(tenantId, executionId, cancellationToken);
    }
}
