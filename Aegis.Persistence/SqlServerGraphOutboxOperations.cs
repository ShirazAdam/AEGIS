using System.Data;
using Aegis.Audit;
using Microsoft.Data.SqlClient;

namespace Aegis.Persistence;

public sealed record GraphOutboxDeadLetter(Guid OutboxId, Guid Token, DateTimeOffset DeadLetteredAt, string Reason,
    long TotalAttempts, int AttemptsInCycle);

public sealed class SqlServerGraphOutboxOperations(string connectionString)
{
    public async ValueTask<IReadOnlyList<GraphOutboxDeadLetter>> ListAsync(Guid tenant, int limit, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(tenant, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 100);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = new SqlCommand("""
            SELECT TOP (@Limit) OutboxId, DeadLetterToken, DeadLetteredAt, DeadLetterReason, AttemptCount, AttemptsInCycle
            FROM dbo.ExecutionGraphOutbox WHERE TenantId = @Tenant AND DeadLetteredAt IS NOT NULL
            ORDER BY DeadLetteredAt, OutboxId;
            """, connection);
        command.Parameters.Add("@Limit", SqlDbType.Int).Value = limit;
        BindTenant(command, tenant);
        var result = new List<GraphOutboxDeadLetter>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            result.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetDateTimeOffset(2),
                reader.GetString(3), reader.GetInt64(4), reader.GetInt32(5)));
        }
        return result;
    }

    public async ValueTask<bool> RequeueAsync(Guid tenant, Guid outboxId, Guid deadLetterToken, string actor,
        CancellationToken token)
    {
        Validate(tenant, actor);
        ArgumentOutOfRangeException.ThrowIfEqual(outboxId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(deadLetterToken, Guid.Empty);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
        await using var command = new SqlCommand("""
            UPDATE dbo.ExecutionGraphOutbox
            SET DeadLetteredAt = NULL, DeadLetterToken = NULL, DeadLetterReason = NULL, AttemptsInCycle = 0,
                NextAttemptAt = SYSUTCDATETIME()
            OUTPUT deleted.DeadLetterReason
            WHERE TenantId = @Tenant AND OutboxId = @Outbox AND DeadLetterToken = @DeadLetter
              AND DeadLetteredAt IS NOT NULL AND DeliveredAt IS NULL AND LeaseToken IS NULL;
            """, connection, transaction);
        BindTenant(command, tenant);
        command.Parameters.Add("@Outbox", SqlDbType.UniqueIdentifier).Value = outboxId;
        command.Parameters.Add("@DeadLetter", SqlDbType.UniqueIdentifier).Value = deadLetterToken;
        if (await command.ExecuteScalarAsync(token) is not string reason)
        {
            return false;
        }
        await AppendAuditAsync(connection, transaction, tenant, outboxId, actor, "GraphOutboxRequeued",
            new() { ["reason"] = reason, ["deadLetterToken"] = deadLetterToken.ToString("D") }, token);
        await transaction.CommitAsync(token);
        return true;
    }

    public async ValueTask<int> PruneDeliveredAsync(Guid tenant, int minimumAgeDays, int batchSize, string actor,
        CancellationToken token)
    {
        Validate(tenant, actor);
        ArgumentOutOfRangeException.ThrowIfLessThan(minimumAgeDays, 7);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minimumAgeDays, 3650);
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(batchSize, 100);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
        await using var command = new SqlCommand("""
            ;WITH completed AS
            (
                SELECT TOP (@BatchSize) * FROM dbo.ExecutionGraphOutbox WITH (UPDLOCK)
                WHERE TenantId = @Tenant AND DeliveredAt <= DATEADD(day, -@MinimumAgeDays, SYSUTCDATETIME())
                  AND LeaseToken IS NULL AND DeadLetteredAt IS NULL
                ORDER BY DeliveredAt, OutboxId
            )
            DELETE completed OUTPUT deleted.OutboxId;
            """, connection, transaction);
        BindTenant(command, tenant);
        command.Parameters.Add("@MinimumAgeDays", SqlDbType.Int).Value = minimumAgeDays;
        command.Parameters.Add("@BatchSize", SqlDbType.Int).Value = batchSize;
        var removed = new List<Guid>();
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
            {
                removed.Add(reader.GetGuid(0));
            }
        }
        foreach (var id in removed)
        {
            await AppendAuditAsync(connection, transaction, tenant, id, actor, "GraphOutboxPruned", new(), token);
        }
        await transaction.CommitAsync(token);
        return removed.Count;
    }

    private static void BindTenant(SqlCommand command, Guid tenant) =>
        command.Parameters.Add("@Tenant", SqlDbType.UniqueIdentifier).Value = tenant;

    private static void Validate(Guid tenant, string actor)
    {
        if (tenant == Guid.Empty || string.IsNullOrWhiteSpace(actor) || actor.Length > 256)
        {
            throw new ArgumentException("An authenticated tenant and actor are required.");
        }
    }

    private static Task AppendAuditAsync(SqlConnection connection, SqlTransaction transaction,
        Guid tenant, Guid outboxId, string actor, string name, Dictionary<string, string> attributes, CancellationToken token) =>
        SqlServerGoalWorkStore.AppendAuditEventAsync(connection, transaction, AuditEvent.CreateObserved(
            Guid.NewGuid(), tenant, outboxId, AuditEventKind.Governance, name, actor, DateTimeOffset.UtcNow, attributes), token);
}
