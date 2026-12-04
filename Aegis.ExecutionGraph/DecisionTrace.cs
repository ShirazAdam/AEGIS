namespace Aegis.ExecutionGraph;

public sealed class DecisionTrace
{
    public ExecutionNode Decision { get; }
    public IReadOnlyList<ExecutionNode> SupportingItems { get; }
    public IReadOnlyList<ExecutionNode> ContradictingItems { get; }
    public IReadOnlyList<ExecutionNode> PolicyDecisions { get; }
    public IReadOnlyList<ExecutionNode> Validations { get; }
    public IReadOnlyList<ExecutionNode> ProvenanceNodes { get; }
    public IReadOnlyList<ExecutionRelationship> Relationships { get; }
    public DateTimeOffset CapturedAt { get; }

    internal DecisionTrace(
        ExecutionNode decision,
        IEnumerable<ExecutionNode> supportingItems,
        IEnumerable<ExecutionNode> contradictingItems,
        IEnumerable<ExecutionNode> policyDecisions,
        IEnumerable<ExecutionNode> validations,
        IEnumerable<ExecutionNode> provenanceNodes,
        IEnumerable<ExecutionRelationship> relationships,
        DateTimeOffset capturedAt)
    {
        Decision = decision;
        SupportingItems = Array.AsReadOnly(supportingItems.ToArray());
        ContradictingItems = Array.AsReadOnly(contradictingItems.ToArray());
        PolicyDecisions = Array.AsReadOnly(policyDecisions.ToArray());
        Validations = Array.AsReadOnly(validations.ToArray());
        ProvenanceNodes = Array.AsReadOnly(provenanceNodes.ToArray());
        Relationships = Array.AsReadOnly(relationships.ToArray());
        CapturedAt = capturedAt;
    }
}
