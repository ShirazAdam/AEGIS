namespace Aegis.Audit;

public sealed class InMemoryAuditEventStore : IAuditEventStore
{
    private readonly object _gate = new();
    private readonly Dictionary<(Guid TenantId, Guid ExecutionId), List<AuditEvent>> _events = [];
    private readonly Dictionary<(Guid TenantId, Guid EventId), AuditEvent> _eventsById = [];

    public ValueTask<AuditEvent> AppendAsync(
        AuditEvent auditEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        cancellationToken.ThrowIfCancellationRequested();
        if (auditEvent.IsPersisted)
        {
            throw new ArgumentException("Only a new audit event can be appended.", nameof(auditEvent));
        }

        lock (_gate)
        {
            var eventKey = (auditEvent.TenantId, auditEvent.EventId);
            if (_eventsById.TryGetValue(eventKey, out var existing))
            {
                if (!AuditEventIntegrity.HasSameContent(existing, auditEvent))
                {
                    throw new InvalidOperationException("An audit event identifier cannot be reused with different content.");
                }

                return ValueTask.FromResult(existing);
            }

            var executionKey = (auditEvent.TenantId, auditEvent.ExecutionId);
            if (!_events.TryGetValue(executionKey, out var executionEvents))
            {
                executionEvents = [];
                _events.Add(executionKey, executionEvents);
            }

            var previousHash = executionEvents.Count == 0
                ? AuditEventIntegrity.GenesisHash
                : executionEvents[^1].EventHash!;
            var persisted = AuditEventIntegrity.PrepareForStorage(
                auditEvent,
                executionEvents.Count + 1,
                DateTimeOffset.UtcNow,
                previousHash);
            executionEvents.Add(persisted);
            _eventsById.Add(eventKey, persisted);
            return ValueTask.FromResult(persisted);
        }
    }

    public ValueTask<IReadOnlyList<AuditEvent>> GetExecutionEventsAsync(
        Guid tenantId,
        Guid executionId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (tenantId == Guid.Empty || executionId == Guid.Empty)
        {
            throw new ArgumentException("Tenant and execution identifiers must not be empty.");
        }

        lock (_gate)
        {
            IReadOnlyList<AuditEvent> result = _events.TryGetValue((tenantId, executionId), out var events)
                ? Array.AsReadOnly(events.ToArray())
                : Array.Empty<AuditEvent>();
            return ValueTask.FromResult(result);
        }
    }
}
