namespace Aegis.ExecutionGraph;

public sealed record GraphOutboxMessage(
    Guid OutboxId,
    Guid TenantId,
    string EventType,
    DateTimeOffset OccurredAt,
    string PayloadJson);

public sealed record GraphOutboxClaim(GraphOutboxMessage Message, Guid LeaseToken, DateTimeOffset LeaseUntil);

public interface IGraphOutboxStore
{
    ValueTask<GraphOutboxClaim?> ClaimAsync(
        Guid tenantId, string owner, TimeSpan leaseDuration, CancellationToken cancellationToken = default);

    ValueTask<bool> AcknowledgeAsync(
        Guid tenantId, Guid outboxId, Guid leaseToken, CancellationToken cancellationToken = default);

    ValueTask<bool> RetryAsync(
        Guid tenantId, Guid outboxId, Guid leaseToken, TimeSpan delay, CancellationToken cancellationToken = default);
}

public interface IGraphOutboxSink
{
    // Returning successfully means the sink has accepted responsibility for the message.
    ValueTask PublishAsync(GraphOutboxMessage message, CancellationToken cancellationToken = default);
}

public sealed class GraphOutboxPublisher(IGraphOutboxStore store, IGraphOutboxSink sink)
{
    public async ValueTask<bool> PublishNextAsync(
        Guid tenantId,
        string owner,
        TimeSpan leaseDuration,
        TimeSpan retryDelay,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(retryDelay, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(retryDelay, TimeSpan.FromDays(7));
        var claim = await store.ClaimAsync(tenantId, owner, leaseDuration, cancellationToken);
        if (claim is null)
        {
            return false;
        }

        if (claim.Message.TenantId != tenantId || claim.Message.OutboxId == Guid.Empty || claim.LeaseToken == Guid.Empty)
        {
            throw new InvalidOperationException("The outbox store returned an invalid or cross-tenant claim.");
        }

        try
        {
            await sink.PublishAsync(claim.Message, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception publishException)
        {
            try
            {
                if (!await store.RetryAsync(tenantId, claim.Message.OutboxId, claim.LeaseToken, retryDelay, CancellationToken.None))
                {
                    throw new InvalidOperationException("The outbox lease was lost before retry could be scheduled.");
                }
            }
            catch (Exception retryException)
            {
                throw new AggregateException("Outbox publication and retry scheduling failed.", publishException, retryException);
            }

            throw;
        }

        if (!await store.AcknowledgeAsync(tenantId, claim.Message.OutboxId, claim.LeaseToken, cancellationToken))
        {
            throw new InvalidOperationException("The outbox lease was lost before acknowledgement; the message may be delivered again.");
        }

        return true;
    }
}
