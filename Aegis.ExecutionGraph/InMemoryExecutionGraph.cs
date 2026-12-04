namespace Aegis.ExecutionGraph;

/// <summary>
/// Process-local reference implementation. Data is volatile and is lost when the
/// process exits; this type does not provide durable system-of-record storage.
/// </summary>
public sealed class InMemoryExecutionGraph : IExecutionGraph
{
    private readonly object _gate = new();
    private readonly Dictionary<(Guid TenantId, Guid Id), ExecutionNode> _nodes = [];
    private readonly Dictionary<(Guid TenantId, Guid Id), ExecutionRelationship> _relationships = [];

    public Task AddNodeAsync(ExecutionNode node, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        ExecutionGraphValidator.ValidateTenantId(node.TenantId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_nodes.TryAdd((node.TenantId, node.Id), node))
            {
                throw new InvalidOperationException($"A node with identifier '{node.Id}' already exists.");
            }
        }

        return Task.CompletedTask;
    }

    public Task AddRelationshipAsync(
        ExecutionRelationship relationship,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relationship);
        ExecutionGraphValidator.ValidateTenantId(relationship.TenantId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_relationships.ContainsKey((relationship.TenantId, relationship.Id)))
            {
                throw new InvalidOperationException(
                    $"A relationship with identifier '{relationship.Id}' already exists.");
            }

            if (!_nodes.TryGetValue((relationship.TenantId, relationship.SourceId), out var source))
            {
                throw new KeyNotFoundException($"Source node '{relationship.SourceId}' does not exist.");
            }

            if (!_nodes.TryGetValue((relationship.TenantId, relationship.TargetId), out var target))
            {
                throw new KeyNotFoundException($"Target node '{relationship.TargetId}' does not exist.");
            }

            ExecutionGraphValidator.ValidateRelationship(source, target, relationship);

            if (relationship.Type == ExecutionRelationshipType.DependsOn &&
                HasDependencyPath(relationship.TenantId, relationship.TargetId, relationship.SourceId))
            {
                throw new InvalidOperationException("A DependsOn relationship cannot create a dependency cycle.");
            }

            _relationships.Add((relationship.TenantId, relationship.Id), relationship);
        }

        return Task.CompletedTask;
    }

    public Task<ExecutionNode?> GetNodeAsync(
        Guid tenantId,
        Guid nodeId,
        CancellationToken cancellationToken = default)
    {
        ExecutionGraphValidator.ValidateTenantId(tenantId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            _nodes.TryGetValue((tenantId, nodeId), out var node);
            return Task.FromResult(node);
        }
    }

    public Task<IReadOnlyList<ExecutionNode>> GetNodesAsync(
        Guid tenantId,
        ExecutionNodeType? nodeType = null,
        CancellationToken cancellationToken = default)
    {
        ExecutionGraphValidator.ValidateTenantId(tenantId);
        if (nodeType is not null && !Enum.IsDefined(nodeType.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(nodeType), nodeType, "Unknown node type.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            IReadOnlyList<ExecutionNode> result = Array.AsReadOnly(_nodes.Values
                .Where(node => nodeType is null || node.Type == nodeType)
                .Where(node => node.TenantId == tenantId)
                .OrderBy(node => node.Id)
                .ToArray());
            return Task.FromResult(result);
        }
    }

    public Task<IReadOnlyList<ExecutionRelationship>> GetRelationshipsAsync(
        Guid tenantId,
        Guid nodeId,
        ExecutionGraphDirection direction = ExecutionGraphDirection.Outgoing,
        ExecutionRelationshipType? relationshipType = null,
        CancellationToken cancellationToken = default)
    {
        ExecutionGraphValidator.ValidateTenantId(tenantId);
        if (!Enum.IsDefined(direction))
        {
            throw new ArgumentOutOfRangeException(nameof(direction), direction, "Unknown traversal direction.");
        }

        if (relationshipType is not null && !Enum.IsDefined(relationshipType.Value))
        {
            throw new ArgumentOutOfRangeException(
                nameof(relationshipType),
                relationshipType,
                "Unknown relationship type.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_nodes.ContainsKey((tenantId, nodeId)))
            {
                throw new KeyNotFoundException($"Node '{nodeId}' does not exist.");
            }

            IEnumerable<ExecutionRelationship> query = _relationships.Values;
            query = direction switch
            {
                ExecutionGraphDirection.Outgoing => query.Where(edge =>
                    edge.TenantId == tenantId && edge.SourceId == nodeId),
                ExecutionGraphDirection.Incoming => query.Where(edge =>
                    edge.TenantId == tenantId && edge.TargetId == nodeId),
                ExecutionGraphDirection.Both => query.Where(edge =>
                    edge.TenantId == tenantId && (edge.SourceId == nodeId || edge.TargetId == nodeId)),
                _ => throw new ArgumentOutOfRangeException(nameof(direction))
            };

            if (relationshipType is not null)
            {
                query = query.Where(edge => edge.Type == relationshipType);
            }

            IReadOnlyList<ExecutionRelationship> result = Array.AsReadOnly(query
                .OrderBy(edge => edge.Id)
                .ToArray());
            return Task.FromResult(result);
        }
    }

    private bool HasDependencyPath(Guid tenantId, Guid startNodeId, Guid targetNodeId)
    {
        var pending = new Stack<Guid>();
        var visited = new HashSet<Guid>();
        pending.Push(startNodeId);

        while (pending.TryPop(out var current))
        {
            if (current == targetNodeId)
            {
                return true;
            }

            if (!visited.Add(current))
            {
                continue;
            }

            foreach (var dependency in _relationships.Values.Where(edge =>
                         edge.TenantId == tenantId &&
                         edge.Type == ExecutionRelationshipType.DependsOn &&
                         edge.SourceId == current))
            {
                pending.Push(dependency.TargetId);
            }
        }

        return false;
    }
}
