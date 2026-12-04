using Aegis.ExecutionGraph;

namespace Aegis.UnitTests;

public sealed class ExecutionGraphTests
{
    private static readonly Guid TenantId = Guid.NewGuid();

    [Fact]
    public void NodeIdentityIsRequiredAndAttributesAreSnapshotted()
    {
        var attributes = new Dictionary<string, string> { ["actor"] = "planner" };
        var node = new ExecutionNode(TenantId, Guid.NewGuid(), ExecutionNodeType.Agent, "planner", DateTimeOffset.UtcNow, attributes);

        attributes["actor"] = "changed";

        Assert.Equal("planner", node.Attributes["actor"]);
        Assert.Throws<ArgumentException>(() =>
            new ExecutionNode(TenantId, Guid.Empty, ExecutionNodeType.Agent, "planner", DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task RelationshipWritesRequireExistingCompatibleNodesAndUniqueIdentity()
    {
        var graph = new InMemoryExecutionGraph();
        var task = NewNode(ExecutionNodeType.Task);
        var agent = NewNode(ExecutionNodeType.Agent);
        await graph.AddNodeAsync(task);
        await graph.AddNodeAsync(agent);

        await Assert.ThrowsAsync<InvalidOperationException>(() => graph.AddNodeAsync(task));

        var assignment = NewRelationship(task, agent, ExecutionRelationshipType.AssignedTo);
        await graph.AddRelationshipAsync(assignment);

        await Assert.ThrowsAsync<InvalidOperationException>(() => graph.AddRelationshipAsync(assignment));
        await Assert.ThrowsAsync<ArgumentException>(() => graph.AddRelationshipAsync(
            NewRelationship(agent, task, ExecutionRelationshipType.AssignedTo)));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => graph.AddRelationshipAsync(
            NewRelationship(NewNode(ExecutionNodeType.Task), agent, ExecutionRelationshipType.AssignedTo)));
    }

    [Fact]
    public async Task DependencyEdgesCannotCreateCycles()
    {
        var graph = new InMemoryExecutionGraph();
        var first = NewNode(ExecutionNodeType.Task);
        var second = NewNode(ExecutionNodeType.Task);
        var third = NewNode(ExecutionNodeType.Task);
        await graph.AddNodeAsync(first);
        await graph.AddNodeAsync(second);
        await graph.AddNodeAsync(third);
        await graph.AddRelationshipAsync(NewRelationship(first, second, ExecutionRelationshipType.DependsOn));
        await graph.AddRelationshipAsync(NewRelationship(second, third, ExecutionRelationshipType.DependsOn));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            graph.AddRelationshipAsync(NewRelationship(third, first, ExecutionRelationshipType.DependsOn)));

        var incidentDependencies = await graph.GetRelationshipsAsync(
            TenantId,
            third.Id,
            ExecutionGraphDirection.Both,
            ExecutionRelationshipType.DependsOn);
        Assert.Single(incidentDependencies);
    }

    [Fact]
    public async Task TraversalFindsShortestDirectedPathWithinTheDepthLimit()
    {
        var graph = new InMemoryExecutionGraph();
        var start = NewNode(ExecutionNodeType.Goal);
        var middle = NewNode(ExecutionNodeType.Task);
        var target = NewNode(ExecutionNodeType.Goal);
        await graph.AddNodeAsync(start);
        await graph.AddNodeAsync(middle);
        await graph.AddNodeAsync(target);
        await graph.AddRelationshipAsync(NewRelationship(start, middle, ExecutionRelationshipType.DependsOn));
        await graph.AddRelationshipAsync(NewRelationship(middle, target, ExecutionRelationshipType.DependsOn));
        await graph.AddRelationshipAsync(NewRelationship(start, target, ExecutionRelationshipType.DependsOn));

        var engine = new GraphTraversalEngine(graph, TenantId);
        var path = await engine.FindPathAsync(start.Id, target.Id);
        var tooShallow = await engine.FindPathAsync(start.Id, target.Id, maxDepth: 0);
        var filtered = await engine.FindPathAsync(
            start.Id,
            target.Id,
            relationshipTypes: new HashSet<ExecutionRelationshipType>
            {
                ExecutionRelationshipType.AssignedTo
            });

        Assert.NotNull(path);
        Assert.Equal(1, path!.HopCount);
        Assert.Equal(new[] { start.Id, target.Id }, path.Nodes.Select(node => node.Id));
        Assert.Null(tooShallow);
        Assert.Null(filtered);
    }

    [Fact]
    public async Task DecisionTraceCapturesJustificationPolicyValidationAndProvenance()
    {
        var graph = new InMemoryExecutionGraph();
        var evidence = NewNode(ExecutionNodeType.Evidence);
        var fact = NewNode(ExecutionNodeType.Fact);
        var decision = NewNode(ExecutionNodeType.Decision);
        var policy = NewNode(ExecutionNodeType.PolicyDecision);
        var validation = NewNode(ExecutionNodeType.Validation);
        var source = NewNode(ExecutionNodeType.Source);
        var artifact = NewNode(ExecutionNodeType.Artifact);
        var agent = NewNode(ExecutionNodeType.Agent);
        foreach (var node in new[] { evidence, fact, decision, policy, validation, source, artifact, agent })
        {
            await graph.AddNodeAsync(node);
        }

        var traceEdges = new[]
        {
            NewRelationship(evidence, decision, ExecutionRelationshipType.Supports),
            NewRelationship(fact, decision, ExecutionRelationshipType.Contradicts),
            NewRelationship(decision, policy, ExecutionRelationshipType.GovernedBy),
            NewRelationship(decision, validation, ExecutionRelationshipType.ValidatedBy),
            NewRelationship(decision, fact, ExecutionRelationshipType.DerivedFrom),
            NewRelationship(decision, agent, ExecutionRelationshipType.GeneratedBy),
            NewRelationship(evidence, source, ExecutionRelationshipType.RetrievedFrom),
            NewRelationship(evidence, artifact, ExecutionRelationshipType.DerivedFrom),
            NewRelationship(artifact, source, ExecutionRelationshipType.DerivedFrom)
        };
        foreach (var relationship in traceEdges)
        {
            await graph.AddRelationshipAsync(relationship);
        }

        var trace = await new GraphTraversalEngine(graph, TenantId).TraceDecisionAsync(decision.Id);

        Assert.Equal(evidence.Id, Assert.Single(trace.SupportingItems).Id);
        Assert.Equal(fact.Id, Assert.Single(trace.ContradictingItems).Id);
        Assert.Equal(policy.Id, Assert.Single(trace.PolicyDecisions).Id);
        Assert.Equal(validation.Id, Assert.Single(trace.Validations).Id);
        Assert.Contains(source.Id, trace.ProvenanceNodes.Select(node => node.Id));
        Assert.Contains(artifact.Id, trace.ProvenanceNodes.Select(node => node.Id));
        Assert.Contains(traceEdges[6], trace.Relationships);
        Assert.Contains(traceEdges[8], trace.Relationships);
    }

    [Fact]
    public async Task InMemoryGraphScopesIdentityAndRelationshipsByTenant()
    {
        var graph = new InMemoryExecutionGraph();
        var sharedNodeId = Guid.NewGuid();
        var tenantNode = new ExecutionNode(
            TenantId,
            sharedNodeId,
            ExecutionNodeType.Task,
            "tenant task",
            DateTimeOffset.UtcNow);
        var otherTenantId = Guid.NewGuid();
        var otherTenantNode = new ExecutionNode(
            otherTenantId,
            sharedNodeId,
            ExecutionNodeType.Task,
            "other tenant task",
            DateTimeOffset.UtcNow);
        var otherTenantAgent = NewNode(ExecutionNodeType.Agent, otherTenantId);
        var agent = NewNode(ExecutionNodeType.Agent);
        await graph.AddNodeAsync(tenantNode);
        await graph.AddNodeAsync(otherTenantNode);
        await graph.AddNodeAsync(otherTenantAgent);
        await graph.AddNodeAsync(agent);

        Assert.Equal("tenant task", (await graph.GetNodeAsync(TenantId, sharedNodeId))!.Name);
        Assert.Equal("other tenant task", (await graph.GetNodeAsync(otherTenantId, sharedNodeId))!.Name);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => graph.AddRelationshipAsync(
            ExecutionRelationship.Create(
                TenantId,
                tenantNode.Id,
                otherTenantAgent.Id,
                ExecutionRelationshipType.AssignedTo)));
    }

    private static ExecutionNode NewNode(ExecutionNodeType type) =>
        NewNode(type, TenantId);

    private static ExecutionNode NewNode(ExecutionNodeType type, Guid tenantId) =>
        ExecutionNode.Create(tenantId, type, type.ToString());

    private static ExecutionRelationship NewRelationship(
        ExecutionNode source,
        ExecutionNode target,
        ExecutionRelationshipType type) =>
        ExecutionRelationship.Create(source.TenantId, source.Id, target.Id, type);
}
