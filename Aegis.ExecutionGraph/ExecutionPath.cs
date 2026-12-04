namespace Aegis.ExecutionGraph;

public sealed class ExecutionPath
{
    public Guid TenantId { get; }
    public IReadOnlyList<ExecutionNode> Nodes { get; }
    public IReadOnlyList<ExecutionRelationship> Relationships { get; }
    public int HopCount => Relationships.Count;
    public Guid StartNodeId => Nodes[0].Id;
    public Guid EndNodeId => Nodes[^1].Id;

    public ExecutionPath(
        IEnumerable<ExecutionNode> nodes,
        IEnumerable<ExecutionRelationship> relationships)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(relationships);

        var nodeSnapshot = nodes.ToArray();
        var relationshipSnapshot = relationships.ToArray();

        if (nodeSnapshot.Length == 0 || relationshipSnapshot.Length != nodeSnapshot.Length - 1)
        {
            throw new ArgumentException("A path must contain one more node than relationship.");
        }

        if (nodeSnapshot.Any(node => node is null) || relationshipSnapshot.Any(edge => edge is null))
        {
            throw new ArgumentException("A path cannot contain null graph elements.");
        }

        if (nodeSnapshot.Select(node => node.Id).Distinct().Count() != nodeSnapshot.Length)
        {
            throw new ArgumentException("A path must not revisit a node.");
        }

        var tenantId = nodeSnapshot[0].TenantId;
        if (nodeSnapshot.Any(node => node.TenantId != tenantId) ||
            relationshipSnapshot.Any(edge => edge.TenantId != tenantId))
        {
            throw new ArgumentException("All elements in a path must belong to the same tenant.");
        }

        for (var index = 0; index < relationshipSnapshot.Length; index++)
        {
            var relationship = relationshipSnapshot[index];
            if (relationship.SourceId != nodeSnapshot[index].Id ||
                relationship.TargetId != nodeSnapshot[index + 1].Id)
            {
                throw new ArgumentException("Path relationships must connect consecutive nodes in the directed order.");
            }
        }

        TenantId = tenantId;
        Nodes = Array.AsReadOnly(nodeSnapshot);
        Relationships = Array.AsReadOnly(relationshipSnapshot);
    }
}
