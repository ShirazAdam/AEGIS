using Aegis.ExecutionGraph;
using Aegis.Persistence;
using Microsoft.Data.SqlClient;

namespace Aegis.IntegrationTests;

public sealed class SqlServerGraphOutboxTests
{
    [IsolatedOutboxSqlFact]
    public async Task ClaimsAreTenantScopedExclusiveAndFencedAcrossExpiryAndRetry()
    {
        var connectionString = Environment.GetEnvironmentVariable("AEGIS_OUTBOX_TEST_SQLSERVER_CONNECTION_STRING")!;
        var graph = new SqlServerExecutionGraph(connectionString);
        await graph.MigrateAsync();
        await graph.MigrateAsync();
        var tenant = Guid.NewGuid();
        var otherTenant = Guid.NewGuid();
        await graph.AddNodeAsync(ExecutionNode.Create(tenant, ExecutionNodeType.Goal, "outbox test"));
        await graph.AddNodeAsync(ExecutionNode.Create(otherTenant, ExecutionNodeType.Goal, "other tenant"));
        var store = new SqlServerGraphOutboxStore(connectionString);
        var claims = await Task.WhenAll(
            store.ClaimAsync(tenant, "first", TimeSpan.FromMinutes(1)).AsTask(),
            store.ClaimAsync(tenant, "second", TimeSpan.FromMinutes(1)).AsTask());
        var first = Assert.Single(claims.OfType<GraphOutboxClaim>());
        Assert.Equal(tenant, first.Message.TenantId);
        Assert.False(await store.AcknowledgeAsync(otherTenant, first.Message.OutboxId, first.LeaseToken));
        Assert.False(await store.RetryAsync(tenant, first.Message.OutboxId, Guid.NewGuid(), TimeSpan.Zero));

        await using (var connection = new SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var expire = new SqlCommand(
                "UPDATE dbo.ExecutionGraphOutbox SET LeaseUntil = DATEADD(second, -1, SYSUTCDATETIME()) WHERE TenantId = @Tenant AND OutboxId = @Outbox;",
                connection);
            expire.Parameters.AddWithValue("@Tenant", tenant);
            expire.Parameters.AddWithValue("@Outbox", first.Message.OutboxId);
            Assert.Equal(1, await expire.ExecuteNonQueryAsync());
        }

        Assert.False(await store.AcknowledgeAsync(tenant, first.Message.OutboxId, first.LeaseToken));
        var recovered = await store.ClaimAsync(tenant, "recovery", TimeSpan.FromMinutes(1));
        Assert.NotNull(recovered);
        Assert.Equal(first.Message.OutboxId, recovered.Message.OutboxId);
        Assert.NotEqual(first.LeaseToken, recovered.LeaseToken);
        Assert.False(await store.AcknowledgeAsync(tenant, first.Message.OutboxId, first.LeaseToken));
        Assert.True(await store.RetryAsync(tenant, recovered.Message.OutboxId, recovered.LeaseToken, TimeSpan.FromMinutes(1)));
        Assert.Null(await store.ClaimAsync(tenant, "too-early", TimeSpan.FromMinutes(1)));
        await using (var connection = new SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var releaseRetry = new SqlCommand(
                "UPDATE dbo.ExecutionGraphOutbox SET NextAttemptAt = DATEADD(second, -1, SYSUTCDATETIME()) WHERE TenantId = @Tenant AND OutboxId = @Outbox;",
                connection);
            releaseRetry.Parameters.AddWithValue("@Tenant", tenant);
            releaseRetry.Parameters.AddWithValue("@Outbox", first.Message.OutboxId);
            Assert.Equal(1, await releaseRetry.ExecuteNonQueryAsync());
        }

        var retried = await store.ClaimAsync(tenant, "retry", TimeSpan.FromMinutes(1));
        Assert.NotNull(retried);
        Assert.True(await store.AcknowledgeAsync(tenant, retried.Message.OutboxId, retried.LeaseToken));
        Assert.Null(await store.ClaimAsync(tenant, "done", TimeSpan.FromMinutes(1)));
        var other = await store.ClaimAsync(otherTenant, "other", TimeSpan.FromMinutes(1));
        Assert.NotNull(other);
        Assert.Equal(otherTenant, other.Message.TenantId);
    }
}

public sealed class IsolatedOutboxSqlFactAttribute : FactAttribute
{
    public IsolatedOutboxSqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AEGIS_OUTBOX_TEST_SQLSERVER_CONNECTION_STRING")))
        {
            Skip = "Set AEGIS_OUTBOX_TEST_SQLSERVER_CONNECTION_STRING to an isolated disposable SQL Server database.";
        }
    }
}
