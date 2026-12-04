namespace Aegis.ExecutionGraph;

public sealed class GraphTraversalEngine
{
    private static readonly ExecutionRelationshipType[] ProvenanceRelationshipTypes =
    [
        ExecutionRelationshipType.DerivedFrom,
        ExecutionRelationshipType.RetrievedFrom,
        ExecutionRelationshipType.GeneratedBy
    ];

    private readonly IExecutionGraph _graph;
    private readonly Guid _tenantId;

    public GraphTraversalEngine(IExecutionGraph graph, Guid tenantId)
    {
        _graph = graph ?? throw new ArgumentNullException(nameof(graph));
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("A traversal must be scoped to a tenant.", nameof(tenantId));
        }

        _tenantId = tenantId;
    }

    /// <summary>
    /// Finds a shortest simple path by following relationships from source to target.
    /// Returns null if either endpoint is absent or no qualifying path exists.
    /// </summary>
    public async Task<ExecutionPath?> FindPathAsync(
        Guid startNodeId,
        Guid endNodeId,
        int maxDepth = 32,
        IReadOnlySet<ExecutionRelationshipType>? relationshipTypes = null,
        CancellationToken cancellationToken = default)
    {
        if (maxDepth < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDepth), "Maximum depth cannot be negative.");
        }

        var start = await _graph.GetNodeAsync(_tenantId, startNodeId, cancellationToken);
        var end = await _graph.GetNodeAsync(_tenantId, endNodeId, cancellationToken);
        if (start is null || end is null)
        {
            return null;
        }

        if (startNodeId == endNodeId)
        {
            return new ExecutionPath([start], []);
        }

        var allowedTypes = relationshipTypes is null
            ? null
            : new HashSet<ExecutionRelationshipType>(relationshipTypes);
        var pending = new Queue<(ExecutionNode Node, int Depth)>();
        var visited = new HashSet<Guid> { startNodeId };
        var parentByNode = new Dictionary<Guid, (ExecutionNode Parent, ExecutionRelationship Relationship)>();
        pending.Enqueue((start, 0));

        while (pending.TryDequeue(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (current.Depth >= maxDepth)
            {
                continue;
            }

            var outgoing = await _graph.GetRelationshipsAsync(
                _tenantId,
                current.Node.Id,
                ExecutionGraphDirection.Outgoing,
                cancellationToken: cancellationToken);

            foreach (var relationship in outgoing.OrderBy(edge => edge.Id))
            {
                if (allowedTypes is not null && !allowedTypes.Contains(relationship.Type))
                {
                    continue;
                }

                if (!visited.Add(relationship.TargetId))
                {
                    continue;
                }

                var target = await _graph.GetNodeAsync(_tenantId, relationship.TargetId, cancellationToken)
                    ?? throw new InvalidOperationException(
                        $"Relationship '{relationship.Id}' refers to a missing target node.");
                parentByNode[target.Id] = (current.Node, relationship);

                if (target.Id == endNodeId)
                {
                    return BuildPath(start, target, parentByNode);
                }

                pending.Enqueue((target, current.Depth + 1));
            }
        }

        return null;
    }

    /// <summary>
    /// Captures the decision's direct justifications and bounded, outgoing provenance.
    /// </summary>
    public async Task<DecisionTrace> TraceDecisionAsync(
        Guid decisionNodeId,
        int maxProvenanceDepth = 16,
        CancellationToken cancellationToken = default)
    {
        if (maxProvenanceDepth < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxProvenanceDepth),
                "Maximum provenance depth cannot be negative.");
        }

        var decision = await _graph.GetNodeAsync(_tenantId, decisionNodeId, cancellationToken)
            ?? throw new KeyNotFoundException($"Decision node '{decisionNodeId}' does not exist.");
        if (decision.Type != ExecutionNodeType.Decision)
        {
            throw new ArgumentException("The requested node is not a Decision.", nameof(decisionNodeId));
        }

        var incoming = await _graph.GetRelationshipsAsync(
            _tenantId,
            decisionNodeId,
            ExecutionGraphDirection.Incoming,
            cancellationToken: cancellationToken);
        var outgoing = await _graph.GetRelationshipsAsync(
            _tenantId,
            decisionNodeId,
            ExecutionGraphDirection.Outgoing,
            cancellationToken: cancellationToken);

        var supportingRelationships = incoming
            .Where(edge => edge.Type == ExecutionRelationshipType.Supports)
            .ToArray();
        var contradictingRelationships = incoming
            .Where(edge => edge.Type == ExecutionRelationshipType.Contradicts)
            .ToArray();
        var policyRelationships = outgoing
            .Where(edge => edge.Type == ExecutionRelationshipType.GovernedBy)
            .ToArray();
        var validationRelationships = outgoing
            .Where(edge => edge.Type == ExecutionRelationshipType.ValidatedBy)
            .ToArray();
        var directRelationships = supportingRelationships
            .Concat(contradictingRelationships)
            .Concat(policyRelationships)
            .Concat(validationRelationships)
            .Concat(outgoing.Where(edge =>
                edge.Type is ExecutionRelationshipType.DerivedFrom or ExecutionRelationshipType.GeneratedBy))
            .ToDictionary(edge => edge.Id);

        var nodeCache = new Dictionary<Guid, ExecutionNode> { [decision.Id] = decision };
        foreach (var relationship in directRelationships.Values)
        {
            var relatedNodeId = relationship.SourceId == decision.Id
                ? relationship.TargetId
                : relationship.SourceId;
            await AddNodeAsync(relatedNodeId, nodeCache, cancellationToken);
        }

        var roots = directRelationships.Values
            .Select(edge => edge.SourceId == decision.Id ? edge.TargetId : edge.SourceId)
            .Distinct()
            .ToArray();
        var visited = new HashSet<Guid>(roots);
        var pending = new Queue<(Guid NodeId, int Depth)>(roots.Select(id => (id, 0)));
        var relationships = new Dictionary<Guid, ExecutionRelationship>(directRelationships);

        while (pending.TryDequeue(out var current) && current.Depth < maxProvenanceDepth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var provenanceEdges = await _graph.GetRelationshipsAsync(
                _tenantId,
                current.NodeId,
                ExecutionGraphDirection.Outgoing,
                cancellationToken: cancellationToken);

            foreach (var edge in provenanceEdges.Where(edge =>
                         ProvenanceRelationshipTypes.Contains(edge.Type)))
            {
                relationships.TryAdd(edge.Id, edge);
                await AddNodeAsync(edge.TargetId, nodeCache, cancellationToken);
                if (visited.Add(edge.TargetId))
                {
                    pending.Enqueue((edge.TargetId, current.Depth + 1));
                }
            }
        }

        return new DecisionTrace(
            decision,
            GetSourceNodes(supportingRelationships, nodeCache),
            GetSourceNodes(contradictingRelationships, nodeCache),
            GetTargetNodes(policyRelationships, nodeCache),
            GetTargetNodes(validationRelationships, nodeCache),
            nodeCache.Values.Where(node => node.Id != decision.Id).OrderBy(node => node.Id),
            relationships.Values.OrderBy(edge => edge.Id),
            DateTimeOffset.UtcNow);
    }

    private async Task AddNodeAsync(
        Guid nodeId,
        IDictionary<Guid, ExecutionNode> nodeCache,
        CancellationToken cancellationToken)
    {
        if (nodeCache.ContainsKey(nodeId))
        {
            return;
        }

        var node = await _graph.GetNodeAsync(_tenantId, nodeId, cancellationToken)
            ?? throw new InvalidOperationException($"Graph relationship refers to missing node '{nodeId}'.");
        nodeCache.Add(node.Id, node);
    }

    private static IReadOnlyList<ExecutionNode> GetSourceNodes(
        IEnumerable<ExecutionRelationship> relationships,
        IDictionary<Guid, ExecutionNode> nodes)
    {
        foreach (var relationship in relationships)
        {
            if (!nodes.ContainsKey(relationship.SourceId))
            {
                throw new InvalidOperationException(
                    $"Trace node '{relationship.SourceId}' was not loaded.");
            }

        }

        return Array.AsReadOnly(relationships
            .Select(edge => nodes[edge.SourceId])
            .OrderBy(node => node.Id)
            .ToArray());
    }

    private static IReadOnlyList<ExecutionNode> GetTargetNodes(
        IEnumerable<ExecutionRelationship> relationships,
        IDictionary<Guid, ExecutionNode> nodes)
    {
        foreach (var relationship in relationships)
        {
            if (!nodes.ContainsKey(relationship.TargetId))
            {
                throw new InvalidOperationException(
                    $"Trace node '{relationship.TargetId}' was not loaded.");
            }

        }

        return Array.AsReadOnly(relationships
            .Select(edge => nodes[edge.TargetId])
            .OrderBy(node => node.Id)
            .ToArray());
    }

    private static ExecutionPath BuildPath(
        ExecutionNode start,
        ExecutionNode end,
        IReadOnlyDictionary<Guid, (ExecutionNode Parent, ExecutionRelationship Relationship)> parents)
    {
        var nodes = new List<ExecutionNode> { end };
        var relationships = new List<ExecutionRelationship>();
        var current = end;
        while (current.Id != start.Id)
        {
            var (parent, relationship) = parents[current.Id];
            relationships.Add(relationship);
            nodes.Add(parent);
            current = parent;
        }

        nodes.Reverse();
        relationships.Reverse();
        return new ExecutionPath(nodes, relationships);
    }
}
