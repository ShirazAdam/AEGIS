namespace Aegis.Audit;

public interface IAuditEventStore
{
    ValueTask<AuditEvent> AppendAsync(
        AuditEvent auditEvent,
        CancellationToken cancellationToken = default);

    ValueTask<IReadOnlyList<AuditEvent>> GetExecutionEventsAsync(
        Guid tenantId,
        Guid executionId,
        CancellationToken cancellationToken = default);
}
