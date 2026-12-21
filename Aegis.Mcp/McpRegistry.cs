using System.Security.Cryptography;
using System.Text.Json;
using Aegis.Agents;
using Aegis.Audit;
using Aegis.ExecutionGraph;
using Aegis.Governance;

namespace Aegis.Mcp;

public sealed class McpRegistry : IMcpRegistry
{
    private const int MaximumArgumentsBytes = 1_048_576;
    private const int MaximumResultBytes = 4_194_304;
    private readonly object _gate = new();
    private readonly Dictionary<string, RegisteredServer> _servers = new(StringComparer.Ordinal);
    private readonly Dictionary<(string ServerId, string ToolId), RegisteredTool> _tools = [];
    private readonly ICurrentExecutionScopeAccessor _scopeAccessor;
    private readonly ICurrentAgentIdentityAccessor _agentIdentityAccessor;
    private readonly IAgentAuthorisation _agentAuthorisation;
    private readonly IMcpServerAuthorisation _serverAuthorisation;
    private readonly IToolAuthorisation _toolAuthorisation;
    private readonly IGovernedOperationExecutor _operationExecutor;
    private readonly IAuditEventStore _auditEventStore;
    private readonly IExecutionGraph? _executionGraph;

    public McpRegistry(
        IEnumerable<IMcpServer> servers,
        ICurrentExecutionScopeAccessor scopeAccessor,
        ICurrentAgentIdentityAccessor agentIdentityAccessor,
        IAgentAuthorisation agentAuthorisation,
        IMcpServerAuthorisation serverAuthorisation,
        IToolAuthorisation toolAuthorisation,
        IGovernedOperationExecutor operationExecutor,
        IAuditEventStore auditEventStore,
        IExecutionGraph? executionGraph = null)
    {
        ArgumentNullException.ThrowIfNull(servers);
        _executionGraph = executionGraph;
        _scopeAccessor = scopeAccessor ?? throw new ArgumentNullException(nameof(scopeAccessor));
        _agentIdentityAccessor = agentIdentityAccessor ?? throw new ArgumentNullException(nameof(agentIdentityAccessor));
        _agentAuthorisation = agentAuthorisation ?? throw new ArgumentNullException(nameof(agentAuthorisation));
        _serverAuthorisation = serverAuthorisation ?? throw new ArgumentNullException(nameof(serverAuthorisation));
        _toolAuthorisation = toolAuthorisation ?? throw new ArgumentNullException(nameof(toolAuthorisation));
        _operationExecutor = operationExecutor ?? throw new ArgumentNullException(nameof(operationExecutor));
        _auditEventStore = auditEventStore ?? throw new ArgumentNullException(nameof(auditEventStore));
        foreach (var server in servers)
        {
            Register(server);
        }
    }

    public void Register(IMcpServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        var descriptor = server.Descriptor
            ?? throw new ArgumentException("MCP servers must provide a descriptor.", nameof(server));
        var tools = server.DiscoverTools()
            ?? throw new ArgumentException("MCP server discovery cannot return null.", nameof(server));
        var registrations = tools.ToArray();
        if (registrations.Any(tool => tool is null))
        {
            throw new ArgumentException("MCP servers cannot register null tools.", nameof(server));
        }

        var toolRegistrations = new List<RegisteredTool>(registrations.Length);
        var capabilities = new HashSet<(string ServerId, string ToolId)>();
        foreach (var tool in registrations)
        {
            var capability = tool.Capability
                ?? throw new ArgumentException("MCP tools must declare a capability.", nameof(server));
            if (!StringComparer.Ordinal.Equals(capability.ServerId, descriptor.ServerId))
            {
                throw new ArgumentException(
                    "Every MCP tool must identify the server that registered it.",
                    nameof(server));
            }

            if (!capabilities.Add((capability.ServerId, capability.ToolId)))
            {
                throw new ArgumentException(
                    $"MCP tool '{capability.ToolId}' is registered more than once for server '{descriptor.ServerId}'.",
                    nameof(server));
            }

            toolRegistrations.Add(new RegisteredTool(capability, tool));
        }

        lock (_gate)
        {
            if (_servers.ContainsKey(descriptor.ServerId))
            {
                throw new InvalidOperationException($"MCP server '{descriptor.ServerId}' is already registered.");
            }

            if (toolRegistrations.Any(tool =>
                    _tools.ContainsKey((tool.Capability.ServerId, tool.Capability.ToolId))))
            {
                throw new InvalidOperationException("An MCP tool is already registered.");
            }

            _servers.Add(descriptor.ServerId, new RegisteredServer(descriptor, toolRegistrations.AsReadOnly()));
            foreach (var tool in toolRegistrations)
            {
                _tools.Add((tool.Capability.ServerId, tool.Capability.ToolId), tool);
            }
        }
    }

    public async ValueTask<IReadOnlyList<McpServerDescriptor>> DiscoverServersAsync(
        CancellationToken cancellationToken = default)
    {
        var (scope, agent) = await GetTrustedContextAsync(cancellationToken);
        var agentDecision = await _agentAuthorisation.AuthoriseAsync(
            scope,
            agent.AgentId,
            cancellationToken: cancellationToken);
        EnsureDecision(agentDecision, scope, GovernanceResourceKind.Agent, agent.AgentId, GovernanceActions.InvokeAgent);
        if (!agentDecision.IsAllowed)
        {
            throw new AuthorisationDeniedException(agentDecision);
        }

        RegisteredServer[] servers;
        lock (_gate)
        {
            servers = _servers.Values.OrderBy(server => server.Descriptor.ServerId, StringComparer.Ordinal).ToArray();
        }

        var discovered = new List<McpServerDescriptor>();
        foreach (var server in servers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var decision = await _serverAuthorisation.AuthoriseAsync(
                scope,
                server.Descriptor.ServerId,
                cancellationToken: cancellationToken);
            EnsureDecision(
                decision,
                scope,
                GovernanceResourceKind.McpServer,
                server.Descriptor.ServerId,
                GovernanceActions.UseMcpServer);
            if (decision.IsAllowed)
            {
                discovered.Add(server.Descriptor);
            }
        }

        return discovered.AsReadOnly();
    }

    public async ValueTask<IReadOnlyList<McpCapability>> DiscoverToolsAsync(
        string? serverId = null,
        CancellationToken cancellationToken = default)
    {
        if (serverId is not null)
        {
            McpValidation.Identifier(serverId, nameof(serverId), 64);
        }

        var (scope, agent) = await GetTrustedContextAsync(cancellationToken);
        var agentDecision = await _agentAuthorisation.AuthoriseAsync(
            scope,
            agent.AgentId,
            cancellationToken: cancellationToken);
        EnsureDecision(agentDecision, scope, GovernanceResourceKind.Agent, agent.AgentId, GovernanceActions.InvokeAgent);
        if (!agentDecision.IsAllowed)
        {
            throw new AuthorisationDeniedException(agentDecision);
        }

        RegisteredServer[] servers;
        lock (_gate)
        {
            servers = _servers.Values
                .Where(server => serverId is null || StringComparer.Ordinal.Equals(server.Descriptor.ServerId, serverId))
                .OrderBy(server => server.Descriptor.ServerId, StringComparer.Ordinal)
                .ToArray();
        }

        var discovered = new List<McpCapability>();
        foreach (var server in servers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var serverDecision = await _serverAuthorisation.AuthoriseAsync(
                scope,
                server.Descriptor.ServerId,
                cancellationToken: cancellationToken);
            EnsureDecision(
                serverDecision,
                scope,
                GovernanceResourceKind.McpServer,
                server.Descriptor.ServerId,
                GovernanceActions.UseMcpServer);
            if (!serverDecision.IsAllowed)
            {
                continue;
            }

            foreach (var tool in server.Tools)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var capability = tool.Capability;
                var resourceId = QualifiedToolId(capability.ServerId, capability.ToolId);
                var toolDecision = await _toolAuthorisation.AuthoriseAsync(
                    scope,
                    resourceId,
                    cancellationToken: cancellationToken);
                EnsureDecision(
                    toolDecision,
                    scope,
                    GovernanceResourceKind.Tool,
                    resourceId,
                    GovernanceActions.InvokeTool);
                if (toolDecision.IsAllowed)
                {
                    discovered.Add(capability);
                }
            }
        }

        return discovered.AsReadOnly();
    }

    public async ValueTask<JsonElement> InvokeToolAsync(
        string serverId,
        string toolId,
        JsonElement arguments,
        Guid? operationId = null,
        Guid? invokingNodeId = null,
        CancellationToken cancellationToken = default)
    {
        McpValidation.Identifier(serverId, nameof(serverId), 64);
        McpValidation.Identifier(toolId, nameof(toolId), 128);
        if (operationId == Guid.Empty)
        {
            throw new ArgumentException("MCP operation identifiers must not be empty.", nameof(operationId));
        }

        if (invokingNodeId == Guid.Empty)
        {
            throw new ArgumentException("Invoking execution node identifiers must not be empty.", nameof(invokingNodeId));
        }

        if (invokingNodeId is not null && _executionGraph is null)
        {
            throw new InvalidOperationException("Linking an MCP invocation to an execution node requires an execution graph.");
        }

        if (arguments.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("MCP tool arguments must be a JSON object.", nameof(arguments));
        }

        var serializedArguments = JsonSerializer.SerializeToUtf8Bytes(arguments);
        if (serializedArguments.Length > MaximumArgumentsBytes)
        {
            throw new ArgumentException("MCP tool arguments exceed the supported size.", nameof(arguments));
        }

        var requestHash = Sha256(serializedArguments);
        cancellationToken.ThrowIfCancellationRequested();
        var (scope, agent) = await GetTrustedContextAsync(cancellationToken);
        var selectedOperationId = operationId ?? Guid.NewGuid();
        var invocationNodeId = await RecordInvocationAsync(
            scope,
            agent,
            serverId,
            toolId,
            selectedOperationId,
            requestHash,
            invokingNodeId,
            cancellationToken);
        var invocationStarted = false;

        try
        {
            return await _operationExecutor.ExecuteAgentAsync(
                scope,
                agent.AgentId,
                agentToken => _operationExecutor.ExecuteMcpServerAsync(
                    scope,
                    serverId,
                    serverToken => _operationExecutor.ExecuteToolAsync(
                        scope,
                        QualifiedToolId(serverId, toolId),
                        async toolToken =>
                        {
                            var registeredTool = FindTool(serverId, toolId);
                            var context = new McpExecutionContext(
                                scope,
                                agent,
                                serverId,
                                toolId,
                                selectedOperationId);
                            return await InvokeAuditedToolAsync(
                                registeredTool.Tool,
                                context,
                                arguments.Clone(),
                                requestHash,
                                invocationNodeId,
                                () => invocationStarted = true,
                                toolToken);
                        },
                        executionNodeId: invocationNodeId,
                        cancellationToken: serverToken),
                    executionNodeId: invocationNodeId,
                    cancellationToken: agentToken),
                executionNodeId: invocationNodeId,
                cancellationToken: cancellationToken);
        }
        catch (McpToolInvocationException)
        {
            throw;
        }
        catch (Exception exception) when (invocationStarted)
        {
            throw new McpToolInvocationException(
                selectedOperationId,
                serverId,
                toolId,
                McpToolOutcome.Uncertain,
                "AuditIncomplete",
                "The MCP tool may have completed, but a required terminal audit could not be confirmed.",
                exception);
        }
    }

    private async ValueTask<JsonElement> InvokeAuditedToolAsync(
        IMcpTool tool,
        McpExecutionContext context,
        JsonElement arguments,
        string requestHash,
        Guid? invocationNodeId,
        Action markInvocationStarted,
        CancellationToken cancellationToken)
    {
        var startEvent = CreateAuditEvent(context, AuditEventPhase.Started, null, requestHash);
        await _auditEventStore.AppendAsync(startEvent, CancellationToken.None);
        var invocationStarted = false;
        var resultRecorded = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            invocationStarted = true;
            markInvocationStarted();
            var response = await tool.InvokeAsync(context, arguments, cancellationToken);
            var serializedResponse = JsonSerializer.SerializeToUtf8Bytes(response);
            if (serializedResponse.Length > MaximumResultBytes)
            {
                throw new InvalidOperationException("The MCP tool result exceeds the supported size.");
            }

            var responseHash = Sha256(serializedResponse);
            await RecordResultAsync(context, invocationNodeId, "Completed", requestHash, responseHash);
            resultRecorded = true;
            await _auditEventStore.AppendAsync(
                CreateAuditEvent(context, AuditEventPhase.Completed, "Completed", requestHash, responseHash),
                CancellationToken.None);
            return response.Clone();
        }
        catch (Exception exception)
        {
            // A tool may report its own definite or uncertain outcome; anything else after dispatch is uncertain.
            var toolFailure = exception is McpToolInvocationException failure &&
                              failure.OperationId == context.OperationId &&
                              StringComparer.Ordinal.Equals(failure.ServerId, context.ServerId) &&
                              StringComparer.Ordinal.Equals(failure.ToolId, context.ToolId)
                ? failure
                : null;
            var outcome = toolFailure is not null
                ? $"{toolFailure.Outcome}.{toolFailure.ErrorCode}"
                : invocationStarted ? "Uncertain" : "NotSubmitted";
            Exception? provenanceException = null;
            if (!resultRecorded)
            {
                try
                {
                    await RecordResultAsync(context, invocationNodeId, outcome, requestHash, null);
                }
                catch (Exception recordException)
                {
                    provenanceException = recordException;
                }
            }

            try
            {
                await _auditEventStore.AppendAsync(
                    CreateAuditEvent(context, AuditEventPhase.Failed, outcome, requestHash),
                    CancellationToken.None);
            }
            catch (Exception auditException)
            {
                if (exception is OperationCanceledException)
                {
                    throw new AggregateException(
                        "MCP invocation was cancelled and its terminal audit could not be persisted.",
                        exception,
                        auditException);
                }

                throw new McpToolInvocationException(
                    context.OperationId,
                    context.ServerId,
                    context.ToolId,
                    McpToolOutcome.Uncertain,
                    "AuditIncomplete",
                    "The MCP tool may have completed, and its terminal audit could not be persisted.",
                    new AggregateException(exception, auditException));
            }

            if (provenanceException is not null)
            {
                throw new McpToolInvocationException(
                    context.OperationId,
                    context.ServerId,
                    context.ToolId,
                    McpToolOutcome.Uncertain,
                    "ProvenanceIncomplete",
                    "The MCP invocation outcome could not be recorded in the execution graph; do not retry automatically.",
                    new AggregateException(exception, provenanceException));
            }

            if (exception is OperationCanceledException || toolFailure is not null)
            {
                throw;
            }

            throw new McpToolInvocationException(
                context.OperationId,
                context.ServerId,
                context.ToolId,
                McpToolOutcome.Uncertain,
                "ToolOutcomeUnknown",
                "The MCP tool may have produced an external effect; do not retry automatically.",
                exception);
        }
    }

    /// <summary>
    /// Records the invocation as a tenant-scoped ToolInvocation node before any authorisation, so that
    /// policy decisions link to it through GovernedBy edges. Only identifiers and a request digest are
    /// stored; arguments, prompts and credentials never enter the graph.
    /// </summary>
    private async ValueTask<Guid?> RecordInvocationAsync(
        ExecutionScope scope,
        AgentIdentity agent,
        string serverId,
        string toolId,
        Guid operationId,
        string requestHash,
        Guid? invokingNodeId,
        CancellationToken cancellationToken)
    {
        if (_executionGraph is null)
        {
            return null;
        }

        if (invokingNodeId is { } parentId)
        {
            var parent = await _executionGraph.GetNodeAsync(scope.TenantId, parentId, cancellationToken);
            if (parent is null ||
                parent.Type is not (ExecutionNodeType.Agent or ExecutionNodeType.Task or ExecutionNodeType.ToolInvocation) ||
                parent.Attributes.TryGetValue("executionId", out var parentExecution) &&
                !(Guid.TryParse(parentExecution, out var parentExecutionId) && parentExecutionId == scope.ExecutionId))
            {
                throw new InvalidOperationException(
                    "The invoking execution node must be an agent, task or tool invocation in the current tenant and execution.");
            }
        }

        var node = ExecutionNode.Create(
            scope.TenantId,
            ExecutionNodeType.ToolInvocation,
            "MCP tools.call",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["executionId"] = scope.ExecutionId.ToString("D"),
                ["operationId"] = operationId.ToString("D"),
                ["scopeId"] = scope.Id.ToString("D"),
                ["agentId"] = agent.AgentId,
                ["serverId"] = serverId,
                ["toolId"] = toolId,
                ["requestSha256"] = requestHash
            });
        await _executionGraph.AddNodeAsync(node, cancellationToken);
        if (invokingNodeId is { } invokingId)
        {
            await _executionGraph.AddRelationshipAsync(
                ExecutionRelationship.Create(scope.TenantId, invokingId, node.Id, ExecutionRelationshipType.Invoked),
                cancellationToken);
        }

        return node.Id;
    }

    /// <summary>
    /// Records the terminal outcome as an Evidence node generated by the invocation. Remote output is
    /// represented only by its digest and is always marked untrusted.
    /// </summary>
    private async ValueTask RecordResultAsync(
        McpExecutionContext context,
        Guid? invocationNodeId,
        string outcome,
        string requestHash,
        string? responseHash)
    {
        if (_executionGraph is null || invocationNodeId is not { } invocationId)
        {
            return;
        }

        var attributes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["executionId"] = context.ExecutionId.ToString("D"),
            ["operationId"] = context.OperationId.ToString("D"),
            ["serverId"] = context.ServerId,
            ["toolId"] = context.ToolId,
            ["outcome"] = outcome,
            ["requestSha256"] = requestHash,
            ["trust"] = "untrusted"
        };
        if (responseHash is not null)
        {
            attributes["responseSha256"] = responseHash;
        }

        var result = ExecutionNode.Create(context.TenantId, ExecutionNodeType.Evidence, "MCP tool result", attributes);
        await _executionGraph.AddNodeAsync(result, CancellationToken.None);
        await _executionGraph.AddRelationshipAsync(
            ExecutionRelationship.Create(context.TenantId, result.Id, invocationId, ExecutionRelationshipType.GeneratedBy),
            CancellationToken.None);
    }

    private async ValueTask<(ExecutionScope Scope, AgentIdentity Agent)> GetTrustedContextAsync(
        CancellationToken cancellationToken)
    {
        var scope = await _scopeAccessor.GetCurrentScopeAsync(cancellationToken);
        var agent = await _agentIdentityAccessor.GetCurrentAgentIdentityAsync(cancellationToken);
        if (scope is null ||
            !scope.IsAuthenticated ||
            agent is null ||
            scope.TenantId != agent.TenantId ||
            !StringComparer.Ordinal.Equals(scope.SubjectId, agent.SubjectId))
        {
            throw new InvalidOperationException(
                "A trusted, authenticated execution scope and matching agent identity are required for MCP access.");
        }

        return (scope, agent);
    }

    private RegisteredTool FindTool(string serverId, string toolId)
    {
        lock (_gate)
        {
            return _tools.TryGetValue((serverId, toolId), out var tool)
                ? tool
                : throw new KeyNotFoundException($"MCP tool '{toolId}' is not registered for server '{serverId}'.");
        }
    }

    private static void EnsureDecision(
        AuthorisationDecision decision,
        ExecutionScope scope,
        GovernanceResourceKind resourceKind,
        string resourceId,
        string action)
    {
        if (decision.Request.Scope.Id != scope.Id ||
            decision.Request.Resource.TenantId != scope.TenantId ||
            decision.Request.Resource.Kind != resourceKind ||
            !StringComparer.Ordinal.Equals(decision.Request.Resource.Id, resourceId) ||
            !StringComparer.Ordinal.Equals(decision.Request.Action, action))
        {
            throw new InvalidOperationException(
                "MCP authorisation returned a decision for a different scope or resource.");
        }
    }

    private static AuditEvent CreateAuditEvent(
        McpExecutionContext context,
        AuditEventPhase phase,
        string? outcome,
        string requestHash,
        string? responseHash = null) =>
        new McpEvent(
            context.ServerId,
            "tools.call",
            context.OperationId,
            phase,
            requestHash: requestHash,
            responseHash: responseHash,
            outcomeCode: outcome,
            agentId: context.AgentId,
            toolId: context.ToolId)
        .ToAuditEvent(context.TenantId, context.ExecutionId, context.AgentId);

    private static string Sha256(ReadOnlySpan<byte> value) => Convert.ToHexString(SHA256.HashData(value));

    private static string QualifiedToolId(string serverId, string toolId) =>
        $"{serverId}/{toolId}";

    private sealed record RegisteredTool(McpCapability Capability, IMcpTool Tool);

    private sealed record RegisteredServer(
        McpServerDescriptor Descriptor,
        IReadOnlyList<RegisteredTool> Tools);
}
