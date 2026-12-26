using Aegis.ExecutionGraph;
using Aegis.Audit;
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
        var store = new SqlServerGraphOutboxStore(connectionString, expiryRetrySeconds: 0);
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

    [IsolatedOutboxSqlFact]
    public async Task ClaimIgnoresASerialisableIsolationLevelLeftOnAPooledConnection()
    {
        var connectionString = Environment.GetEnvironmentVariable("AEGIS_OUTBOX_TEST_SQLSERVER_CONNECTION_STRING")!;
        var graph = new SqlServerExecutionGraph(connectionString);
        await graph.MigrateAsync();
        var tenant = Guid.NewGuid();
        await graph.AddNodeAsync(ExecutionNode.Create(tenant, ExecutionNodeType.Goal, "pooled isolation"));
        // Goal submission and graph writes commit SERIALIZABLE transactions on the same pool; SQL Server keeps that
        // isolation level on the pooled session, where READPAST is rejected.
        await using (var connection = new SqlConnection(new SqlConnectionStringBuilder(connectionString).ConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            await transaction.CommitAsync();
        }

        var store = new SqlServerGraphOutboxStore(connectionString);
        var claim = Assert.IsType<GraphOutboxClaim>(await store.ClaimAsync(tenant, "worker", TimeSpan.FromMinutes(1)));
        Assert.True(await store.AcknowledgeAsync(tenant, claim.Message.OutboxId, claim.LeaseToken));
    }

    [IsolatedOutboxSqlFact]
    public async Task BackoffDeadLetterRequeueAndAcknowledgedRetentionPreserveMessageIdentity()
    {
        var connectionString = Environment.GetEnvironmentVariable("AEGIS_OUTBOX_TEST_SQLSERVER_CONNECTION_STRING")!;
        var graph = new SqlServerExecutionGraph(connectionString);
        await graph.MigrateAsync();
        var tenant = Guid.NewGuid();
        await graph.AddNodeAsync(ExecutionNode.Create(tenant, ExecutionNodeType.Goal, "outbox"));
        var store = new SqlServerGraphOutboxStore(connectionString, maximumAttempts: 3, retryCapSeconds: 90);
        var operations = new SqlServerGraphOutboxOperations(connectionString);
        var lease = TimeSpan.FromMinutes(1);
        var first = Assert.IsType<GraphOutboxClaim>(await store.ClaimAsync(tenant, "worker", lease));
        var id = first.Message.OutboxId;
        var retryBase = TimeSpan.FromMinutes(1);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        async Task<object?> SqlAsync(string sql)
        {
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.AddWithValue("@Id", id);
            return await command.ExecuteScalarAsync();
        }

        Assert.True(await store.RetryAsync(tenant, id, first.LeaseToken, retryBase));
        Assert.InRange((int)(await SqlAsync("""
            SELECT DATEDIFF(second, SYSUTCDATETIME(), NextAttemptAt) FROM dbo.ExecutionGraphOutbox WHERE OutboxId = @Id;
            """))!, 50, 60);
        Assert.Null(await store.ClaimAsync(tenant, "early", lease));
        const string ready = """
            UPDATE dbo.ExecutionGraphOutbox SET NextAttemptAt = DATEADD(second, -1, SYSUTCDATETIME()) WHERE OutboxId = @Id;
            """;
        await SqlAsync(ready);
        var second = Assert.IsType<GraphOutboxClaim>(await store.ClaimAsync(tenant, "worker", lease));
        Assert.True(await store.RetryAsync(tenant, id, second.LeaseToken, retryBase));
        Assert.InRange((int)(await SqlAsync("""
            SELECT DATEDIFF(second, SYSUTCDATETIME(), NextAttemptAt) FROM dbo.ExecutionGraphOutbox WHERE OutboxId = @Id;
            """))!, 80, 90);
        await SqlAsync(ready);
        var final = Assert.IsType<GraphOutboxClaim>(await store.ClaimAsync(tenant, "worker", lease));
        await SqlAsync("""
            UPDATE dbo.ExecutionGraphOutbox SET LeaseUntil = DATEADD(second, -1, SYSUTCDATETIME()) WHERE OutboxId = @Id;
            """);
        Assert.Null(await store.ClaimAsync(tenant, "worker", lease));
        var dead = Assert.Single(await operations.ListAsync(tenant, 1, default));
        Assert.Equal("LeaseExpired", dead.Reason);
        Assert.Equal(3, dead.TotalAttempts);
        Assert.False(await store.AcknowledgeAsync(tenant, id, final.LeaseToken));
        Assert.False(await operations.RequeueAsync(Guid.NewGuid(), id, dead.Token, "operator", default));
        Assert.True(await operations.RequeueAsync(tenant, id, dead.Token, "operator", default));
        Assert.False(await operations.RequeueAsync(tenant, id, dead.Token, "operator", default));
        var requeued = Assert.IsType<GraphOutboxClaim>(await store.ClaimAsync(tenant, "worker", lease));
        Assert.Equal(first.Message, requeued.Message);
        Assert.True(await store.AcknowledgeAsync(tenant, id, requeued.LeaseToken));
        Assert.Equal(0, await operations.PruneDeliveredAsync(tenant, 7, 1, "operator", default));
        await SqlAsync("""
            UPDATE dbo.ExecutionGraphOutbox SET DeliveredAt = DATEADD(day, -8, SYSUTCDATETIME()) WHERE OutboxId = @Id;
            """);
        Assert.Equal(1, await operations.PruneDeliveredAsync(tenant, 7, 1, "operator", default));
        Assert.Null(await SqlAsync("SELECT OutboxId FROM dbo.ExecutionGraphOutbox WHERE OutboxId = @Id;"));
        var audit = await new SqlServerAuditEventStore(connectionString).GetExecutionEventsAsync(tenant, id);
        Assert.Equal(new[] { "GraphOutboxRequeued", "GraphOutboxPruned" }, audit.Select(item => item.Name));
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
