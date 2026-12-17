using Aegis.Api;
using Aegis.ExecutionGraph;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aegis.IntegrationTests;

public sealed class GraphOutboxBackgroundServiceTests
{
    [Fact]
    public async Task PublishesConfiguredTenantsAndContinuesAfterSinkFailure()
    {
        var firstTenant = Guid.NewGuid();
        var secondTenant = Guid.NewGuid();
        var store = new TestOutboxStore(
            CreateClaim(firstTenant),
            CreateClaim(secondTenant));
        var sink = new TestOutboxSink(firstTenant);
        var service = CreateService(store, sink, firstTenant, secondTenant);

        var publishedCount = await service.PublishRoundAsync();

        Assert.Equal(1, publishedCount);
        Assert.Equal([firstTenant, secondTenant], store.ClaimedTenants);
        Assert.Contains(firstTenant, store.RetriedTenants);
        Assert.Contains(secondTenant, store.AcknowledgedTenants);
    }

    [Fact]
    public void RequiresExplicitValidTenantIds()
    {
        var store = new TestOutboxStore();
        var sink = new TestOutboxSink();

        Assert.Throws<InvalidOperationException>(() =>
            CreateService(store, sink));
        Assert.Throws<InvalidOperationException>(() =>
            CreateService(store, sink, Guid.Empty));
    }

    private static GraphOutboxBackgroundService CreateService(
        IGraphOutboxStore store,
        IGraphOutboxSink sink,
        params Guid[] tenantIds)
    {
        var values = tenantIds
            .Select((tenantId, index) => new KeyValuePair<string, string?>(
                $"Aegis:GraphOutbox:TenantIds:{index}",
                tenantId.ToString("D")))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        return new GraphOutboxBackgroundService(
            store,
            sink,
            new ConfigurationBuilder().AddInMemoryCollection(values).Build(),
            NullLogger<GraphOutboxBackgroundService>.Instance);
    }

    private static GraphOutboxClaim CreateClaim(Guid tenantId) =>
        new(
            new GraphOutboxMessage(Guid.NewGuid(), tenantId, "NodeAdded", DateTimeOffset.UtcNow, "{}"),
            Guid.NewGuid(),
            DateTimeOffset.UtcNow.AddMinutes(1));

    private sealed class TestOutboxStore(params GraphOutboxClaim[] claims) : IGraphOutboxStore
    {
        private readonly Dictionary<Guid, GraphOutboxClaim> _claims =
            claims.ToDictionary(claim => claim.Message.TenantId);

        public List<Guid> ClaimedTenants { get; } = [];
        public List<Guid> AcknowledgedTenants { get; } = [];
        public List<Guid> RetriedTenants { get; } = [];

        public ValueTask<GraphOutboxClaim?> ClaimAsync(
            Guid tenantId,
            string owner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken = default)
        {
            ClaimedTenants.Add(tenantId);
            return ValueTask.FromResult(
                _claims.TryGetValue(tenantId, out var claim) ? claim : null);
        }

        public ValueTask<bool> AcknowledgeAsync(
            Guid tenantId,
            Guid outboxId,
            Guid leaseToken,
            CancellationToken cancellationToken = default)
        {
            AcknowledgedTenants.Add(tenantId);
            return ValueTask.FromResult(true);
        }

        public ValueTask<bool> RetryAsync(
            Guid tenantId,
            Guid outboxId,
            Guid leaseToken,
            TimeSpan delay,
            CancellationToken cancellationToken = default)
        {
            RetriedTenants.Add(tenantId);
            return ValueTask.FromResult(true);
        }
    }

    private sealed class TestOutboxSink(Guid? failedTenant = null) : IGraphOutboxSink
    {
        public ValueTask PublishAsync(
            GraphOutboxMessage message,
            CancellationToken cancellationToken = default) =>
            message.TenantId == failedTenant
                ? ValueTask.FromException(new InvalidOperationException("test sink failure"))
                : ValueTask.CompletedTask;
    }
}
