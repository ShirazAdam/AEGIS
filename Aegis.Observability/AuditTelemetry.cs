using System.Diagnostics;
using System.Diagnostics.Metrics;
using Aegis.Audit;

namespace Aegis.Observability;

public static class AegisTelemetry
{
    public const string InstrumentationName = "Aegis.Observability";

    public static ActivitySource ActivitySource { get; } = new(InstrumentationName, "1.0.0");
    public static Meter Meter { get; } = new(InstrumentationName, "1.0.0");

    internal static Counter<long> EventsAppended { get; } =
        Meter.CreateCounter<long>("aegis.audit.events.appended");
    internal static Counter<long> StoreFailures { get; } =
        Meter.CreateCounter<long>("aegis.audit.store.failures");
}

public sealed class InstrumentedAuditEventStore(IAuditEventStore innerStore) : IAuditEventStore
{
    private readonly IAuditEventStore _innerStore =
        innerStore ?? throw new ArgumentNullException(nameof(innerStore));

    public async ValueTask<AuditEvent> AppendAsync(
        AuditEvent auditEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        using var activity = AegisTelemetry.ActivitySource.StartActivity("audit.append");
        activity?.SetTag("aegis.audit.kind", auditEvent.Kind.ToString());
        activity?.SetTag("aegis.audit.phase", auditEvent.Phase.ToString());
        activity?.SetTag("aegis.audit.name", auditEvent.Name);

        try
        {
            var persisted = await _innerStore.AppendAsync(auditEvent, cancellationToken).ConfigureAwait(false);
            AegisTelemetry.EventsAppended.Add(1);
            activity?.SetTag("aegis.audit.sequence", persisted.SequenceNumber);
            return persisted;
        }
        catch (Exception exception)
        {
            AegisTelemetry.StoreFailures.Add(1);
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            throw;
        }
    }

    public async ValueTask<IReadOnlyList<AuditEvent>> GetExecutionEventsAsync(
        Guid tenantId,
        Guid executionId,
        CancellationToken cancellationToken = default)
    {
        using var activity = AegisTelemetry.ActivitySource.StartActivity("audit.read");
        activity?.SetTag("aegis.audit.operation", "execution-replay");
        try
        {
            var events = await _innerStore.GetExecutionEventsAsync(
                tenantId,
                executionId,
                cancellationToken).ConfigureAwait(false);
            activity?.SetTag("aegis.audit.event_count", events.Count);
            return events;
        }
        catch (Exception exception)
        {
            AegisTelemetry.StoreFailures.Add(1);
            activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);
            throw;
        }
    }
}
