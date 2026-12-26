using System.Data;
using Aegis.ExecutionGraph;
using Aegis.Observability;
using Microsoft.Data.SqlClient;

namespace Aegis.Persistence;

public sealed class SqlServerGraphOutboxStore : IGraphOutboxStore
{
    private readonly string _connectionString;
    private readonly int _maximumAttempts;
    private readonly int _retryCapSeconds;
    private readonly int _expiryRetrySeconds;

    // Avoid overflow and keep the delay bounded on every supported SQL Server version.
    private const string Backoff = """
        CAST(CASE WHEN @RetrySeconds * scale.Multiplier > @RetryCapSeconds THEN @RetryCapSeconds
                  ELSE @RetrySeconds * scale.Multiplier END AS int)
        """;
    private const string Scale = """
        CROSS APPLY (SELECT POWER(CAST(2 AS bigint),
            CASE WHEN o.AttemptsInCycle <= 1 THEN 0 WHEN o.AttemptsInCycle >= 7 THEN 6 ELSE o.AttemptsInCycle - 1 END)) scale(Multiplier)
        """;

    public SqlServerGraphOutboxStore(string connectionString, int maximumAttempts = 5, int retryCapSeconds = 3600,
        int expiryRetrySeconds = 30)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("A SQL Server connection string is required.", nameof(connectionString));
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumAttempts, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumAttempts, 20);
        ArgumentOutOfRangeException.ThrowIfLessThan(retryCapSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(retryCapSeconds, 604_800);
        ArgumentOutOfRangeException.ThrowIfNegative(expiryRetrySeconds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(expiryRetrySeconds, 604_800);

        _connectionString = new SqlConnectionStringBuilder(connectionString).ConnectionString;
        _maximumAttempts = maximumAttempts;
        _retryCapSeconds = retryCapSeconds;
        _expiryRetrySeconds = expiryRetrySeconds;
    }

    public async ValueTask<GraphOutboxClaim?> ClaimAsync(
        Guid tenantId, string owner, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
    {
        using var telemetry = OperationalTelemetry.Start("outbox.claim");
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
            $$"""
            -- Pooled sessions can retain SERIALIZABLE from earlier transactions; READPAST requires READ COMMITTED.
            SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
            DECLARE @Now datetimeoffset(7) = CAST(SYSUTCDATETIME() AS datetimeoffset(7));
            UPDATE TOP (100) dbo.ExecutionGraphOutbox WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK, ROWLOCK)
            SET DeadLetteredAt = @Now, DeadLetterToken = NEWID(),
                DeadLetterReason = CASE WHEN LeaseToken IS NULL THEN 'AttemptLimit' ELSE 'LeaseExpired' END,
                LeaseOwner = NULL, LeaseToken = NULL, LeaseUntil = NULL, NextAttemptAt = NULL
            WHERE TenantId = @TenantId AND DeliveredAt IS NULL AND DeadLetteredAt IS NULL
              AND AttemptsInCycle >= @MaximumAttempts AND (LeaseUntil IS NULL OR LeaseUntil <= @Now);

            ;WITH candidate AS
            (
                SELECT TOP (1) o.*
                FROM dbo.ExecutionGraphOutbox o WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK, ROWLOCK)
                {{Scale}}
                WHERE TenantId = @TenantId AND DeliveredAt IS NULL AND DeadLetteredAt IS NULL
                  AND AttemptsInCycle < @MaximumAttempts AND (NextAttemptAt IS NULL OR NextAttemptAt <= @Now)
                  AND (LeaseUntil IS NULL OR DATEADD(second, {{Backoff}}, LeaseUntil) <= @Now)
                ORDER BY OccurredAt, OutboxId
            )
            UPDATE candidate
            SET LeaseOwner = @Owner, LeaseToken = @LeaseToken,
                LeaseUntil = DATEADD(second, @LeaseSeconds, @Now),
                AttemptCount = AttemptCount + 1, AttemptsInCycle = AttemptsInCycle + 1
            OUTPUT inserted.OutboxId, inserted.TenantId, inserted.EventType, inserted.OccurredAt,
                   inserted.PayloadJson, inserted.LeaseToken, inserted.LeaseUntil;
            """, connection);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = tenantId;
        command.Parameters.Add("@Owner", SqlDbType.NVarChar, 128).Value = owner;
        command.Parameters.Add("@LeaseToken", SqlDbType.UniqueIdentifier).Value = token;
        command.Parameters.Add("@LeaseSeconds", SqlDbType.Int).Value = checked((int)Math.Ceiling(leaseDuration.TotalSeconds));
        BindRetryPolicy(command, _expiryRetrySeconds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            telemetry.Complete("empty");
            return null;
        }

        telemetry.Complete("leased");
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
        using var telemetry = OperationalTelemetry.Start("outbox.transition");
        if (tenantId == Guid.Empty || outboxId == Guid.Empty || leaseToken == Guid.Empty)
        {
            throw new ArgumentException("Tenant, outbox and lease identifiers are required.");
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $$"""
            DECLARE @Now datetimeoffset(7) = CAST(SYSUTCDATETIME() AS datetimeoffset(7));
            UPDATE o
            SET DeliveredAt = CASE WHEN @RetrySeconds IS NULL THEN @Now ELSE NULL END,
                NextAttemptAt = CASE WHEN @RetrySeconds IS NOT NULL AND AttemptsInCycle < @MaximumAttempts
                                     THEN DATEADD(second, {{Backoff}}, @Now) END,
                DeadLetteredAt = CASE WHEN @RetrySeconds IS NOT NULL AND AttemptsInCycle >= @MaximumAttempts THEN @Now END,
                DeadLetterToken = CASE WHEN @RetrySeconds IS NOT NULL AND AttemptsInCycle >= @MaximumAttempts THEN NEWID() END,
                DeadLetterReason = CASE WHEN @RetrySeconds IS NOT NULL AND AttemptsInCycle >= @MaximumAttempts THEN 'SinkFailure' END,
                LeaseOwner = NULL, LeaseToken = NULL, LeaseUntil = NULL
            OUTPUT CASE WHEN inserted.DeadLetteredAt IS NOT NULL THEN 'dead_letter'
                        WHEN inserted.DeliveredAt IS NOT NULL THEN 'acknowledged' ELSE 'retry' END
            FROM dbo.ExecutionGraphOutbox o
            {{Scale}}
            WHERE TenantId = @TenantId AND OutboxId = @OutboxId AND DeliveredAt IS NULL AND DeadLetteredAt IS NULL
              AND LeaseToken = @LeaseToken AND LeaseUntil > @Now;
            """, connection);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = tenantId;
        command.Parameters.Add("@OutboxId", SqlDbType.UniqueIdentifier).Value = outboxId;
        command.Parameters.Add("@LeaseToken", SqlDbType.UniqueIdentifier).Value = leaseToken;
        BindRetryPolicy(command, delay.HasValue ? checked((int)Math.Ceiling(delay.Value.TotalSeconds)) : null);
        var outcome = await command.ExecuteScalarAsync(cancellationToken) as string;
        telemetry.Complete(outcome ?? "fenced");
        return outcome is not null;
    }

    private void BindRetryPolicy(SqlCommand command, int? seconds)
    {
        command.Parameters.Add("@MaximumAttempts", SqlDbType.Int).Value = _maximumAttempts;
        command.Parameters.Add("@RetryCapSeconds", SqlDbType.Int).Value = _retryCapSeconds;
        command.Parameters.Add("@RetrySeconds", SqlDbType.Int).Value = (object?)seconds ?? DBNull.Value;
    }
}
