using System.Security.Cryptography;
using System.Text;
using Aegis.Audit;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Aegis.Orchestration;

namespace Aegis.Tools;

public sealed record GoalTextMetrics(int WordCount, int CharacterCount);

public sealed class GoalTextMetricsTool
{
    public const string ToolId = "goal.metrics";
    private readonly IGovernedOperationExecutor _operationExecutor;
    private readonly IAuditEventStore _auditStore;
    private readonly IExecutionGraph _graph;

    public GoalTextMetricsTool(
        IGovernedOperationExecutor operationExecutor,
        IAuditEventStore auditStore,
        IExecutionGraph graph)
    {
        _operationExecutor = operationExecutor ?? throw new ArgumentNullException(nameof(operationExecutor));
        _auditStore = auditStore ?? throw new ArgumentNullException(nameof(auditStore));
        _graph = graph ?? throw new ArgumentNullException(nameof(graph));
    }

    public async ValueTask<GoalTextMetrics> ExecuteAsync(
        ExecutionScope scope,
        Guid goalId,
        Guid goalOperationId,
        string agentId,
        Guid operationId,
        string goalText,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (goalId == Guid.Empty || goalOperationId == Guid.Empty || operationId == Guid.Empty ||
            string.IsNullOrWhiteSpace(agentId) ||
            string.IsNullOrWhiteSpace(goalText) || goalText.Length > 16_384)
        {
            throw new ArgumentException("Goal metric tool input is invalid.");
        }

        var inputHash = Hash(goalText);
        var resource = new GovernanceResource(scope.TenantId, GovernanceResourceKind.Tool, ToolId);
        return await _operationExecutor.ExecuteCapabilityAsync(
            scope,
            Capability.InvokeTool,
            resource,
            async token =>
            {
                var started = new ToolEvent(ToolId, operationId, AuditEventPhase.Started, inputHash)
                    .ToAuditEvent(scope.TenantId, scope.ExecutionId, agentId);
                await _auditStore.AppendAsync(started, token);

                var metrics = new GoalTextMetrics(
                    goalText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length,
                    goalText.Length);
                var outputHash = Hash($"{metrics.WordCount}:{metrics.CharacterCount}");
                var agentNodeId = GoalSubmissionService.StableId(scope.TenantId, goalOperationId, "goal-agent");
                var invocationNodeId = GoalSubmissionService.StableId(scope.TenantId, operationId, ToolId);
                await EnsureNodeAsync(
                    new ExecutionNode(
                        scope.TenantId,
                        agentNodeId,
                        ExecutionNodeType.Agent,
                        agentId,
                        DateTimeOffset.UtcNow,
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["agentId"] = agentId,
                            ["role"] = "GoalWorker"
                        }),
                    token);
                await EnsureNodeAsync(
                    new ExecutionNode(
                        scope.TenantId,
                        invocationNodeId,
                        ExecutionNodeType.ToolInvocation,
                        ToolId,
                        DateTimeOffset.UtcNow,
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["toolId"] = ToolId,
                            ["operationId"] = operationId.ToString("D"),
                            ["inputSha256"] = inputHash,
                            ["outputSha256"] = outputHash
                        }),
                    token);
                await EnsureRelationshipAsync(
                    new ExecutionRelationship(
                        scope.TenantId,
                        GoalSubmissionService.StableId(scope.TenantId, operationId, "agent-invoked-goal-tool"),
                        agentNodeId,
                        invocationNodeId,
                        ExecutionRelationshipType.Invoked,
                        DateTimeOffset.UtcNow),
                    token);
                await EnsureRelationshipAsync(
                    new ExecutionRelationship(
                        scope.TenantId,
                        GoalSubmissionService.StableId(scope.TenantId, operationId, "goal-tool-generated-by-agent"),
                        invocationNodeId,
                        agentNodeId,
                        ExecutionRelationshipType.GeneratedBy,
                        DateTimeOffset.UtcNow),
                    token);

                var completed = new ToolEvent(
                    ToolId,
                    operationId,
                    AuditEventPhase.Completed,
                    inputHash,
                    outputHash,
                    "Completed").ToAuditEvent(scope.TenantId, scope.ExecutionId, agentId);
                await _auditStore.AppendAsync(completed, CancellationToken.None);
                return metrics;
            },
            executionNodeId: goalId,
            cancellationToken: cancellationToken);
    }

    private async Task EnsureNodeAsync(ExecutionNode node, CancellationToken cancellationToken)
    {
        var existing = await _graph.GetNodeAsync(node.TenantId, node.Id, cancellationToken);
        if (existing is null)
        {
            await _graph.AddNodeAsync(node, cancellationToken);
            return;
        }

        if (existing.Type != node.Type ||
            !StringComparer.Ordinal.Equals(existing.Name, node.Name) ||
            existing.Attributes.Count != node.Attributes.Count ||
            existing.Attributes.Any(attribute =>
                !node.Attributes.TryGetValue(attribute.Key, out var value) ||
                !StringComparer.Ordinal.Equals(value, attribute.Value)))
        {
            throw new InvalidOperationException("The graph contains a conflicting goal tool record.");
        }
    }

    private async Task EnsureRelationshipAsync(
        ExecutionRelationship relationship,
        CancellationToken cancellationToken)
    {
        var existing = await _graph.GetRelationshipsAsync(
            relationship.TenantId,
            relationship.SourceId,
            ExecutionGraphDirection.Outgoing,
            cancellationToken: cancellationToken);
        var match = existing.FirstOrDefault(edge => edge.Id == relationship.Id);
        if (match is not null)
        {
            if (match.SourceId != relationship.SourceId ||
                match.TargetId != relationship.TargetId ||
                match.Type != relationship.Type)
            {
                throw new InvalidOperationException("The graph contains a conflicting goal tool relationship.");
            }

            return;
        }

        await _graph.AddRelationshipAsync(relationship, cancellationToken);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
