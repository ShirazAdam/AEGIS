using System.Data;
using Aegis.Agents;
using Aegis.Audit;
using Aegis.Observability;
using Microsoft.Data.SqlClient;

namespace Aegis.Persistence;

public sealed class SqlServerProviderExecutionLedger(string connectionString) : IProviderExecutionLedger
{
    private readonly string _connectionString = new SqlConnectionStringBuilder(connectionString).ConnectionString;

    // Always lock goal work before its provider row, including during expiry recovery.
    private const string CheckWork = """
        DECLARE @GoalAttempt int, @RecoveryOnly bit = 0, @GoalUntil datetimeoffset(7);
        SELECT @GoalAttempt = Attempt, @RecoveryOnly = ProviderRecoveryOnly, @GoalUntil = LeaseUntil
        FROM dbo.ExecutionWorkItems WITH (UPDLOCK, HOLDLOCK)
        WHERE TenantId = @TenantId AND ExecutionId = @ExecutionId AND OperationId = @OperationId
          AND LeaseToken = @GoalLeaseToken AND Status = 'Dispatching';
        IF @GoalLeaseToken IS NOT NULL AND (@GoalAttempt IS NULL OR @GoalUntil <= SYSUTCDATETIME()) RETURN;
        IF @GoalLeaseToken IS NULL AND EXISTS (
            SELECT 1 FROM dbo.ExecutionWorkItems WITH (UPDLOCK, HOLDLOCK)
            WHERE TenantId = @TenantId AND ExecutionId = @ExecutionId AND OperationId = @OperationId)
            RETURN;

        """;

    public async ValueTask<ProviderExecutionClaim?> ClaimAsync(
        ProviderOperationKey key, string requestHash, bool canReconcile, Guid? goalLeaseToken,
        bool allowRejectedRetry = true,
        CancellationToken cancellationToken = default)
    {
        using var telemetry = OperationalTelemetry.Start("provider.ledger.claim");
        if (key.TenantId == Guid.Empty || key.ExecutionId == Guid.Empty || key.OperationId == Guid.Empty ||
            goalLeaseToken == Guid.Empty || !AuditEventIntegrity.IsHash(requestHash))
        {
            throw new ArgumentException("A scoped provider operation and SHA-256 request digest are required.");
        }

        var token = Guid.NewGuid();
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new SqlCommand(CheckWork + """
            DECLARE @Status varchar(16), @Hash char(64), @Supported bit, @Until datetimeoffset(7),
                    @PriorGoalAttempt int, @Lookup bit = 0;
            SELECT @Status = Status, @Hash = RequestHash, @Supported = CanReconcile,
                   @Until = LeaseUntil, @PriorGoalAttempt = GoalAttempt
            FROM dbo.ProviderExecutions WITH (UPDLOCK, HOLDLOCK)
            WHERE TenantId = @TenantId AND ExecutionId = @ExecutionId AND OperationId = @OperationId;

            IF EXISTS (
                SELECT 1 FROM dbo.ProviderOperationSeals
                WHERE TenantId = @TenantId AND ExecutionId = @ExecutionId AND OperationId = @OperationId)
                RETURN;

            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            IF @Until > @Now OR @GoalUntil <= @Now RETURN;
            IF @Status = 'Dispatching'
            BEGIN
                UPDATE dbo.ProviderExecutions
                SET Status = 'Uncertain', LeaseToken = NULL, LeaseUntil = NULL, UpdatedAt = @Now
                WHERE TenantId = @TenantId AND ExecutionId = @ExecutionId AND OperationId = @OperationId;
                SET @Status = 'Uncertain';
            END;

            IF @Status IS NULL
            BEGIN
                -- Legacy provider audit evidence is not permission to submit the operation again.
                IF @RecoveryOnly = 1 OR EXISTS (
                    SELECT 1 FROM dbo.ExecutionAuditEvents
                    WHERE TenantId = @TenantId AND ExecutionId = @ExecutionId
                      AND OperationId = @OperationId AND EventKind = @ProviderKind)
                    RETURN;
                INSERT dbo.ProviderExecutions
                    (TenantId, ExecutionId, OperationId, RequestHash, CanReconcile, GoalAttempt,
                     Status, Attempt, CallStarted, LeaseToken, LeaseUntil, UpdatedAt)
                VALUES
                    (@TenantId, @ExecutionId, @OperationId, @RequestHash, @CanReconcile, @GoalAttempt,
                     'NotStarted', 1, 0, @Token, COALESCE(@GoalUntil, DATEADD(MINUTE, 2, @Now)), @Now);
            END
            ELSE
            BEGIN
                IF @Hash COLLATE Latin1_General_100_BIN2 <> @RequestHash OR @Supported <> @CanReconcile
                   OR (@PriorGoalAttempt IS NULL AND @GoalAttempt IS NOT NULL)
                   OR (@PriorGoalAttempt IS NOT NULL AND (@GoalAttempt IS NULL OR @PriorGoalAttempt >= @GoalAttempt))
                    RETURN;
                IF @Status IN ('Uncertain', 'Completed') SET @Lookup = 1;
                IF (@Status = 'Rejected' AND @AllowRejectedRetry = 0)
                   OR (@Lookup = 1 AND @CanReconcile = 0)
                   OR (@Status = 'Completed' AND @RecoveryOnly = 0)
                   OR (@GoalAttempt IS NOT NULL AND @RecoveryOnly <> @Lookup)
                    RETURN;
                UPDATE dbo.ProviderExecutions
                SET Status = CASE WHEN @Lookup = 1 THEN Status ELSE 'NotStarted' END,
                    Attempt = Attempt + 1, GoalAttempt = @GoalAttempt, CallStarted = 0,
                    LeaseToken = @Token, LeaseUntil = COALESCE(@GoalUntil, DATEADD(MINUTE, 2, @Now)), UpdatedAt = @Now
                WHERE TenantId = @TenantId AND ExecutionId = @ExecutionId AND OperationId = @OperationId;
            END;
            SELECT Attempt, @Lookup, OutputHash FROM dbo.ProviderExecutions
            WHERE TenantId = @TenantId AND ExecutionId = @ExecutionId AND OperationId = @OperationId;
            """, connection, transaction);
        AddParameters(command, key, token, goalLeaseToken);
        command.Parameters.Add("@RequestHash", SqlDbType.Char, 64).Value = requestHash.ToUpperInvariant();
        command.Parameters.Add("@CanReconcile", SqlDbType.Bit).Value = canReconcile;
        command.Parameters.Add("@AllowRejectedRetry", SqlDbType.Bit).Value = allowRejectedRetry;
        command.Parameters.Add("@ProviderKind", SqlDbType.Int).Value = (int)AuditEventKind.Provider;
        ProviderExecutionClaim? claim = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                claim = new(key, token, goalLeaseToken, reader.GetInt32(0), reader.GetBoolean(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2));
            }
        }

        await transaction.CommitAsync(cancellationToken);
        telemetry.Complete(claim is null ? "refused" : claim.ReconciliationOnly ? "reconciliation" : "reserved");
        return claim;
    }

    public ValueTask<bool> MarkStartedAsync(ProviderExecutionClaim claim, CancellationToken cancellationToken = default) =>
        TransitionAsync(claim, null, null, cancellationToken);

    public ValueTask<bool> FinishAsync(
        ProviderExecutionClaim claim, ProviderExecutionOutcome outcome, string? outputHash,
        CancellationToken cancellationToken = default)
    {
        if (outcome is not (ProviderExecutionOutcome.Completed or ProviderExecutionOutcome.Rejected or
                ProviderExecutionOutcome.Uncertain) ||
            (outcome == ProviderExecutionOutcome.Completed ? !AuditEventIntegrity.IsHash(outputHash) : outputHash is not null) ||
            (claim.ReconciliationOnly && outcome == ProviderExecutionOutcome.Rejected))
        {
            throw new ArgumentException("Invalid provider terminal outcome or output digest.");
        }

        return TransitionAsync(claim, outcome, outputHash, cancellationToken);
    }

    private async ValueTask<bool> TransitionAsync(
        ProviderExecutionClaim claim, ProviderExecutionOutcome? outcome, string? outputHash,
        CancellationToken cancellationToken)
    {
        using var telemetry = OperationalTelemetry.Start("provider.ledger.transition");
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new SqlCommand(CheckWork + """
            UPDATE dbo.ProviderExecutions
            SET Status = CASE WHEN Status = 'Completed' THEN Status
                              WHEN @Outcome IS NOT NULL THEN @Outcome
                              WHEN @Lookup = 1 THEN 'Uncertain' ELSE 'Dispatching' END,
                CallStarted = 1, UpdatedAt = SYSUTCDATETIME(),
                OutputHash = COALESCE(OutputHash, @OutputHash),
                ConfirmedAttempt = CASE WHEN @Outcome = 'Completed' THEN Attempt ELSE ConfirmedAttempt END,
                LeaseToken = CASE WHEN @Outcome IS NULL THEN LeaseToken END,
                LeaseUntil = CASE WHEN @Outcome IS NULL THEN LeaseUntil END
            WHERE TenantId = @TenantId AND ExecutionId = @ExecutionId AND OperationId = @OperationId
              AND LeaseToken = @Token AND Attempt = @Attempt AND LeaseUntil > SYSUTCDATETIME()
              AND ((@GoalAttempt IS NULL AND GoalAttempt IS NULL) OR @GoalAttempt = GoalAttempt)
              AND ((@Outcome IS NULL AND CallStarted = 0) OR (@Outcome IS NOT NULL AND CallStarted = 1))
              AND ((@Lookup = 1 AND Status IN ('Uncertain', 'Completed') AND CanReconcile = 1)
                   OR (@Lookup = 0 AND Status = CASE WHEN @Outcome IS NULL THEN 'NotStarted' ELSE 'Dispatching' END))
              AND (OutputHash IS NULL OR @OutputHash IS NULL OR OutputHash = @OutputHash);
            SELECT @@ROWCOUNT;
            """, connection, transaction);
        AddParameters(command, claim.Key, claim.LeaseToken, claim.GoalLeaseToken);
        command.Parameters.Add("@Attempt", SqlDbType.Int).Value = claim.Attempt;
        command.Parameters.Add("@Lookup", SqlDbType.Bit).Value = claim.ReconciliationOnly;
        command.Parameters.Add("@Outcome", SqlDbType.VarChar, 16).Value = (object?)outcome?.ToString() ?? DBNull.Value;
        command.Parameters.Add("@OutputHash", SqlDbType.Char, 64).Value = (object?)outputHash?.ToUpperInvariant() ?? DBNull.Value;
        var updated = await command.ExecuteScalarAsync(cancellationToken) is 1;
        await transaction.CommitAsync(cancellationToken);
        telemetry.Complete(!updated ? "fenced" : outcome?.ToString() ??
            (claim.ReconciliationOnly ? "reconciliation" : "dispatching"));
        return updated;
    }

    private static void AddParameters(SqlCommand command, ProviderOperationKey key, Guid token, Guid? goalLeaseToken)
    {
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = key.TenantId;
        command.Parameters.Add("@ExecutionId", SqlDbType.UniqueIdentifier).Value = key.ExecutionId;
        command.Parameters.Add("@OperationId", SqlDbType.UniqueIdentifier).Value = key.OperationId;
        command.Parameters.Add("@Token", SqlDbType.UniqueIdentifier).Value = token;
        command.Parameters.Add("@GoalLeaseToken", SqlDbType.UniqueIdentifier).Value = (object?)goalLeaseToken ?? DBNull.Value;
    }
}
