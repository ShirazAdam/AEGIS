using System.Text.Json;
using Aegis.Agents;
using Aegis.Audit;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Aegis.Mcp;

namespace Aegis.UnitTests;

public sealed class McpGovernanceTests
{
    [Fact]
    public async Task InvokeToolAsyncAuthorisesAgentServerAndExactToolAndAuditsWithoutContent()
    {
        var fixture = await CreateFixture();
        using var argumentsDocument = JsonDocument.Parse("""{"private":"argument-secret"}""");
        var operationId = Guid.NewGuid();

        var result = await fixture.Registry.InvokeToolAsync(
            "server-one",
            "echo",
            argumentsDocument.RootElement,
            operationId);

        Assert.Equal("tool-secret-output", result.GetProperty("value").GetString());
        Assert.Equal(1, fixture.Tool.InvocationCount);
        Assert.NotNull(fixture.Tool.LastContext);
        Assert.Equal(fixture.Scope.TenantId, fixture.Tool.LastContext.TenantId);
        Assert.Equal(fixture.Scope.SubjectId, fixture.Tool.LastContext.SubjectId);
        Assert.Equal("agent-one", fixture.Tool.LastContext.AgentId);
        Assert.Equal(operationId, fixture.Tool.LastContext.OperationId);

        var events = await fixture.AuditStore.GetExecutionEventsAsync(
            fixture.Scope.TenantId,
            fixture.Scope.ExecutionId);
        var mcpEvents = events.Where(IsMcpToolInvocationEvent).ToArray();
        Assert.Collection(
            mcpEvents,
            started =>
            {
                Assert.Equal(AuditEventPhase.Started, started.Phase);
                Assert.Equal("agent-one", started.Attributes["agentId"]);
                Assert.Equal("server-one", started.Attributes["serverId"]);
                Assert.Equal("echo", started.Attributes["toolId"]);
            },
            completed =>
            {
                Assert.Equal(AuditEventPhase.Completed, completed.Phase);
                Assert.Equal("Completed", completed.Attributes["outcomeCode"]);
            });
        Assert.DoesNotContain(
            events.SelectMany(auditEvent => auditEvent.Attributes.Values),
            value => value.Contains("argument-secret", StringComparison.Ordinal) ||
                     value.Contains("tool-secret-output", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiscoverToolsAsyncReturnsOnlyAuthorisedTools()
    {
        var fixture = await CreateFixture(allowTool: false);

        var tools = await fixture.Registry.DiscoverToolsAsync();

        Assert.Empty(tools);
        Assert.Equal(0, fixture.Tool.InvocationCount);
        Assert.Contains(
            await fixture.AuditStore.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId),
            auditEvent =>
                auditEvent.Kind == AuditEventKind.Governance &&
                auditEvent.Attributes.TryGetValue("allowed", out var allowed) &&
                allowed == "False");
    }

    [Fact]
    public async Task DiscoveryReturnsAuthorisedServerAndToolDescriptorsWithoutExposingHandlers()
    {
        var fixture = await CreateFixture();

        var servers = await fixture.Registry.DiscoverServersAsync();
        var tools = await fixture.Registry.DiscoverToolsAsync("server-one");

        Assert.Equal("server-one", Assert.Single(servers).ServerId);
        Assert.Equal("echo", Assert.Single(tools).ToolId);
        Assert.Equal(0, fixture.Tool.InvocationCount);
        Assert.DoesNotContain(
            await fixture.AuditStore.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId),
            auditEvent => IsMcpToolInvocationEvent(auditEvent));
    }

    [Fact]
    public async Task InvokeToolAsyncRejectsUnauthorisedAgentAndExactToolBeforeDispatch()
    {
        var agentDenied = await CreateFixture(allowAgent: false);
        using var argumentsDocument = JsonDocument.Parse("{}");

        await Assert.ThrowsAsync<AuthorisationDeniedException>(() =>
            agentDenied.Registry.InvokeToolAsync(
                "server-one",
                "echo",
                argumentsDocument.RootElement).AsTask());
        Assert.Equal(0, agentDenied.Tool.InvocationCount);
        Assert.DoesNotContain(
            await agentDenied.AuditStore.GetExecutionEventsAsync(
                agentDenied.Scope.TenantId,
                agentDenied.Scope.ExecutionId),
            auditEvent => IsMcpToolInvocationEvent(auditEvent));

        var toolDenied = await CreateFixture(allowTool: false);
        await Assert.ThrowsAsync<AuthorisationDeniedException>(() =>
            toolDenied.Registry.InvokeToolAsync(
                "server-one",
                "echo",
                argumentsDocument.RootElement).AsTask());
        Assert.Equal(0, toolDenied.Tool.InvocationCount);
        Assert.DoesNotContain(
            await toolDenied.AuditStore.GetExecutionEventsAsync(
                toolDenied.Scope.TenantId,
                toolDenied.Scope.ExecutionId),
            auditEvent => IsMcpToolInvocationEvent(auditEvent));
    }

    [Fact]
    public async Task InvokeToolAsyncRejectsUnauthorisedServerBeforeDispatch()
    {
        var fixture = await CreateFixture(allowServer: false);
        using var argumentsDocument = JsonDocument.Parse("{}");

        await Assert.ThrowsAsync<AuthorisationDeniedException>(() =>
            fixture.Registry.InvokeToolAsync(
            "server-one",
            "echo",
            argumentsDocument.RootElement).AsTask());

        Assert.Equal(0, fixture.Tool.InvocationCount);
        Assert.DoesNotContain(
            await fixture.AuditStore.GetExecutionEventsAsync(
            fixture.Scope.TenantId,
            fixture.Scope.ExecutionId),
            IsMcpToolInvocationEvent);
    }

    [Fact]
    public async Task MissingStartAuditPreventsToolDispatch()
    {
        var innerAudit = new InMemoryAuditEventStore();
        var fixture = await CreateFixture(auditStore: new FailMcpStartAuditStore(innerAudit));
        using var argumentsDocument = JsonDocument.Parse("{}");

        await Assert.ThrowsAsync<IOException>(() =>
            fixture.Registry.InvokeToolAsync(
                "server-one",
                "echo",
                argumentsDocument.RootElement).AsTask());

        Assert.Equal(0, fixture.Tool.InvocationCount);
        Assert.DoesNotContain(
            await innerAudit.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId),
            auditEvent => auditEvent.Kind == AuditEventKind.Mcp);
    }

    [Fact]
    public async Task TerminalAuditFailureReportsUncertainEffectWithoutRetrying()
    {
        var innerAudit = new InMemoryAuditEventStore();
        var fixture = await CreateFixture(auditStore: new FailMcpCompletionAuditStore(innerAudit));
        using var argumentsDocument = JsonDocument.Parse("{}");

        var failure = await Assert.ThrowsAsync<McpToolInvocationException>(() =>
            fixture.Registry.InvokeToolAsync(
                "server-one",
                "echo",
                argumentsDocument.RootElement).AsTask());

        Assert.Equal(McpToolOutcome.Uncertain, failure.Outcome);
        Assert.Equal("ToolOutcomeUnknown", failure.ErrorCode);
        Assert.Equal(1, fixture.Tool.InvocationCount);
        Assert.Contains(
            await innerAudit.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId),
            auditEvent =>
                auditEvent.Kind == AuditEventKind.Mcp &&
                auditEvent.Phase == AuditEventPhase.Failed &&
                auditEvent.Attributes.TryGetValue("outcomeCode", out var outcome) &&
                outcome == "Uncertain");
    }

    [Fact]
    public async Task ToolFailureAfterDispatchIsRecordedAsUncertainWithoutAutomaticRetry()
    {
        var fixture = await CreateFixture();
        fixture.Tool.ThrowOnInvoke = true;
        using var argumentsDocument = JsonDocument.Parse("{}");

        var failure = await Assert.ThrowsAsync<McpToolInvocationException>(() =>
            fixture.Registry.InvokeToolAsync(
                "server-one",
                "echo",
                argumentsDocument.RootElement).AsTask());

        Assert.Equal(McpToolOutcome.Uncertain, failure.Outcome);
        Assert.Equal(1, fixture.Tool.InvocationCount);
        Assert.Contains(
            await fixture.AuditStore.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId),
            auditEvent =>
                auditEvent.Kind == AuditEventKind.Mcp &&
                auditEvent.Phase == AuditEventPhase.Failed &&
                auditEvent.Attributes.TryGetValue("outcomeCode", out var outcome) &&
                outcome == "Uncertain");
    }

    [Fact]
    public async Task InvokeToolAsyncRequiresAgentIdentityForTheCurrentTenantAndSubject()
    {
        var fixture = await CreateFixture(
            agentIdentity: new AgentIdentity(Guid.NewGuid(), "mcp-subject", "agent-one"));
        using var argumentsDocument = JsonDocument.Parse("{}");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Registry.InvokeToolAsync(
                "server-one",
                "echo",
                argumentsDocument.RootElement).AsTask());
        Assert.Equal(0, fixture.Tool.InvocationCount);
    }

    private static async Task<Fixture> CreateFixture(
        bool allowAgent = true,
        bool allowServer = true,
        bool allowTool = true,
        IAuditEventStore? auditStore = null,
        AgentIdentity? agentIdentity = null)
    {
        var tenantId = Guid.NewGuid();
        var subjectId = "mcp-subject";
        var registeredAgent = new AgentIdentity(tenantId, subjectId, "agent-one");
        var identity = new ExecutionIdentity(
            tenantId,
            subjectId,
            GovernanceActorKind.Human,
            "mcp-test-user");
        var permissions = new List<GovernancePermission>();
        var boundaries = new List<GovernanceResourceBoundary>();
        if (allowAgent)
        {
            permissions.Add(new GovernancePermission(GovernanceActions.InvokeAgent, GovernanceResourceKind.Agent, "agent-one"));
            boundaries.Add(new GovernanceResourceBoundary(GovernanceResourceKind.Agent, "agent-one"));
        }

        if (allowServer)
        {
            permissions.Add(new GovernancePermission(GovernanceActions.UseMcpServer, GovernanceResourceKind.McpServer, "server-one"));
            boundaries.Add(new GovernanceResourceBoundary(GovernanceResourceKind.McpServer, "server-one"));
        }

        if (allowTool)
        {
            permissions.Add(new GovernancePermission(GovernanceActions.InvokeTool, GovernanceResourceKind.Tool, "server-one/echo"));
            boundaries.Add(new GovernanceResourceBoundary(GovernanceResourceKind.Tool, "server-one/echo"));
        }

        var grant = new ExecutionScopeGrant(identity, permissions: permissions, resourceBoundaries: boundaries);
        var scope = await new ScopeManager(
            new FixedIdentityAccessor(identity),
            new FixedGrantResolver(grant)).ResolveAsync(tenantId, subjectId);
        var eventStore = auditStore ?? new InMemoryAuditEventStore();
        var rules = new[]
        {
            Rule("agent-one", GovernanceResourceKind.Agent, allowAgent),
            Rule("server-one", GovernanceResourceKind.McpServer, allowServer, GovernanceActions.UseMcpServer),
            Rule("server-one/echo", GovernanceResourceKind.Tool, allowTool, GovernanceActions.InvokeTool)
        };
        var authorisationService = new AuthorisationService(
            new StaticPolicyEngine([], [], [new GovernancePolicy("mcp-test-policy", rules)]),
            new ExecutionGraphAuthorisationAuditSink(new InMemoryExecutionGraph(), eventStore));
        var operationAuthorisation = new OperationAuthorisation(authorisationService);
        var operationExecutor = new GovernedOperationExecutor(authorisationService, eventStore);
        var tool = new TestMcpTool();
        var registry = new McpRegistry(
            [new TestMcpServer(tool)],
            new FixedScopeAccessor(scope),
            new FixedAgentIdentityAccessor(agentIdentity ?? registeredAgent),
            operationAuthorisation,
            operationAuthorisation,
            operationAuthorisation,
            operationExecutor,
            eventStore);
        return new Fixture(scope, eventStore, registry, tool);
    }

    private static GovernancePolicyRule Rule(
        string resourceId,
        GovernanceResourceKind resourceKind,
        bool allowed,
        string? action = null) =>
        new(
            $"rule-{resourceKind}-{resourceId.Replace('/', '-')}",
            new GovernancePermission(
                action ?? (resourceKind == GovernanceResourceKind.Agent
                    ? GovernanceActions.InvokeAgent
                    : GovernanceActions.InvokeTool),
                resourceKind,
                resourceId),
            allowed ? PolicyEffect.Allow : PolicyEffect.Deny,
            allowed ? "McpAllowed" : "McpDenied");

    private static bool IsMcpToolInvocationEvent(AuditEvent auditEvent) =>
        auditEvent.Kind == AuditEventKind.Mcp &&
        auditEvent.Name == "McpInteraction" &&
        auditEvent.Attributes.TryGetValue("method", out var method) &&
        method == "tools.call";

    private sealed record Fixture(
        ExecutionScope Scope,
        IAuditEventStore AuditStore,
        IMcpRegistry Registry,
        TestMcpTool Tool);

    private sealed class TestMcpServer(TestMcpTool tool) : IMcpServer
    {
        public McpServerDescriptor Descriptor { get; } =
            new("server-one", "Test MCP", "Untrusted test server description.");

        public IReadOnlyList<IMcpTool> DiscoverTools() => [tool];
    }

    private sealed class TestMcpTool : IMcpTool
    {
        public McpCapability Capability { get; } = new(
            "server-one",
            "echo",
            "Echo",
            "Untrusted test tool description.",
            """{"type":"object"}""");

        public int InvocationCount { get; private set; }
        public McpExecutionContext? LastContext { get; private set; }
        public bool ThrowOnInvoke { get; set; }

        public ValueTask<JsonElement> InvokeAsync(
            McpExecutionContext context,
            JsonElement arguments,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InvocationCount++;
            LastContext = context;
            if (ThrowOnInvoke)
            {
                return ValueTask.FromException<JsonElement>(
                    new IOException("The MCP tool response was lost after invocation."));
            }

            using var result = JsonDocument.Parse("""{"value":"tool-secret-output"}""");
            return ValueTask.FromResult(result.RootElement.Clone());
        }
    }

    private sealed class FixedScopeAccessor(ExecutionScope scope) : ICurrentExecutionScopeAccessor
    {
        public ValueTask<ExecutionScope?> GetCurrentScopeAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ExecutionScope?>(scope);
    }

    private sealed class FixedAgentIdentityAccessor(AgentIdentity identity) : ICurrentAgentIdentityAccessor
    {
        public ValueTask<AgentIdentity?> GetCurrentAgentIdentityAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<AgentIdentity?>(identity);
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

    private sealed class FailMcpStartAuditStore(IAuditEventStore inner) : IAuditEventStore
    {
        public ValueTask<AuditEvent> AppendAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default) =>
            auditEvent.Kind == AuditEventKind.Mcp && auditEvent.Phase == AuditEventPhase.Started
                ? ValueTask.FromException<AuditEvent>(new IOException("MCP start audit failed."))
                : inner.AppendAsync(auditEvent, cancellationToken);

        public ValueTask<IReadOnlyList<AuditEvent>> GetExecutionEventsAsync(
            Guid tenantId,
            Guid executionId,
            CancellationToken cancellationToken = default) =>
            inner.GetExecutionEventsAsync(tenantId, executionId, cancellationToken);
    }

    private sealed class FailMcpCompletionAuditStore(IAuditEventStore inner) : IAuditEventStore
    {
        private bool _failed;

        public ValueTask<AuditEvent> AppendAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            if (!_failed && auditEvent.Kind == AuditEventKind.Mcp && auditEvent.Phase == AuditEventPhase.Completed)
            {
                _failed = true;
                return ValueTask.FromException<AuditEvent>(new IOException("MCP completion audit failed."));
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
