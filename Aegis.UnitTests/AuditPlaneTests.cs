using System.Diagnostics;
using Aegis.Audit;
using Aegis.Observability;

namespace Aegis.UnitTests;

public sealed class AuditPlaneTests
{
    [Fact]
    public async Task AppendAndReplayVerifyTheImmutableHashChainAndOperationLifecycle()
    {
        var tenantId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var store = new InMemoryAuditEventStore();
        var inputHash = new string('A', 64);
        var outputHash = new string('B', 64);

        var started = await store.AppendAsync(new ToolEvent(
            "search",
            operationId,
            AuditEventPhase.Started,
            inputHash: inputHash).ToAuditEvent(tenantId, executionId, "agent-a"));
        var completed = await store.AppendAsync(new ToolEvent(
            "search",
            operationId,
            AuditEventPhase.Completed,
            inputHash: inputHash,
            outputHash: outputHash,
            outcomeCode: "Succeeded").ToAuditEvent(tenantId, executionId, "agent-a"));

        Assert.Equal(1, started.SequenceNumber);
        Assert.Equal(2, completed.SequenceNumber);
        Assert.Equal(started.EventHash, completed.PreviousHash);
        Assert.True(AuditEventIntegrity.Verify(started));
        Assert.True(AuditEventIntegrity.Verify(completed));
        Assert.DoesNotContain("rawInput", started.Attributes.Keys);

        var replay = await new ExecutionReplayService(store).ReplayAsync(tenantId, executionId);

        Assert.True(replay.IntegrityVerified);
        Assert.True(replay.IsComplete);
        var operation = Assert.Single(replay.Operations);
        Assert.True(operation.IsComplete);
        Assert.Equal(operationId, operation.OperationId);
        Assert.Equal(AuditEventKind.Tool, operation.Kind);
        Assert.Equal(2, operation.Events.Count);
    }

    [Fact]
    public async Task ReplayReportsHashTamperingAndIncompleteOperations()
    {
        var tenantId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var store = new InMemoryAuditEventStore();
        var started = await store.AppendAsync(new AgentEvent(
            "agent-a",
            operationId,
            AuditEventPhase.Started).ToAuditEvent(tenantId, executionId, "agent-a"));
        var tampered = AuditEvent.Restore(
            started.EventId,
            started.TenantId,
            started.ExecutionId,
            started.Kind,
            started.Name,
            started.ActorId,
            started.OperationId,
            started.Phase,
            started.OccurredAt,
            new Dictionary<string, string> { ["agentId"] = "different-agent" },
            started.SequenceNumber,
            started.RecordedAt!.Value,
            started.PreviousHash!,
            started.EventHash!);

        var replay = await new ExecutionReplayService(new FixedAuditEventStore([tampered]))
            .ReplayAsync(tenantId, executionId);

        Assert.False(replay.IntegrityVerified);
        Assert.False(replay.IsComplete);
        Assert.Contains(replay.Diagnostics, diagnostic =>
            diagnostic.Code == ReplayDiagnosticCode.InvalidEventHash);
        Assert.Contains(replay.Diagnostics, diagnostic =>
            diagnostic.Code == ReplayDiagnosticCode.MissingOperationTerminal);
        Assert.Single(replay.Operations);
    }

    [Fact]
    public async Task EventIdsAreIdempotentButCannotBeReusedWithDifferentContentOrAcrossTenants()
    {
        var tenantId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        var decisionId = Guid.NewGuid();
        var occurredAt = DateTimeOffset.UtcNow;
        var store = new InMemoryAuditEventStore();
        var auditEvent = new GovernanceEvent(
            decisionId,
            Guid.NewGuid(),
            "subject-a",
            "tool.invoke",
            "Tool",
            "tool-a",
            true,
            "PolicyAllowed").ToAuditEvent(tenantId, executionId, "user-a", occurredAt);

        var first = await store.AppendAsync(auditEvent);
        var repeated = await store.AppendAsync(auditEvent);
        var changed = new GovernanceEvent(
            decisionId,
            Guid.NewGuid(),
            "subject-a",
            "tool.invoke",
            "Tool",
            "tool-a",
            false,
            "PolicyDenied").ToAuditEvent(tenantId, executionId, "user-a", occurredAt);

        Assert.Same(first, repeated);
        Assert.Equal(1, repeated.SequenceNumber);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.AppendAsync(changed));
        Assert.Empty(await store.GetExecutionEventsAsync(Guid.NewGuid(), executionId));
        Assert.Single(await store.GetExecutionEventsAsync(tenantId, executionId));
    }

    [Fact]
    public async Task EmptyExecutionIsReportedRatherThanPresentedAsACompleteReplay()
    {
        var replay = await new ExecutionReplayService(new InMemoryAuditEventStore())
            .ReplayAsync(Guid.NewGuid(), Guid.NewGuid());

        Assert.False(replay.IsComplete);
        Assert.Contains(replay.Diagnostics, diagnostic =>
            diagnostic.Code == ReplayDiagnosticCode.EmptyExecution);
    }

    [Fact]
    public async Task InstrumentedStoreEmitsOpenTelemetryCompatibleActivities()
    {
        var activityNames = new List<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == AegisTelemetry.InstrumentationName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity => activityNames.Add(activity.OperationName)
        };
        ActivitySource.AddActivityListener(listener);
        var store = new InstrumentedAuditEventStore(new InMemoryAuditEventStore());
        var tenantId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        var auditEvent = new GoalEvent(Guid.NewGuid(), "Started")
            .ToAuditEvent(tenantId, executionId, "user-a");

        await store.AppendAsync(auditEvent);
        await store.GetExecutionEventsAsync(tenantId, executionId);

        Assert.Contains("audit.append", activityNames);
        Assert.Contains("audit.read", activityNames);
    }

    private sealed class FixedAuditEventStore(IReadOnlyList<AuditEvent> events) : IAuditEventStore
    {
        public ValueTask<AuditEvent> AppendAsync(
            AuditEvent auditEvent,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException<AuditEvent>(new NotSupportedException());

        public ValueTask<IReadOnlyList<AuditEvent>> GetExecutionEventsAsync(
            Guid tenantId,
            Guid executionId,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(events);
    }
}
