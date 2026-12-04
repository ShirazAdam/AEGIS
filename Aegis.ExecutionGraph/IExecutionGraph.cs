namespace Aegis.ExecutionGraph;

/// <summary>
/// Append-only graph contract. Every read is tenant-scoped; implementations must preserve
/// node identity, endpoint validation, and atomic relationship insertion.
/// </summary>
public interface IExecutionGraph
{
    /// <summary>
    /// Stores an immutable node. Duplicate node identifiers must be rejected, never overwritten.
    /// </summary>
    Task AddNodeAsync(ExecutionNode node, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically verifies endpoint existence and relationship semantics before appending the edge.
    /// Duplicate relationship identifiers and dependency cycles must be rejected.
    /// </summary>
    Task AddRelationshipAsync(
        ExecutionRelationship relationship,
        CancellationToken cancellationToken = default);

    Task<ExecutionNode?> GetNodeAsync(
        Guid tenantId,
        Guid nodeId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns an immutable read view, optionally filtered by node type.
    /// </summary>
    Task<IReadOnlyList<ExecutionNode>> GetNodesAsync(
        Guid tenantId,
        ExecutionNodeType? nodeType = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns edges incident to an existing node in the requested direction.
    /// </summary>
    Task<IReadOnlyList<ExecutionRelationship>> GetRelationshipsAsync(
        Guid tenantId,
        Guid nodeId,
        ExecutionGraphDirection direction = ExecutionGraphDirection.Outgoing,
        ExecutionRelationshipType? relationshipType = null,
        CancellationToken cancellationToken = default);
}
