using Aegis.ExecutionGraph;
using Aegis.Audit;

namespace Aegis.Governance;

public sealed class ExecutionGraphAuthorisationAuditSink : IAuthorisationAuditSink
{
    private readonly IExecutionGraph _executionGraph;
    private readonly IAuditEventStore _auditEventStore;

    public ExecutionGraphAuthorisationAuditSink(
        IExecutionGraph executionGraph,
        IAuditEventStore auditEventStore)
    {
        _executionGraph = executionGraph ?? throw new ArgumentNullException(nameof(executionGraph));
        _auditEventStore = auditEventStore ?? throw new ArgumentNullException(nameof(auditEventStore));
    }

    public async ValueTask WriteAsync(
        AuthorisationDecision decision,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(decision);
        cancellationToken.ThrowIfCancellationRequested();

        var request = decision.Request;
        var governanceEvent = new GovernanceEvent(
            decision.Id,
            request.Scope.Id,
            request.Scope.SubjectId,
            request.Action,
            request.Resource.Kind.ToString(),
            request.Resource.Id,
            decision.IsAllowed,
            decision.ReasonCode,
            decision.PolicyId).ToAuditEvent(
                request.Scope.TenantId,
                request.Scope.ExecutionId,
                request.Scope.ActorId,
                decision.EvaluatedAt);
        await _auditEventStore.AppendAsync(governanceEvent, cancellationToken);

        var attributes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["authorisationDecisionId"] = decision.Id.ToString("D"),
            ["scopeId"] = request.Scope.Id.ToString("D"),
            ["subjectId"] = request.Scope.SubjectId,
            ["actorKind"] = request.Scope.ActorKind.ToString(),
            ["actorId"] = request.Scope.ActorId,
            ["action"] = request.Action,
            ["resourceKind"] = request.Resource.Kind.ToString(),
            ["resourceId"] = request.Resource.Id,
            ["allowed"] = decision.IsAllowed.ToString(),
            ["reasonCode"] = decision.ReasonCode,
            ["maximumDataClassification"] = decision.MaximumDataClassification.ToString(),
            ["evaluatedAt"] = decision.EvaluatedAt.ToString("O")
        };
        if (decision.PolicyId is not null)
        {
            attributes["policyId"] = decision.PolicyId;
        }

        if (request.ExecutionNodeId is { } executionNodeId)
        {
            attributes["executionNodeId"] = executionNodeId.ToString("D");
        }

        var policyNode = ExecutionNode.Create(
            request.Scope.TenantId,
            ExecutionNodeType.PolicyDecision,
            $"Authorisation {request.Action}",
            attributes);
        await _executionGraph.AddNodeAsync(policyNode, cancellationToken);

        if (request.ExecutionNodeId is not { } targetId)
        {
            return;
        }

        var operationNode = await _executionGraph.GetNodeAsync(
            request.Scope.TenantId,
            targetId,
            cancellationToken);
        if (operationNode is null)
        {
            throw new KeyNotFoundException("The authorisation execution node does not exist in this tenant.");
        }

        if (CanBeGoverned(operationNode.Type))
        {
            await _executionGraph.AddRelationshipAsync(
                ExecutionRelationship.Create(
                    request.Scope.TenantId,
                    operationNode.Id,
                    policyNode.Id,
                    ExecutionRelationshipType.GovernedBy),
                cancellationToken);
        }
    }

    private static bool CanBeGoverned(ExecutionNodeType type) =>
        type is ExecutionNodeType.Goal or
            ExecutionNodeType.Task or
            ExecutionNodeType.Agent or
            ExecutionNodeType.Decision or
            ExecutionNodeType.ToolInvocation or
            ExecutionNodeType.DataAsset or
            ExecutionNodeType.Artifact;
}
