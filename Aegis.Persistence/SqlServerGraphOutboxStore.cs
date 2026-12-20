using System.Data;
using Aegis.ExecutionGraph;
using Microsoft.Data.SqlClient;

namespace Aegis.Persistence;

public sealed class SqlServerGraphOutboxStore : IGraphOutboxStore
{
    private readonly string _connectionString;

    public SqlServerGraphOutboxStore(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("A SQL Server connection string is required.", nameof(connectionString));
        }

        _connectionString = new SqlConnectionStringBuilder(connectionString).ConnectionString;
    }

    public async ValueTask<GraphOutboxClaim?> ClaimAsync(
        Guid tenantId, string owner, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
    {
        if (tenantId == Guid.Empty || string.IsNullOrWhiteSpace(owner) || owner.Length > 128)
        {
            throw new ArgumentException("A tenant and an owner of at most 128 characters are required.");
        }

        if (leaseDuration < TimeSpan.FromSeconds(1) || leaseDuration > TimeSpan.FromDays(7))
        {
            throw new ArgumentOutOfRangeException(nameof(leaseDuration));
        }

        var token = Guid.NewGuid();
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            DECLARE @Now datetimeoffset(7) = CAST(SYSUTCDATETIME() AS datetimeoffset(7));
            ;WITH candidate AS
            (
                SELECT TOP (1) *
                FROM dbo.ExecutionGraphOutbox WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK, ROWLOCK)
                WHERE TenantId = @TenantId AND DeliveredAt IS NULL
                  AND (NextAttemptAt IS NULL OR NextAttemptAt <= @Now)
                  AND (LeaseUntil IS NULL OR LeaseUntil <= @Now)
                ORDER BY OccurredAt, OutboxId
            )
            UPDATE candidate
            SET LeaseOwner = @Owner, LeaseToken = @LeaseToken,
                LeaseUntil = DATEADD(second, @LeaseSeconds, @Now),
                AttemptCount = AttemptCount + 1
            OUTPUT inserted.OutboxId, inserted.TenantId, inserted.EventType, inserted.OccurredAt,
                   inserted.PayloadJson, inserted.LeaseToken, inserted.LeaseUntil;
            """, connection);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = tenantId;
        command.Parameters.Add("@Owner", SqlDbType.NVarChar, 128).Value = owner;
        command.Parameters.Add("@LeaseToken", SqlDbType.UniqueIdentifier).Value = token;
        command.Parameters.Add("@LeaseSeconds", SqlDbType.Int).Value = checked((int)Math.Ceiling(leaseDuration.TotalSeconds));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new GraphOutboxClaim(
            new GraphOutboxMessage(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                reader.GetDateTimeOffset(3), reader.GetString(4)),
            reader.GetGuid(5), reader.GetDateTimeOffset(6));
    }

    public ValueTask<bool> AcknowledgeAsync(
        Guid tenantId, Guid outboxId, Guid leaseToken, CancellationToken cancellationToken = default) =>
        FinishAsync(tenantId, outboxId, leaseToken, null, cancellationToken);

    public ValueTask<bool> RetryAsync(
        Guid tenantId, Guid outboxId, Guid leaseToken, TimeSpan delay, CancellationToken cancellationToken = default)
    {
        if (delay < TimeSpan.Zero || delay > TimeSpan.FromDays(7))
        {
            throw new ArgumentOutOfRangeException(nameof(delay));
        }

        return FinishAsync(tenantId, outboxId, leaseToken, delay, cancellationToken);
    }

    private async ValueTask<bool> FinishAsync(
        Guid tenantId, Guid outboxId, Guid leaseToken, TimeSpan? delay, CancellationToken cancellationToken)
    {
        if (tenantId == Guid.Empty || outboxId == Guid.Empty || leaseToken == Guid.Empty)
        {
            throw new ArgumentException("Tenant, outbox and lease identifiers are required.");
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            DECLARE @Now datetimeoffset(7) = CAST(SYSUTCDATETIME() AS datetimeoffset(7));
            UPDATE dbo.ExecutionGraphOutbox
            SET DeliveredAt = CASE WHEN @RetrySeconds IS NULL THEN @Now ELSE NULL END,
                NextAttemptAt = CASE WHEN @RetrySeconds IS NULL THEN NULL ELSE DATEADD(second, @RetrySeconds, @Now) END,
                LeaseOwner = NULL, LeaseToken = NULL, LeaseUntil = NULL
            WHERE TenantId = @TenantId AND OutboxId = @OutboxId AND DeliveredAt IS NULL
              AND LeaseToken = @LeaseToken AND LeaseUntil > @Now;
            """, connection);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = tenantId;
        command.Parameters.Add("@OutboxId", SqlDbType.UniqueIdentifier).Value = outboxId;
        command.Parameters.Add("@LeaseToken", SqlDbType.UniqueIdentifier).Value = leaseToken;
        command.Parameters.Add("@RetrySeconds", SqlDbType.Int).Value = delay.HasValue
            ? checked((int)Math.Ceiling(delay.Value.TotalSeconds))
            : DBNull.Value;
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }
}
