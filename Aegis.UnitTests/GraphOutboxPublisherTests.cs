using Aegis.ExecutionGraph;

namespace Aegis.UnitTests;

public sealed class GraphOutboxPublisherTests
{
    [Fact]
    public async Task PublishesBeforeAcknowledgingAndPreservesIdentity()
    {
        var fixture = new Fixture();
        fixture.Sink.OnPublish = message =>
        {
            Assert.False(fixture.Store.Acknowledged);
            Assert.Equal(fixture.Claim.Message, message);
        };

        Assert.True(await fixture.Publisher.PublishNextAsync(fixture.Tenant, "worker", TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5)));
        Assert.True(fixture.Store.Acknowledged);
        Assert.False(fixture.Store.Retried);
    }

    [Fact]
    public async Task FailedPublicationSchedulesRetryAndPreservesFailure()
    {
        var fixture = new Fixture();
        fixture.Sink.Failure = new InvalidOperationException("sink unavailable");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await fixture.Publisher.PublishNextAsync(fixture.Tenant, "worker", TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5)));

        Assert.Equal("sink unavailable", exception.Message);
        Assert.True(fixture.Store.Retried);
        Assert.Equal(TimeSpan.FromSeconds(5), fixture.Store.RetryDelay);
        Assert.False(fixture.Store.Acknowledged);

        fixture.Sink.Failure = null;
        Assert.True(await fixture.Publisher.PublishNextAsync(fixture.Tenant, "worker", TimeSpan.FromMinutes(1), TimeSpan.Zero));
        Assert.Equal(2, fixture.Sink.Calls);
        Assert.True(fixture.Store.Acknowledged);
    }

    [Fact]
    public async Task LostLeaseAfterAcceptanceIsReportedWithoutRetryingOrAcknowledging()
    {
        var fixture = new Fixture();
        fixture.Store.FinishResult = false;

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await fixture.Publisher.PublishNextAsync(fixture.Tenant, "worker", TimeSpan.FromMinutes(1), TimeSpan.Zero));

        Assert.True(fixture.Store.AcknowledgeAttempted);
        Assert.False(fixture.Store.Acknowledged);
        Assert.False(fixture.Store.Retried);
    }

    [Fact]
    public async Task FailedRetryAndCrossTenantClaimAreNotHidden()
    {
        var fixture = new Fixture();
        fixture.Sink.Failure = new InvalidOperationException("sink unavailable");
        fixture.Store.FinishResult = false;
        var error = await Assert.ThrowsAsync<AggregateException>(async () =>
            await fixture.Publisher.PublishNextAsync(fixture.Tenant, "worker", TimeSpan.FromMinutes(1), TimeSpan.Zero));
        Assert.Equal(2, error.InnerExceptions.Count);

        fixture.Store.Claim = fixture.Claim with
        {
            Message = fixture.Claim.Message with { TenantId = Guid.NewGuid() }
        };
        fixture.Sink.Failure = null;
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await fixture.Publisher.PublishNextAsync(fixture.Tenant, "worker", TimeSpan.FromMinutes(1), TimeSpan.Zero));
        Assert.Equal(1, fixture.Sink.Calls);
    }

    [Fact]
    public async Task EmptyQueueDoesNotInvokeSink()
    {
        var fixture = new Fixture();
        fixture.Store.Claim = null;
        Assert.False(await fixture.Publisher.PublishNextAsync(fixture.Tenant, "worker", TimeSpan.FromMinutes(1), TimeSpan.Zero));
        Assert.Equal(0, fixture.Sink.Calls);
    }

    private sealed class Fixture
    {
        public Guid Tenant { get; } = Guid.NewGuid();
        public GraphOutboxClaim Claim { get; }
        public FakeStore Store { get; }
        public FakeSink Sink { get; } = new();
        public GraphOutboxPublisher Publisher { get; }

        public Fixture()
        {
            Claim = new GraphOutboxClaim(
                new GraphOutboxMessage(Guid.NewGuid(), Tenant, "NodeAdded", DateTimeOffset.UtcNow, "{}"),
                Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(1));
            Store = new FakeStore { Claim = Claim };
            Publisher = new GraphOutboxPublisher(Store, Sink);
        }
    }

    private sealed class FakeSink : IGraphOutboxSink
    {
        public Action<GraphOutboxMessage>? OnPublish { get; set; }
        public Exception? Failure { get; set; }
        public int Calls { get; private set; }

        public ValueTask PublishAsync(GraphOutboxMessage message, CancellationToken cancellationToken = default)
        {
            Calls++;
            OnPublish?.Invoke(message);
            return Failure is null ? ValueTask.CompletedTask : ValueTask.FromException(Failure);
        }
    }

    private sealed class FakeStore : IGraphOutboxStore
    {
        public GraphOutboxClaim? Claim { get; set; }
        public bool FinishResult { get; set; } = true;
        public bool AcknowledgeAttempted { get; private set; }
        public bool Acknowledged { get; private set; }
        public bool Retried { get; private set; }
        public TimeSpan RetryDelay { get; private set; }

        public ValueTask<GraphOutboxClaim?> ClaimAsync(Guid tenantId, string owner, TimeSpan leaseDuration, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Claim);

        public ValueTask<bool> AcknowledgeAsync(Guid tenantId, Guid outboxId, Guid leaseToken, CancellationToken cancellationToken = default)
        {
            Assert.Equal(Claim!.Message.TenantId, tenantId);
            Assert.Equal(Claim.Message.OutboxId, outboxId);
            Assert.Equal(Claim.LeaseToken, leaseToken);
            AcknowledgeAttempted = true;
            Acknowledged = FinishResult;
            return ValueTask.FromResult(FinishResult);
        }

        public ValueTask<bool> RetryAsync(Guid tenantId, Guid outboxId, Guid leaseToken, TimeSpan delay, CancellationToken cancellationToken = default)
        {
            Assert.Equal(Claim!.Message.TenantId, tenantId);
            Assert.Equal(Claim.Message.OutboxId, outboxId);
            Assert.Equal(Claim.LeaseToken, leaseToken);
            Retried = true;
            RetryDelay = delay;
            return ValueTask.FromResult(FinishResult);
        }
    }
}
