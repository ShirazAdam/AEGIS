namespace Aegis.Audit;

public enum ReplayDiagnosticCode
{
    EmptyExecution,
    TenantMismatch,
    ExecutionMismatch,
    SequenceGap,
    HashChainMismatch,
    InvalidEventHash,
    DuplicateEventId,
    MissingOperationStart,
    MissingOperationTerminal,
    DuplicateOperationStart,
    DuplicateOperationTerminal,
    OperationKindMismatch,
    OperationOrderMismatch
}

public sealed record ReplayDiagnostic(
    ReplayDiagnosticCode Code,
    string Message,
    long? SequenceNumber = null,
    Guid? OperationId = null);

public sealed record ReplayedOperation(
    Guid OperationId,
    AuditEventKind Kind,
    AuditEvent? Started,
    AuditEvent? Terminal,
    IReadOnlyList<AuditEvent> Events)
{
    public bool IsComplete => Started is not null && Terminal is not null;
}

public sealed class ExecutionReplay
{
    internal ExecutionReplay(
        Guid tenantId,
        Guid executionId,
        IReadOnlyList<AuditEvent> events,
        IReadOnlyList<ReplayedOperation> operations,
        IReadOnlyList<ReplayDiagnostic> diagnostics)
    {
        TenantId = tenantId;
        ExecutionId = executionId;
        Events = Array.AsReadOnly(events.ToArray());
        Operations = Array.AsReadOnly(operations.ToArray());
        Diagnostics = Array.AsReadOnly(diagnostics.ToArray());
    }

    public Guid TenantId { get; }
    public Guid ExecutionId { get; }
    public IReadOnlyList<AuditEvent> Events { get; }
    public IReadOnlyList<ReplayedOperation> Operations { get; }
    public IReadOnlyList<ReplayDiagnostic> Diagnostics { get; }
    public bool IntegrityVerified => !Diagnostics.Any(diagnostic =>
        diagnostic.Code is ReplayDiagnosticCode.TenantMismatch or
            ReplayDiagnosticCode.ExecutionMismatch or
            ReplayDiagnosticCode.SequenceGap or
            ReplayDiagnosticCode.HashChainMismatch or
            ReplayDiagnosticCode.InvalidEventHash or
            ReplayDiagnosticCode.DuplicateEventId);
    public bool IsComplete => IntegrityVerified &&
                              !Diagnostics.Any(diagnostic =>
                                  diagnostic.Code is ReplayDiagnosticCode.EmptyExecution or
                                      ReplayDiagnosticCode.MissingOperationStart or
                                      ReplayDiagnosticCode.MissingOperationTerminal or
                                      ReplayDiagnosticCode.DuplicateOperationStart or
                                      ReplayDiagnosticCode.DuplicateOperationTerminal or
                                      ReplayDiagnosticCode.OperationKindMismatch or
                                      ReplayDiagnosticCode.OperationOrderMismatch);
}

public interface IExecutionReplayService
{
    ValueTask<ExecutionReplay> ReplayAsync(
        Guid tenantId,
        Guid executionId,
        CancellationToken cancellationToken = default);
}

public sealed class ExecutionReplayService(IAuditEventStore auditEventStore) : IExecutionReplayService
{
    private readonly IAuditEventStore _auditEventStore =
        auditEventStore ?? throw new ArgumentNullException(nameof(auditEventStore));

    public async ValueTask<ExecutionReplay> ReplayAsync(
        Guid tenantId,
        Guid executionId,
        CancellationToken cancellationToken = default)
    {
        if (tenantId == Guid.Empty || executionId == Guid.Empty)
        {
            throw new ArgumentException("Tenant and execution identifiers must not be empty.");
        }

        var storedEvents = await _auditEventStore.GetExecutionEventsAsync(
            tenantId,
            executionId,
            cancellationToken).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(storedEvents);
        var diagnostics = new List<ReplayDiagnostic>();

        if (storedEvents.Any(auditEvent => auditEvent.TenantId != tenantId))
        {
            diagnostics.Add(new ReplayDiagnostic(
                ReplayDiagnosticCode.TenantMismatch,
                "The audit store returned an event outside the requested tenant."));
            return new ExecutionReplay(tenantId, executionId, [], [], diagnostics);
        }

        if (storedEvents.Any(auditEvent => auditEvent.ExecutionId != executionId))
        {
            diagnostics.Add(new ReplayDiagnostic(
                ReplayDiagnosticCode.ExecutionMismatch,
                "The audit store returned an event outside the requested execution."));
            return new ExecutionReplay(tenantId, executionId, [], [], diagnostics);
        }

        var events = storedEvents.OrderBy(auditEvent => auditEvent.SequenceNumber).ToArray();
        if (events.Length == 0)
        {
            diagnostics.Add(new ReplayDiagnostic(
                ReplayDiagnosticCode.EmptyExecution,
                "No audit events were recorded for this execution."));
            return new ExecutionReplay(tenantId, executionId, events, [], diagnostics);
        }

        var seenEventIds = new HashSet<Guid>();
        var expectedSequence = 1L;
        var previousHash = AuditEventIntegrity.GenesisHash;
        foreach (var auditEvent in events)
        {
            if (!seenEventIds.Add(auditEvent.EventId))
            {
                diagnostics.Add(new ReplayDiagnostic(
                    ReplayDiagnosticCode.DuplicateEventId,
                    "The execution contains a duplicate audit event identifier.",
                    auditEvent.SequenceNumber));
            }

            if (auditEvent.SequenceNumber != expectedSequence)
            {
                diagnostics.Add(new ReplayDiagnostic(
                    ReplayDiagnosticCode.SequenceGap,
                    $"Expected event sequence {expectedSequence}, received {auditEvent.SequenceNumber}.",
                    auditEvent.SequenceNumber));
            }

            if (!AuditEventIntegrity.Verify(auditEvent))
            {
                diagnostics.Add(new ReplayDiagnostic(
                    ReplayDiagnosticCode.InvalidEventHash,
                    "The audit event hash does not match its stored content.",
                    auditEvent.SequenceNumber));
            }

            if (!StringComparer.OrdinalIgnoreCase.Equals(auditEvent.PreviousHash, previousHash))
            {
                diagnostics.Add(new ReplayDiagnostic(
                    ReplayDiagnosticCode.HashChainMismatch,
                    "The audit event does not link to the preceding event hash.",
                    auditEvent.SequenceNumber));
            }

            expectedSequence = auditEvent.SequenceNumber + 1;
            previousHash = auditEvent.EventHash ?? string.Empty;
        }

        var operations = BuildOperations(events, diagnostics);
        return new ExecutionReplay(tenantId, executionId, events, operations, diagnostics);
    }

    private static IReadOnlyList<ReplayedOperation> BuildOperations(
        IReadOnlyList<AuditEvent> events,
        ICollection<ReplayDiagnostic> diagnostics)
    {
        var operations = new List<ReplayedOperation>();
        foreach (var group in events
                     .Where(auditEvent =>
                         auditEvent.OperationId.HasValue &&
                         (auditEvent.Phase is AuditEventPhase.Started or
                             AuditEventPhase.Completed or AuditEventPhase.Failed))
                     .GroupBy(auditEvent => auditEvent.OperationId!.Value)
                     .OrderBy(group => group.Min(auditEvent => auditEvent.SequenceNumber)))
        {
            var operationEvents = group.OrderBy(auditEvent => auditEvent.SequenceNumber).ToArray();
            var starts = operationEvents.Where(auditEvent => auditEvent.Phase == AuditEventPhase.Started).ToArray();
            var terminals = operationEvents
                .Where(auditEvent => auditEvent.Phase is AuditEventPhase.Completed or AuditEventPhase.Failed)
                .ToArray();
            var started = starts.FirstOrDefault();
            var terminal = terminals.LastOrDefault();
            var kind = (started ?? operationEvents[0]).Kind;

            if (starts.Length == 0)
            {
                diagnostics.Add(new ReplayDiagnostic(
                    ReplayDiagnosticCode.MissingOperationStart,
                    "The operation has recorded events but no start event.",
                    operationEvents[0].SequenceNumber,
                    group.Key));
            }
            else if (starts.Length > 1)
            {
                diagnostics.Add(new ReplayDiagnostic(
                    ReplayDiagnosticCode.DuplicateOperationStart,
                    "The operation contains more than one start event.",
                    starts[1].SequenceNumber,
                    group.Key));
            }

            if (terminals.Length == 0)
            {
                diagnostics.Add(new ReplayDiagnostic(
                    ReplayDiagnosticCode.MissingOperationTerminal,
                    "The operation has no completed or failed terminal event.",
                    operationEvents[^1].SequenceNumber,
                    group.Key));
            }
            else if (terminals.Length > 1)
            {
                diagnostics.Add(new ReplayDiagnostic(
                    ReplayDiagnosticCode.DuplicateOperationTerminal,
                    "The operation contains more than one terminal event.",
                    terminals[1].SequenceNumber,
                    group.Key));
            }

            if (operationEvents.Any(auditEvent => auditEvent.Kind != kind))
            {
                diagnostics.Add(new ReplayDiagnostic(
                    ReplayDiagnosticCode.OperationKindMismatch,
                    "The operation's events contain inconsistent event kinds.",
                    operationEvents.First(auditEvent => auditEvent.Kind != kind).SequenceNumber,
                    group.Key));
            }

            if (started is not null &&
                (started.SequenceNumber != operationEvents[0].SequenceNumber ||
                 terminal is not null && terminal.SequenceNumber != operationEvents[^1].SequenceNumber ||
                 terminal is not null && started.SequenceNumber >= terminal.SequenceNumber))
            {
                diagnostics.Add(new ReplayDiagnostic(
                    ReplayDiagnosticCode.OperationOrderMismatch,
                    "The operation start and terminal events are not in a valid sequence.",
                    started.SequenceNumber,
                    group.Key));
            }

            operations.Add(new ReplayedOperation(
                group.Key,
                kind,
                started,
                terminal,
                Array.AsReadOnly(operationEvents)));
        }

        return operations;
    }
}
