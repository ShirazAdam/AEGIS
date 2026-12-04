namespace Aegis.ExecutionGraph;

public enum ExecutionRelationshipType
{
    DependsOn = 0,
    AssignedTo = 1,
    GeneratedBy = 2,
    ValidatedBy = 3,
    DerivedFrom = 4,
    Supports = 5,
    Contradicts = 6,
    Invoked = 7,
    RetrievedFrom = 8,
    GovernedBy = 9
}

public enum ExecutionGraphDirection
{
    Outgoing,
    Incoming,
    Both
}

public sealed record ExecutionRelationship
{
    public Guid TenantId { get; }
    public Guid Id { get; }
    public Guid SourceId { get; }
    public Guid TargetId { get; }
    public ExecutionRelationshipType Type { get; }
    public DateTimeOffset CreatedAt { get; }
    public IReadOnlyDictionary<string, string> Attributes { get; }

    public ExecutionRelationship(
        Guid tenantId,
        Guid id,
        Guid sourceId,
        Guid targetId,
        ExecutionRelationshipType type,
        DateTimeOffset createdAt,
        IReadOnlyDictionary<string, string>? attributes = null)
    {
        ExecutionGraphValidator.ValidateTenantId(tenantId);

        if (id == Guid.Empty)
        {
            throw new ArgumentException("A relationship must have a non-empty identifier.", nameof(id));
        }

        if (sourceId == Guid.Empty)
        {
            throw new ArgumentException("A relationship must have a source node.", nameof(sourceId));
        }

        if (targetId == Guid.Empty)
        {
            throw new ArgumentException("A relationship must have a target node.", nameof(targetId));
        }

        if (sourceId == targetId)
        {
            throw new ArgumentException("A relationship cannot connect a node to itself.", nameof(targetId));
        }

        if (!Enum.IsDefined(type))
        {
            throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown relationship type.");
        }

        TenantId = tenantId;
        Id = id;
        SourceId = sourceId;
        TargetId = targetId;
        Type = type;
        CreatedAt = createdAt;
        Attributes = ExecutionMetadata.Snapshot(attributes);
    }

    public static ExecutionRelationship Create(
        Guid tenantId,
        Guid sourceId,
        Guid targetId,
        ExecutionRelationshipType type,
        IReadOnlyDictionary<string, string>? attributes = null) =>
        new(tenantId, Guid.NewGuid(), sourceId, targetId, type, DateTimeOffset.UtcNow, attributes);
}

public static class ExecutionGraphValidator
{
    public static void ValidateRelationship(
        ExecutionNode source,
        ExecutionNode target,
        ExecutionRelationship relationship)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(relationship);

        if (relationship.SourceId != source.Id || relationship.TargetId != target.Id)
        {
            throw new ArgumentException("Relationship endpoints must match the supplied nodes.", nameof(relationship));
        }

        if (relationship.TenantId != source.TenantId || relationship.TenantId != target.TenantId)
        {
            throw new ArgumentException("A relationship and both endpoint nodes must belong to the same tenant.", nameof(relationship));
        }

        var isValid = relationship.Type switch
        {
            ExecutionRelationshipType.DependsOn =>
                source.Type is ExecutionNodeType.Goal or ExecutionNodeType.Task &&
                target.Type is ExecutionNodeType.Goal or ExecutionNodeType.Task,
            ExecutionRelationshipType.AssignedTo =>
                source.Type is ExecutionNodeType.Goal or ExecutionNodeType.Task &&
                target.Type is ExecutionNodeType.Agent,
            ExecutionRelationshipType.GeneratedBy =>
                source.Type is ExecutionNodeType.Fact or ExecutionNodeType.Evidence or
                    ExecutionNodeType.Decision or ExecutionNodeType.Validation or
                    ExecutionNodeType.ToolInvocation or ExecutionNodeType.DataAsset or
                    ExecutionNodeType.PolicyDecision or ExecutionNodeType.Artifact &&
                target.Type is ExecutionNodeType.Goal or ExecutionNodeType.Task or
                    ExecutionNodeType.Agent or ExecutionNodeType.Model or
                    ExecutionNodeType.Provider or ExecutionNodeType.ToolInvocation,
            ExecutionRelationshipType.ValidatedBy =>
                source.Type is ExecutionNodeType.Goal or ExecutionNodeType.Task or
                    ExecutionNodeType.Fact or ExecutionNodeType.Evidence or
                    ExecutionNodeType.Decision or ExecutionNodeType.ToolInvocation or
                    ExecutionNodeType.DataAsset or ExecutionNodeType.Artifact &&
                target.Type is ExecutionNodeType.Validation,
            ExecutionRelationshipType.DerivedFrom =>
                source.Type is ExecutionNodeType.Fact or ExecutionNodeType.Evidence or
                    ExecutionNodeType.Decision or ExecutionNodeType.DataAsset or
                    ExecutionNodeType.Artifact &&
                target.Type is ExecutionNodeType.Fact or ExecutionNodeType.Source or
                    ExecutionNodeType.Evidence or ExecutionNodeType.DataAsset or
                    ExecutionNodeType.Artifact,
            ExecutionRelationshipType.Supports or ExecutionRelationshipType.Contradicts =>
                source.Type is ExecutionNodeType.Evidence or ExecutionNodeType.Fact or
                    ExecutionNodeType.Source or ExecutionNodeType.Validation or
                    ExecutionNodeType.PolicyDecision &&
                target.Type is ExecutionNodeType.Goal or ExecutionNodeType.Task or
                    ExecutionNodeType.Fact or ExecutionNodeType.Decision,
            ExecutionRelationshipType.Invoked =>
                source.Type is ExecutionNodeType.Agent or ExecutionNodeType.Task or
                    ExecutionNodeType.ToolInvocation &&
                target.Type is ExecutionNodeType.ToolInvocation or ExecutionNodeType.Model or
                    ExecutionNodeType.Provider,
            ExecutionRelationshipType.RetrievedFrom =>
                source.Type is ExecutionNodeType.Fact or ExecutionNodeType.Evidence or
                    ExecutionNodeType.Artifact or ExecutionNodeType.DataAsset &&
                target.Type is ExecutionNodeType.Source or ExecutionNodeType.DataAsset,
            ExecutionRelationshipType.GovernedBy =>
                source.Type is ExecutionNodeType.Goal or ExecutionNodeType.Task or
                    ExecutionNodeType.Agent or ExecutionNodeType.Decision or
                    ExecutionNodeType.ToolInvocation or ExecutionNodeType.DataAsset or
                    ExecutionNodeType.Artifact &&
                target.Type is ExecutionNodeType.PolicyDecision,
            _ => false
        };

        if (!isValid)
        {
            throw new ArgumentException(
                $"Relationship type '{relationship.Type}' is not valid from '{source.Type}' to '{target.Type}'.",
                nameof(relationship));
        }
    }

    public static void ValidateTenantId(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("A tenant identifier must not be empty.", nameof(tenantId));
        }
    }
}
