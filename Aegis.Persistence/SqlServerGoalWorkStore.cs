using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aegis.Audit;
using Aegis.ExecutionGraph;
using Aegis.Observability;
using Aegis.Orchestration;
using Microsoft.Data.SqlClient;

namespace Aegis.Persistence;

public sealed class SqlServerGoalWorkStore : IGoalWorkStore
{
    private const int MaximumAttempts = 5;
    private readonly string _connectionString;

    public SqlServerGoalWorkStore(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("A SQL Server connection string is required.", nameof(connectionString));
        }

        _connectionString = new SqlConnectionStringBuilder(connectionString).ConnectionString;
    }

    public async ValueTask<GoalWorkItem> SubmitAsync(
        GoalSubmissionRecord submission,
        CancellationToken cancellationToken = default)
    {
        ValidateSubmission(submission);
        var goalNode = new ExecutionNode(
            submission.TenantId,
            submission.GoalId,
            ExecutionNodeType.Goal,
            submission.GoalText,
            submission.SubmittedAt,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["executionId"] = submission.ExecutionId.ToString("D"),
                ["status"] = "Created",
                ["contentSha256"] = submission.ContentSha256
            });
        var taskNode = new ExecutionNode(
            submission.TenantId,
            submission.TaskId,
            ExecutionNodeType.Task,
            "Process submitted goal",
            submission.SubmittedAt,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["executionId"] = submission.ExecutionId.ToString("D"),
                ["goalId"] = submission.GoalId.ToString("D"),
                ["status"] = "Created"
            });
        var relationship = new ExecutionRelationship(
            submission.TenantId,
            GoalSubmissionService.StableId(
                submission.TenantId,
                submission.OperationId,
                "task-depends-on-goal"),
            submission.TaskId,
            submission.GoalId,
            ExecutionRelationshipType.DependsOn,
            submission.SubmittedAt);

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        await AcquireLockAsync(
            connection,
            transaction,
            $"Aegis.GoalSubmission:{submission.TenantId:D}:{submission.OperationId:D}",
            cancellationToken);
        await SqlServerExecutionGraph.AcquireTenantWriteLockAsync(
            connection, transaction, submission.TenantId, cancellationToken);

        var existing = await FindByOperationAsync(
            connection,
            transaction,
            submission.TenantId,
            submission.OperationId,
            cancellationToken);
        if (existing is not null)
        {
            ValidateIdempotentRetry(submission, existing);
            await transaction.CommitAsync(cancellationToken);
            return existing;
        }

        await InsertNodeAsync(connection, transaction, goalNode, cancellationToken);
        await InsertNodeAsync(connection, transaction, taskNode, cancellationToken);
        await InsertRelationshipAsync(connection, transaction, relationship, cancellationToken);
        await SqlServerExecutionGraph.InsertDependencyClosureAsync(
            connection, transaction, relationship, cancellationToken);

        var goalEvent = new GoalEvent(submission.GoalId, "Submitted").ToAuditEvent(
            submission.TenantId,
            submission.ExecutionId,
            submission.ActorId,
            submission.SubmittedAt,
            submission.GoalId);
        await AppendAuditEventAsync(connection, transaction, goalEvent, cancellationToken);
        var taskEvent = new TaskEvent(submission.TaskId, "Created").ToAuditEvent(
            submission.TenantId,
            submission.ExecutionId,
            submission.ActorId,
            submission.SubmittedAt,
            GoalSubmissionService.StableId(
                submission.TenantId,
                submission.OperationId,
                "goal-task-created-audit"));
        await AppendAuditEventAsync(connection, transaction, taskEvent, cancellationToken);

        var graphPayload = JsonSerializer.Serialize(new
        {
            submission.ExecutionId,
            submission.OperationId,
            submission.GoalId,
            submission.TaskId,
            submission.ContentSha256
        });
        await InsertGraphAuditAsync(connection, transaction, submission, graphPayload, cancellationToken);
        await InsertGraphOutboxAsync(connection, transaction, submission, graphPayload, cancellationToken);
        await InsertWorkItemAsync(connection, transaction, submission, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new GoalWorkItem(
            GoalSubmissionService.StableId(submission.TenantId, submission.OperationId, "goal-work"),
            submission.TenantId,
            submission.ExecutionId,
            submission.OperationId,
            submission.GoalId,
            submission.TaskId,
            submission.SubjectId,
            submission.ActorId,
            submission.ContentSha256,
            submission.SubmittedAt,
            GoalWorkStatus.Pending,
            0,
            null,
            null,
            null,
            null);
    }

    public async ValueTask<GoalWorkItem?> ClaimNextAsync(
        string workerId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        using var telemetry = OperationalTelemetry.Start("goal.queue.claim");
        if (string.IsNullOrWhiteSpace(workerId) || workerId.Length > 128 ||
            workerId.Any(char.IsControl) ||
            leaseDuration < TimeSpan.FromSeconds(10) ||
            leaseDuration > TimeSpan.FromMinutes(10))
        {
            throw new ArgumentException("A bounded worker ID and a lease between 10 seconds and 10 minutes are required.");
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);

        await RecoverExpiredWorkAsync(connection, transaction, cancellationToken);

        GoalWorkItem? claimed = null;
        var leaseToken = Guid.NewGuid();
        await using (var claimCommand = new SqlCommand(
            """
            ;WITH candidate AS
            (
                SELECT TOP (1) *
                FROM dbo.ExecutionWorkItems WITH (UPDLOCK, READPAST, ROWLOCK)
                WHERE Status = 'Pending'
                  AND NextAttemptAt <= SYSUTCDATETIME()
                  AND Attempt < @MaximumAttempts
                ORDER BY SubmittedAt, WorkId
            )
            UPDATE candidate
            SET Status = 'Leased',
                Attempt = Attempt + 1,
                LeaseToken = @LeaseToken,
                LeaseOwner = @WorkerId,
                LeaseUntil = DATEADD(MILLISECOND, @LeaseMilliseconds, SYSUTCDATETIME())
            OUTPUT inserted.WorkId, inserted.TenantId, inserted.ExecutionId, inserted.OperationId,
                   inserted.GoalId, inserted.TaskId, inserted.SubjectId, inserted.ActorId,
                   inserted.ContentSha256, inserted.SubmittedAt, inserted.Status, inserted.Attempt,
                   inserted.LeaseToken, inserted.LeaseUntil, inserted.DispatchStartedAt,
                   inserted.LastErrorCode, inserted.ProviderRecoveryOnly;
            """,
            connection,
            transaction))
        {
            claimCommand.Parameters.Add("@MaximumAttempts", SqlDbType.Int).Value = MaximumAttempts;
            claimCommand.Parameters.Add("@LeaseToken", SqlDbType.UniqueIdentifier).Value = leaseToken;
            claimCommand.Parameters.Add("@WorkerId", SqlDbType.NVarChar, 128).Value = workerId;
            claimCommand.Parameters.Add("@LeaseMilliseconds", SqlDbType.Int).Value = (int)leaseDuration.TotalMilliseconds;
            await using var reader = await claimCommand.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                claimed = ReadWorkItem(reader);
            }
        }

        if (claimed is not null)
        {
            await AppendGoalStatusAsync(connection, transaction, claimed, "Leased", DateTimeOffset.UtcNow,
                GoalSubmissionService.StableId(claimed.TenantId, claimed.OperationId, $"lease-{claimed.Attempt}-audit"),
                cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        telemetry.Complete(claimed is null ? "empty" : "leased");
        return claimed;
    }

    public async ValueTask<GoalWorkItem?> GetAsync(
        Guid tenantId,
        Guid workId,
        CancellationToken cancellationToken = default)
    {
        if (tenantId == Guid.Empty || workId == Guid.Empty)
        {
            throw new ArgumentException("Tenant and work identifiers must not be empty.");
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT WorkId, TenantId, ExecutionId, OperationId, GoalId, TaskId, SubjectId, ActorId,
                   ContentSha256, SubmittedAt, Status, Attempt, LeaseToken, LeaseUntil,
                   DispatchStartedAt, LastErrorCode, ProviderRecoveryOnly
            FROM dbo.ExecutionWorkItems
            WHERE TenantId = @TenantId AND WorkId = @WorkId;
            """,
            connection);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = tenantId;
        command.Parameters.Add("@WorkId", SqlDbType.UniqueIdentifier).Value = workId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadWorkItem(reader) : null;
    }

    public async ValueTask<bool> MarkDispatchStartedAsync(
        Guid workId,
        Guid leaseToken,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);
        var work = await GetLeasedWorkAsync(connection, transaction, workId, leaseToken, "Leased", cancellationToken);
        if (work is null || work.DispatchStartedAt is not null)
        {
            return false;
        }

        await using var command = new SqlCommand(
            """
            UPDATE dbo.ExecutionWorkItems
            SET Status = 'Dispatching', DispatchStartedAt = SYSUTCDATETIME()
            WHERE WorkId = @WorkId AND LeaseToken = @LeaseToken AND Status = 'Leased'
              AND DispatchStartedAt IS NULL AND LeaseUntil > SYSUTCDATETIME();
            """,
            connection, transaction);
        command.Parameters.Add("@WorkId", SqlDbType.UniqueIdentifier).Value = workId;
        command.Parameters.Add("@LeaseToken", SqlDbType.UniqueIdentifier).Value = leaseToken;
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            return false;
        }

        await AppendGoalStatusAsync(connection, transaction, work,
            work.ProviderRecoveryOnly ? "ReconciliationStarted" : "DispatchStarted", DateTimeOffset.UtcNow,
            GoalSubmissionService.StableId(work.TenantId, work.OperationId, $"dispatch-{work.Attempt}-audit"),
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async ValueTask<bool> CompleteAsync(
        Guid workId,
        Guid leaseToken,
        string responseSha256,
        ProtectedGoalResponse response,
        string providerId,
        string modelId,
        CancellationToken cancellationToken = default) =>
        await CompleteWorkAsync(
            workId,
            leaseToken,
            responseSha256,
            response,
            providerId,
            modelId,
            cancellationToken);

    private async ValueTask<bool> CompleteWorkAsync(
        Guid workId,
        Guid leaseToken,
        string responseSha256,
        ProtectedGoalResponse response,
        string providerId,
        string modelId,
        CancellationToken cancellationToken)
    {
        if (!AuditEventIntegrity.IsHash(responseSha256))
        {
            throw new ArgumentException("A SHA-256 response digest is required.", nameof(responseSha256));
        }

        ArgumentNullException.ThrowIfNull(response);
        if (string.IsNullOrWhiteSpace(response.KeyId) || response.KeyId.Length > 64 ||
            response.Nonce.Length != 16 || response.Tag.Length != 24 ||
            response.Ciphertext.Length > 5_592_408)
        {
            throw new ArgumentException("The protected goal response envelope is invalid.", nameof(response));
        }

        ValidateProviderIdentifier(providerId, nameof(providerId), 64, allowSlash: false);
        ValidateProviderIdentifier(modelId, nameof(modelId), 191, allowSlash: true);
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var work = await GetLeasedWorkAsync(
            connection,
            transaction,
            workId,
            leaseToken,
            "Dispatching",
            cancellationToken);
        if (work is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        await using (var responseCommand = new SqlCommand(
            """
            INSERT INTO dbo.ExecutionGoalResponses
                (WorkId, TenantId, ExecutionId, ResponseSha256, KeyId, Nonce, Ciphertext, AuthenticationTag)
            VALUES
                (@WorkId, @TenantId, @ExecutionId, @ResponseSha256, @KeyId, @Nonce, @Ciphertext, @Tag);
            """, connection, transaction))
        {
            responseCommand.Parameters.Add("@WorkId", SqlDbType.UniqueIdentifier).Value = work.WorkId;
            responseCommand.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = work.TenantId;
            responseCommand.Parameters.Add("@ExecutionId", SqlDbType.UniqueIdentifier).Value = work.ExecutionId;
            responseCommand.Parameters.Add("@ResponseSha256", SqlDbType.VarChar, 64).Value = responseSha256;
            responseCommand.Parameters.Add("@KeyId", SqlDbType.VarChar, 64).Value = response.KeyId;
            responseCommand.Parameters.Add("@Nonce", SqlDbType.VarChar, 16).Value = response.Nonce;
            responseCommand.Parameters.Add("@Ciphertext", SqlDbType.VarChar, -1).Value = response.Ciphertext;
            responseCommand.Parameters.Add("@Tag", SqlDbType.VarChar, 24).Value = response.Tag;
            await responseCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        var completedAt = DateTimeOffset.UtcNow;
        await InsertTerminalGraphEvidenceAsync(
            connection,
            transaction,
            work,
            "Succeeded",
            null,
            responseSha256,
            providerId,
            modelId,
            completedAt,
            cancellationToken);
        await AppendGoalStatusAsync(
            connection,
            transaction,
            work,
            "Succeeded",
            completedAt,
            GoalSubmissionService.StableId(work.TenantId, work.OperationId, "goal-succeeded-audit"),
            cancellationToken);
        await using (var updateCommand = new SqlCommand(
            """
            UPDATE dbo.ExecutionWorkItems
            SET Status = 'Completed', CompletedAt = @CompletedAt,
                LeaseToken = NULL, LeaseOwner = NULL, LeaseUntil = NULL, LastErrorCode = NULL
            WHERE WorkId = @WorkId AND LeaseToken = @LeaseToken AND Status = 'Dispatching'
              AND LeaseUntil > SYSUTCDATETIME()
              AND EXISTS (
                  SELECT 1 FROM dbo.ProviderExecutions p
                  WHERE p.TenantId = ExecutionWorkItems.TenantId AND p.ExecutionId = ExecutionWorkItems.ExecutionId
                    AND p.OperationId = ExecutionWorkItems.OperationId AND p.GoalAttempt = ExecutionWorkItems.Attempt
                    AND p.Status = 'Completed' AND p.ConfirmedAttempt = p.Attempt
                    AND p.LeaseToken IS NULL AND p.OutputHash = @ResponseHash);
            """,
            connection,
            transaction))
        {
            updateCommand.Parameters.Add("@CompletedAt", SqlDbType.DateTimeOffset).Value = completedAt;
            updateCommand.Parameters.Add("@ResponseHash", SqlDbType.Char, 64).Value = responseSha256.ToUpperInvariant();
            updateCommand.Parameters.Add("@WorkId", SqlDbType.UniqueIdentifier).Value = workId;
            updateCommand.Parameters.Add("@LeaseToken", SqlDbType.UniqueIdentifier).Value = leaseToken;
            if (await updateCommand.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async ValueTask<StoredGoalResponse?> GetResponseAsync(
        Guid tenantId, Guid executionId, string subjectId, CancellationToken cancellationToken = default)
    {
        if (tenantId == Guid.Empty || executionId == Guid.Empty || string.IsNullOrWhiteSpace(subjectId) ||
            subjectId.Length > 256)
        {
            throw new ArgumentException("A tenant, execution and subject are required.");
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT r.WorkId, r.ExecutionId, r.ResponseSha256, r.KeyId, r.Nonce, r.Ciphertext, r.AuthenticationTag
            FROM dbo.ExecutionGoalResponses r
            INNER JOIN dbo.ExecutionWorkItems w ON w.WorkId = r.WorkId
                AND w.TenantId = r.TenantId AND w.ExecutionId = r.ExecutionId
            WHERE r.TenantId = @TenantId AND r.ExecutionId = @ExecutionId
                AND w.SubjectId COLLATE Latin1_General_100_BIN2 = @SubjectId COLLATE Latin1_General_100_BIN2
                AND DATALENGTH(w.SubjectId) = DATALENGTH(@SubjectId)
                AND w.Status = 'Completed';
            """, connection);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = tenantId;
        command.Parameters.Add("@ExecutionId", SqlDbType.UniqueIdentifier).Value = executionId;
        command.Parameters.Add("@SubjectId", SqlDbType.NVarChar, 256).Value = subjectId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var result = new StoredGoalResponse(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
            new ProtectedGoalResponse(reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6)));
        if (await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("Multiple responses exist for the same execution.");
        }

        return result;
    }

    public async ValueTask<bool> FailAsync(
        Guid workId,
        Guid leaseToken,
        string errorCode,
        bool uncertain,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(errorCode) || errorCode.Length > 128 ||
            errorCode.Any(character => !char.IsAsciiLetterOrDigit(character) &&
                                       character is not '.' and not '_' and not '-'))
        {
            throw new ArgumentException("A bounded error code is required.", nameof(errorCode));
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        var work = await GetLeasedWorkAsync(
            connection,
            transaction,
            workId,
            leaseToken,
            expectedStatus: null,
            cancellationToken);
        if (work is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        if (work.Status == GoalWorkStatus.Dispatching &&
            await TryScheduleProviderRecoveryAsync(connection, transaction, work, expired: false, cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return true;
        }

        var terminalStatus = uncertain || work.ProviderRecoveryOnly ? "Uncertain" : "Failed";
        var occurredAt = DateTimeOffset.UtcNow;
        await InsertTerminalGraphEvidenceAsync(
            connection,
            transaction,
            work,
            terminalStatus,
            errorCode,
            responseSha256: null,
            providerId: null,
            modelId: null,
            occurredAt,
            cancellationToken);
        await AppendGoalStatusAsync(
            connection,
            transaction,
            work,
            terminalStatus,
            occurredAt,
            GoalSubmissionService.StableId(
                work.TenantId,
                work.OperationId,
                $"goal-{terminalStatus.ToLowerInvariant()}-audit"),
            cancellationToken);
        await using (var updateCommand = new SqlCommand(
            """
            UPDATE dbo.ExecutionWorkItems
            SET Status = @Status, LastErrorCode = @ErrorCode,
                LeaseToken = NULL, LeaseOwner = NULL, LeaseUntil = NULL
            WHERE WorkId = @WorkId AND LeaseToken = @LeaseToken AND LeaseUntil > SYSUTCDATETIME()
              AND Status IN ('Leased', 'Dispatching');
            """,
            connection,
            transaction))
        {
            updateCommand.Parameters.Add("@Status", SqlDbType.VarChar, 16).Value = terminalStatus;
            updateCommand.Parameters.Add("@ErrorCode", SqlDbType.VarChar, 128).Value = errorCode;
            updateCommand.Parameters.Add("@WorkId", SqlDbType.UniqueIdentifier).Value = workId;
            updateCommand.Parameters.Add("@LeaseToken", SqlDbType.UniqueIdentifier).Value = leaseToken;
            if (await updateCommand.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async ValueTask<bool> ReleaseBeforeDispatchAsync(
        Guid workId,
        Guid leaseToken,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);
        var work = await GetLeasedWorkAsync(connection, transaction, workId, leaseToken, "Leased", cancellationToken);
        if (work is null || work.DispatchStartedAt is not null)
        {
            return false;
        }

        var terminal = work.Attempt >= MaximumAttempts;
        var terminalStatus = work.ProviderRecoveryOnly ? "Uncertain" : "Failed";
        var now = DateTimeOffset.UtcNow;
        if (terminal)
        {
            await InsertTerminalGraphEvidenceAsync(connection, transaction, work, terminalStatus, "AttemptLimitExceeded",
                null, null, null, now, cancellationToken);
        }

        await AppendGoalStatusAsync(connection, transaction, work, terminal ? terminalStatus : "RetryPending", now,
            GoalSubmissionService.StableId(work.TenantId, work.OperationId, $"release-{work.Attempt}-audit"),
            cancellationToken);
        await using var command = new SqlCommand(
            """
            UPDATE dbo.ExecutionWorkItems
            SET Status = CASE WHEN Attempt < @MaximumAttempts THEN 'Pending' ELSE @TerminalStatus END,
                NextAttemptAt = DATEADD(SECOND, @DelaySeconds, SYSUTCDATETIME()),
                LastErrorCode = CASE WHEN Attempt < @MaximumAttempts THEN LastErrorCode ELSE 'AttemptLimitExceeded' END,
                LeaseToken = NULL, LeaseOwner = NULL, LeaseUntil = NULL
            WHERE WorkId = @WorkId AND LeaseToken = @LeaseToken
              AND Status = 'Leased' AND DispatchStartedAt IS NULL AND LeaseUntil > SYSUTCDATETIME();
            """,
            connection, transaction);
        command.Parameters.Add("@WorkId", SqlDbType.UniqueIdentifier).Value = workId;
        command.Parameters.Add("@LeaseToken", SqlDbType.UniqueIdentifier).Value = leaseToken;
        command.Parameters.Add("@MaximumAttempts", SqlDbType.Int).Value = MaximumAttempts;
        command.Parameters.Add("@TerminalStatus", SqlDbType.VarChar, 16).Value = terminalStatus;
        command.Parameters.Add("@DelaySeconds", SqlDbType.Int).Value = RetryDelaySeconds(work.Attempt);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            return false;
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static async Task RecoverExpiredWorkAsync(
        SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        GoalWorkItem? work;
        await using (var command = new SqlCommand(
            """
            SELECT TOP (1) WorkId, TenantId, ExecutionId, OperationId, GoalId, TaskId, SubjectId, ActorId,
                   ContentSha256, SubmittedAt, Status, Attempt, LeaseToken, LeaseUntil,
                   DispatchStartedAt, LastErrorCode, ProviderRecoveryOnly
            FROM dbo.ExecutionWorkItems WITH (UPDLOCK, READPAST, ROWLOCK)
            WHERE Status IN ('Leased', 'Dispatching') AND LeaseUntil <= SYSUTCDATETIME()
            ORDER BY LeaseUntil, WorkId;
            """, connection, transaction))
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            work = await reader.ReadAsync(cancellationToken) ? ReadWorkItem(reader) : null;
        }

        if (work is null)
        {
            return;
        }

        var dispatched = work.DispatchStartedAt is not null;
        if (dispatched &&
            await TryScheduleProviderRecoveryAsync(connection, transaction, work, expired: true, cancellationToken))
        {
            return;
        }

        var terminal = dispatched || work.Attempt >= MaximumAttempts;
        var uncertain = dispatched || (terminal && work.ProviderRecoveryOnly);
        var status = uncertain ? "Uncertain" : terminal ? "Failed" : "RetryPending";
        var error = dispatched ? "LeaseExpiredAfterDispatchStart" : terminal ? "AttemptLimitExceeded" : null;
        var now = DateTimeOffset.UtcNow;
        if (terminal)
        {
            await InsertTerminalGraphEvidenceAsync(connection, transaction, work, status, error, null, null, null,
                now, cancellationToken);
        }

        await AppendGoalStatusAsync(connection, transaction, work, status, now,
            GoalSubmissionService.StableId(work.TenantId, work.OperationId, $"recovery-{work.Attempt}-audit"),
            cancellationToken);
        await using var update = new SqlCommand(
            """
            UPDATE dbo.ExecutionWorkItems
            SET Status = @Status, LastErrorCode = @ErrorCode,
                NextAttemptAt = CASE WHEN @RetryPending = 1
                    THEN DATEADD(SECOND, @DelaySeconds, SYSUTCDATETIME())
                    ELSE NextAttemptAt END,
                LeaseToken = NULL, LeaseOwner = NULL, LeaseUntil = NULL
            WHERE WorkId = @WorkId AND LeaseToken = @LeaseToken AND LeaseUntil <= SYSUTCDATETIME();
            """, connection, transaction);
        update.Parameters.Add("@Status", SqlDbType.VarChar, 16).Value = terminal ? status : "Pending";
        update.Parameters.Add("@ErrorCode", SqlDbType.VarChar, 128).Value = (object?)error ?? DBNull.Value;
        update.Parameters.Add("@RetryPending", SqlDbType.Bit).Value = !terminal;
        update.Parameters.Add("@DelaySeconds", SqlDbType.Int).Value = RetryDelaySeconds(work.Attempt);
        update.Parameters.Add("@WorkId", SqlDbType.UniqueIdentifier).Value = work.WorkId;
        update.Parameters.Add("@LeaseToken", SqlDbType.UniqueIdentifier).Value = work.LeaseToken!.Value;
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("The expired work lease changed during recovery.");
        }
    }

    private static async Task<bool> TryScheduleProviderRecoveryAsync(
        SqlConnection connection, SqlTransaction transaction, GoalWorkItem work, bool expired,
        CancellationToken cancellationToken)
    {
        // Retire this attempt's provider fence in the same transaction as the queue transition.
        // Never infer non-delivery from an absent row (including work started before migration).
        await using var command = new SqlCommand(
            """
            UPDATE p
            SET Status = CASE p.Status WHEN 'NotStarted' THEN 'Rejected'
                                       WHEN 'Dispatching' THEN 'Uncertain' ELSE p.Status END,
                LeaseToken = NULL, LeaseUntil = NULL, UpdatedAt = SYSUTCDATETIME()
            OUTPUT inserted.Status, inserted.CanReconcile
            FROM dbo.ProviderExecutions p
            JOIN dbo.ExecutionWorkItems w ON w.TenantId = p.TenantId AND w.ExecutionId = p.ExecutionId
                AND w.OperationId = p.OperationId AND w.Attempt = p.GoalAttempt
            WHERE w.WorkId = @WorkId AND w.Status = 'Dispatching' AND w.LeaseToken = @LeaseToken;
            """, connection, transaction);
        command.Parameters.Add("@WorkId", SqlDbType.UniqueIdentifier).Value = work.WorkId;
        command.Parameters.Add("@LeaseToken", SqlDbType.UniqueIdentifier).Value = work.LeaseToken;
        bool lookup;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken) || work.Attempt >= MaximumAttempts)
            {
                return false;
            }

            lookup = reader.GetString(0) != "Rejected";
            if (lookup && (!reader.GetBoolean(1) || (work.ProviderRecoveryOnly && !expired)))
            {
                return false;
            }
        }

        var status = lookup ? "ReconciliationPending" : "ProviderRejected";
        await AppendGoalStatusAsync(connection, transaction, work, status, DateTimeOffset.UtcNow,
            GoalSubmissionService.StableId(work.TenantId, work.OperationId, $"provider-recovery-{work.Attempt}-audit"),
            cancellationToken);
        await using var update = new SqlCommand(
            """
            UPDATE dbo.ExecutionWorkItems
            SET Status = 'Pending', ProviderRecoveryOnly = @Lookup, LastErrorCode = @Status,
                DispatchStartedAt = NULL, LeaseToken = NULL, LeaseOwner = NULL, LeaseUntil = NULL,
                NextAttemptAt = DATEADD(SECOND, @DelaySeconds, SYSUTCDATETIME())
            WHERE WorkId = @WorkId AND LeaseToken = @LeaseToken AND Status = 'Dispatching'
              AND ((@Expired = 1 AND LeaseUntil <= SYSUTCDATETIME()) OR (@Expired = 0 AND LeaseUntil > SYSUTCDATETIME()));
            """, connection, transaction);
        update.Parameters.Add("@WorkId", SqlDbType.UniqueIdentifier).Value = work.WorkId;
        update.Parameters.Add("@LeaseToken", SqlDbType.UniqueIdentifier).Value = work.LeaseToken;
        update.Parameters.Add("@Lookup", SqlDbType.Bit).Value = lookup;
        update.Parameters.Add("@Expired", SqlDbType.Bit).Value = expired;
        update.Parameters.Add("@Status", SqlDbType.VarChar, 128).Value = status;
        update.Parameters.Add("@DelaySeconds", SqlDbType.Int).Value = RetryDelaySeconds(work.Attempt);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("The goal work lease changed during provider recovery.");
        }

        return true;
    }

    private static async Task<GoalWorkItem?> FindByOperationAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid tenantId,
        Guid operationId,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT WorkId, TenantId, ExecutionId, OperationId, GoalId, TaskId, SubjectId, ActorId,
                   ContentSha256, SubmittedAt, Status, Attempt, LeaseToken, LeaseUntil,
                   DispatchStartedAt, LastErrorCode, ProviderRecoveryOnly
            FROM dbo.ExecutionWorkItems WITH (UPDLOCK, HOLDLOCK)
            WHERE TenantId = @TenantId AND OperationId = @OperationId;
            """,
            connection,
            transaction);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = tenantId;
        command.Parameters.Add("@OperationId", SqlDbType.UniqueIdentifier).Value = operationId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadWorkItem(reader) : null;
    }

    private static async Task<GoalWorkItem?> GetLeasedWorkAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid workId,
        Guid leaseToken,
        string? expectedStatus,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT WorkId, TenantId, ExecutionId, OperationId, GoalId, TaskId, SubjectId, ActorId,
                   ContentSha256, SubmittedAt, Status, Attempt, LeaseToken, LeaseUntil,
                   DispatchStartedAt, LastErrorCode, ProviderRecoveryOnly
            FROM dbo.ExecutionWorkItems WITH (UPDLOCK, HOLDLOCK)
            WHERE WorkId = @WorkId AND LeaseToken = @LeaseToken AND LeaseUntil > SYSUTCDATETIME()
              AND Status IN ('Leased', 'Dispatching')
              AND (@ExpectedStatus IS NULL OR Status = @ExpectedStatus);
            """,
            connection,
            transaction);
        command.Parameters.Add("@WorkId", SqlDbType.UniqueIdentifier).Value = workId;
        command.Parameters.Add("@LeaseToken", SqlDbType.UniqueIdentifier).Value = leaseToken;
        command.Parameters.Add("@ExpectedStatus", SqlDbType.VarChar, 16).Value =
            (object?)expectedStatus ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadWorkItem(reader) : null;
    }

    private static async Task InsertTerminalGraphEvidenceAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        GoalWorkItem work,
        string status,
        string? errorCode,
        string? responseSha256,
        string? providerId,
        string? modelId,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken)
    {
        var decisionId = GoalSubmissionService.StableId(
            work.TenantId,
            work.OperationId,
            $"goal-{status.ToLowerInvariant()}-decision");
        var decisionAttributes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["goalId"] = work.GoalId.ToString("D"),
            ["taskId"] = work.TaskId.ToString("D"),
            ["operationId"] = work.OperationId.ToString("D"),
            ["status"] = status
        };
        if (errorCode is not null)
        {
            decisionAttributes["errorCode"] = errorCode;
        }

        if (responseSha256 is not null)
        {
            decisionAttributes["responseSha256"] = responseSha256;
            decisionAttributes["providerId"] = providerId!;
            decisionAttributes["modelId"] = modelId!;
            var artifactId = GoalSubmissionService.StableId(
                work.TenantId,
                work.OperationId,
                "goal-output-artifact");
            var agentId = GoalSubmissionService.StableId(work.TenantId, work.OperationId, "goal-agent");
            await InsertNodeAsync(
                connection,
                transaction,
                new ExecutionNode(
                    work.TenantId,
                    artifactId,
                    ExecutionNodeType.Artifact,
                    "Goal response",
                    occurredAt,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["contentSha256"] = responseSha256,
                        ["goalId"] = work.GoalId.ToString("D"),
                        ["taskId"] = work.TaskId.ToString("D"),
                        ["providerId"] = providerId!,
                        ["modelId"] = modelId!
                    }),
                cancellationToken);
            await InsertRelationshipAsync(
                connection,
                transaction,
                new ExecutionRelationship(
                    work.TenantId,
                    GoalSubmissionService.StableId(work.TenantId, work.OperationId, "goal-output-generated-by-agent"),
                    artifactId,
                    agentId,
                    ExecutionRelationshipType.GeneratedBy,
                    occurredAt),
                cancellationToken);
        }

        await InsertNodeAsync(
            connection,
            transaction,
            new ExecutionNode(
                work.TenantId,
                decisionId,
                ExecutionNodeType.Decision,
                $"Goal work {status}",
                occurredAt,
                decisionAttributes),
            cancellationToken);
        await InsertRelationshipAsync(
            connection,
            transaction,
            new ExecutionRelationship(
                work.TenantId,
                GoalSubmissionService.StableId(
                    work.TenantId,
                    work.OperationId,
                    $"goal-{status.ToLowerInvariant()}-generated-by-goal"),
                decisionId,
                work.GoalId,
                ExecutionRelationshipType.GeneratedBy,
                occurredAt),
            cancellationToken);

        var payload = JsonSerializer.Serialize(new
        {
            work.ExecutionId,
            work.OperationId,
            work.GoalId,
            work.TaskId,
            status,
            errorCode,
            responseSha256,
            providerId,
            modelId
        });
        var eventId = GoalSubmissionService.StableId(
            work.TenantId,
            work.OperationId,
            $"goal-{status.ToLowerInvariant()}-graph-event");
        await using (var graphAudit = new SqlCommand(
            """
            INSERT INTO dbo.ExecutionGraphAuditEvents
                (EventId, TenantId, EntityKind, EntityId, EventType, OccurredAt, PayloadJson)
            VALUES
                (@EventId, @TenantId, N'Goal', @EntityId, @EventType, @OccurredAt, @PayloadJson);
            """,
            connection,
            transaction))
        {
            graphAudit.Parameters.Add("@EventId", SqlDbType.UniqueIdentifier).Value = eventId;
            graphAudit.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = work.TenantId;
            graphAudit.Parameters.Add("@EntityId", SqlDbType.UniqueIdentifier).Value = work.GoalId;
            graphAudit.Parameters.Add("@EventType", SqlDbType.NVarChar, 64).Value = $"Goal{status}";
            graphAudit.Parameters.Add("@OccurredAt", SqlDbType.DateTimeOffset).Value = occurredAt;
            graphAudit.Parameters.Add("@PayloadJson", SqlDbType.NVarChar, -1).Value = payload;
            await graphAudit.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var outbox = new SqlCommand(
            """
            INSERT INTO dbo.ExecutionGraphOutbox
                (OutboxId, TenantId, EventType, OccurredAt, PayloadJson)
            VALUES
                (@OutboxId, @TenantId, @EventType, @OccurredAt, @PayloadJson);
            """,
            connection,
            transaction);
        outbox.Parameters.Add("@OutboxId", SqlDbType.UniqueIdentifier).Value = GoalSubmissionService.StableId(
            work.TenantId,
            work.OperationId,
            $"goal-{status.ToLowerInvariant()}-outbox");
        outbox.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = work.TenantId;
        outbox.Parameters.Add("@EventType", SqlDbType.NVarChar, 64).Value = $"Goal{status}";
        outbox.Parameters.Add("@OccurredAt", SqlDbType.DateTimeOffset).Value = occurredAt;
        outbox.Parameters.Add("@PayloadJson", SqlDbType.NVarChar, -1).Value = payload;
        await outbox.ExecuteNonQueryAsync(cancellationToken);
    }

    private static Task AppendGoalStatusAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        GoalWorkItem work,
        string status,
        DateTimeOffset occurredAt,
        Guid eventId,
        CancellationToken cancellationToken)
    {
        var auditEvent = new GoalEvent(work.GoalId, status).ToAuditEvent(
            work.TenantId,
            work.ExecutionId,
            work.ActorId,
            occurredAt,
            eventId);
        return AppendAuditEventAsync(connection, transaction, auditEvent, cancellationToken);
    }

    private static async Task InsertNodeAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        ExecutionNode node,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.ExecutionGraphNodes
                (TenantId, NodeId, NodeType, Name, CreatedAt, AttributesJson)
            VALUES
                (@TenantId, @NodeId, @NodeType, @Name, @CreatedAt, @AttributesJson);
            """,
            connection,
            transaction);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = node.TenantId;
        command.Parameters.Add("@NodeId", SqlDbType.UniqueIdentifier).Value = node.Id;
        command.Parameters.Add("@NodeType", SqlDbType.Int).Value = (int)node.Type;
        command.Parameters.Add("@Name", SqlDbType.NVarChar, -1).Value = node.Name;
        command.Parameters.Add("@CreatedAt", SqlDbType.DateTimeOffset).Value = node.CreatedAt;
        command.Parameters.Add("@AttributesJson", SqlDbType.NVarChar, -1).Value =
            JsonSerializer.Serialize(node.Attributes);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await SqlServerExecutionGraph.InsertAuditAndOutboxAsync(
            connection, transaction, node.TenantId, "Node", node.Id, "NodeAdded", node, cancellationToken);
    }

    private static async Task InsertRelationshipAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        ExecutionRelationship relationship,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.ExecutionGraphRelationships
                (TenantId, RelationshipId, SourceNodeId, TargetNodeId, RelationshipType, CreatedAt, AttributesJson)
            VALUES
                (@TenantId, @RelationshipId, @SourceNodeId, @TargetNodeId, @RelationshipType, @CreatedAt, @AttributesJson);
            """,
            connection,
            transaction);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = relationship.TenantId;
        command.Parameters.Add("@RelationshipId", SqlDbType.UniqueIdentifier).Value = relationship.Id;
        command.Parameters.Add("@SourceNodeId", SqlDbType.UniqueIdentifier).Value = relationship.SourceId;
        command.Parameters.Add("@TargetNodeId", SqlDbType.UniqueIdentifier).Value = relationship.TargetId;
        command.Parameters.Add("@RelationshipType", SqlDbType.Int).Value = (int)relationship.Type;
        command.Parameters.Add("@CreatedAt", SqlDbType.DateTimeOffset).Value = relationship.CreatedAt;
        command.Parameters.Add("@AttributesJson", SqlDbType.NVarChar, -1).Value =
            JsonSerializer.Serialize(relationship.Attributes);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await SqlServerExecutionGraph.InsertAuditAndOutboxAsync(
            connection, transaction, relationship.TenantId, "Relationship", relationship.Id,
            "RelationshipAdded", relationship, cancellationToken);
    }

    public static async Task AppendAuditEventAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        AuditEvent auditEvent,
        CancellationToken cancellationToken)
    {
        await AcquireLockAsync(
            connection,
            transaction,
            $"Aegis.Audit:{auditEvent.TenantId:D}:{auditEvent.ExecutionId:D}",
            cancellationToken);
        long sequenceNumber;
        string previousHash;
        // The execution application lock serialises sequencing; a serializable range lock here would let
        // concurrent work transactions for neighbouring executions deadlock each other.
        await using (var latestCommand = new SqlCommand(
            """
            SELECT TOP (1) SequenceNumber, EventHash
            FROM dbo.ExecutionAuditEvents WITH (READCOMMITTEDLOCK)
            WHERE TenantId = @TenantId AND ExecutionId = @ExecutionId
            ORDER BY SequenceNumber DESC;
            """,
            connection,
            transaction))
        {
            latestCommand.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = auditEvent.TenantId;
            latestCommand.Parameters.Add("@ExecutionId", SqlDbType.UniqueIdentifier).Value = auditEvent.ExecutionId;
            await using var reader = await latestCommand.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                sequenceNumber = checked(reader.GetInt64(0) + 1);
                previousHash = reader.GetString(1);
            }
            else
            {
                sequenceNumber = 1;
                previousHash = AuditEventIntegrity.GenesisHash;
            }
        }

        var persisted = AuditEventIntegrity.PrepareForStorage(
            auditEvent,
            sequenceNumber,
            DateTimeOffset.UtcNow,
            previousHash);
        await using var insertCommand = new SqlCommand(
            """
            INSERT INTO dbo.ExecutionAuditEvents
                (TenantId, ExecutionId, SequenceNumber, EventId, EventKind, EventName,
                 ActorId, OperationId, Phase, OccurredAt, RecordedAt, AttributesJson,
                 PreviousHash, EventHash)
            VALUES
                (@TenantId, @ExecutionId, @SequenceNumber, @EventId, @EventKind, @EventName,
                 @ActorId, @OperationId, @Phase, @OccurredAt, @RecordedAt, @AttributesJson,
                 @PreviousHash, @EventHash);
            """,
            connection,
            transaction);
        insertCommand.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = persisted.TenantId;
        insertCommand.Parameters.Add("@ExecutionId", SqlDbType.UniqueIdentifier).Value = persisted.ExecutionId;
        insertCommand.Parameters.Add("@SequenceNumber", SqlDbType.BigInt).Value = persisted.SequenceNumber;
        insertCommand.Parameters.Add("@EventId", SqlDbType.UniqueIdentifier).Value = persisted.EventId;
        insertCommand.Parameters.Add("@EventKind", SqlDbType.Int).Value = (int)persisted.Kind;
        insertCommand.Parameters.Add("@EventName", SqlDbType.NVarChar, 128).Value = persisted.Name;
        insertCommand.Parameters.Add("@ActorId", SqlDbType.NVarChar, 256).Value = persisted.ActorId;
        insertCommand.Parameters.Add("@OperationId", SqlDbType.UniqueIdentifier).Value =
            (object?)persisted.OperationId ?? DBNull.Value;
        insertCommand.Parameters.Add("@Phase", SqlDbType.Int).Value = (int)persisted.Phase;
        insertCommand.Parameters.Add("@OccurredAt", SqlDbType.DateTimeOffset).Value = persisted.OccurredAt;
        insertCommand.Parameters.Add("@RecordedAt", SqlDbType.DateTimeOffset).Value = persisted.RecordedAt!.Value;
        insertCommand.Parameters.Add("@AttributesJson", SqlDbType.NVarChar, -1).Value =
            JsonSerializer.Serialize(persisted.Attributes);
        insertCommand.Parameters.Add("@PreviousHash", SqlDbType.VarChar, 64).Value = persisted.PreviousHash!;
        insertCommand.Parameters.Add("@EventHash", SqlDbType.VarChar, 64).Value = persisted.EventHash!;
        await insertCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertGraphAuditAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        GoalSubmissionRecord submission,
        string payload,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.ExecutionGraphAuditEvents
                (EventId, TenantId, EntityKind, EntityId, EventType, OccurredAt, PayloadJson)
            VALUES
                (@EventId, @TenantId, N'Goal', @EntityId, N'GoalSubmitted', @OccurredAt, @PayloadJson);
            """,
            connection,
            transaction);
        command.Parameters.Add("@EventId", SqlDbType.UniqueIdentifier).Value =
            GoalSubmissionService.StableId(submission.TenantId, submission.OperationId, "goal-submitted-event");
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = submission.TenantId;
        command.Parameters.Add("@EntityId", SqlDbType.UniqueIdentifier).Value = submission.GoalId;
        command.Parameters.Add("@OccurredAt", SqlDbType.DateTimeOffset).Value = submission.SubmittedAt;
        command.Parameters.Add("@PayloadJson", SqlDbType.NVarChar, -1).Value = payload;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertGraphOutboxAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        GoalSubmissionRecord submission,
        string payload,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.ExecutionGraphOutbox
                (OutboxId, TenantId, EventType, OccurredAt, PayloadJson)
            VALUES
                (@OutboxId, @TenantId, N'GoalSubmitted', @OccurredAt, @PayloadJson);
            """,
            connection,
            transaction);
        command.Parameters.Add("@OutboxId", SqlDbType.UniqueIdentifier).Value =
            GoalSubmissionService.StableId(submission.TenantId, submission.OperationId, "goal-outbox-event");
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = submission.TenantId;
        command.Parameters.Add("@OccurredAt", SqlDbType.DateTimeOffset).Value = submission.SubmittedAt;
        command.Parameters.Add("@PayloadJson", SqlDbType.NVarChar, -1).Value = payload;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertWorkItemAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        GoalSubmissionRecord submission,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            INSERT INTO dbo.ExecutionWorkItems
                (WorkId, TenantId, ExecutionId, OperationId, GoalId, TaskId, SubjectId, ActorId,
                 ContentSha256, SubmittedAt, Status, Attempt, NextAttemptAt)
            VALUES
                (@WorkId, @TenantId, @ExecutionId, @OperationId, @GoalId, @TaskId, @SubjectId, @ActorId,
                 @ContentSha256, @SubmittedAt, 'Pending', 0, @SubmittedAt);
            """,
            connection,
            transaction);
        command.Parameters.Add("@WorkId", SqlDbType.UniqueIdentifier).Value =
            GoalSubmissionService.StableId(submission.TenantId, submission.OperationId, "goal-work");
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = submission.TenantId;
        command.Parameters.Add("@ExecutionId", SqlDbType.UniqueIdentifier).Value = submission.ExecutionId;
        command.Parameters.Add("@OperationId", SqlDbType.UniqueIdentifier).Value = submission.OperationId;
        command.Parameters.Add("@GoalId", SqlDbType.UniqueIdentifier).Value = submission.GoalId;
        command.Parameters.Add("@TaskId", SqlDbType.UniqueIdentifier).Value = submission.TaskId;
        command.Parameters.Add("@SubjectId", SqlDbType.NVarChar, 256).Value = submission.SubjectId;
        command.Parameters.Add("@ActorId", SqlDbType.NVarChar, 256).Value = submission.ActorId;
        command.Parameters.Add("@ContentSha256", SqlDbType.VarChar, 64).Value = submission.ContentSha256;
        command.Parameters.Add("@SubmittedAt", SqlDbType.DateTimeOffset).Value = submission.SubmittedAt;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task AcquireLockAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string resource,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            DECLARE @LockResult int;
            EXEC @LockResult = sys.sp_getapplock
                @Resource = @Resource,
                @LockMode = 'Exclusive',
                @LockOwner = 'Transaction',
                @LockTimeout = 60000,
                @DbPrincipal = 'public';
            SELECT @LockResult;
            """,
            connection,
            transaction);
        command.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = resource;
        var result = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
        if (result < 0)
        {
            throw new InvalidOperationException($"Could not acquire SQL application lock '{resource}' (result {result}).");
        }
    }

    private static GoalWorkItem ReadWorkItem(SqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetGuid(2),
            reader.GetGuid(3),
            reader.GetGuid(4),
            reader.GetGuid(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetString(8),
            reader.GetFieldValue<DateTimeOffset>(9),
            Enum.Parse<GoalWorkStatus>(reader.GetString(10), ignoreCase: false),
            reader.GetInt32(11),
            reader.IsDBNull(12) ? null : reader.GetGuid(12),
            reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13),
            reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14),
            reader.IsDBNull(15) ? null : reader.GetString(15),
            reader.GetBoolean(16));

    private static int RetryDelaySeconds(int attempt) =>
        (int)Math.Clamp(Math.Max(attempt, 1) * 5L, 5, 300);

    private static void ValidateSubmission(GoalSubmissionRecord submission)
    {
        ArgumentNullException.ThrowIfNull(submission);
        if (submission.TenantId == Guid.Empty || submission.ExecutionId == Guid.Empty ||
            submission.OperationId == Guid.Empty || submission.GoalId == Guid.Empty ||
            submission.TaskId == Guid.Empty || submission.SubmittedAt == default ||
            string.IsNullOrWhiteSpace(submission.SubjectId) || submission.SubjectId.Length > 256 ||
            string.IsNullOrWhiteSpace(submission.ActorId) || submission.ActorId.Length > 256 ||
            string.IsNullOrWhiteSpace(submission.GoalText) || submission.GoalText.Length > 16_384 ||
            !AuditEventIntegrity.IsHash(submission.ContentSha256))
        {
            throw new ArgumentException("The goal submission is invalid or incomplete.", nameof(submission));
        }

        var contentSha256 = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(submission.GoalText)));
        if (!StringComparer.OrdinalIgnoreCase.Equals(contentSha256, submission.ContentSha256))
        {
            throw new ArgumentException(
                "The goal content digest does not match the submitted goal text.",
                nameof(submission));
        }
    }

    private static void ValidateProviderIdentifier(string value, string parameterName, int maximumLength, bool allowSlash)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximumLength ||
            value.Any(character => !char.IsAsciiLetterOrDigit(character) &&
                character is not '.' and not '_' and not '-' and not ':' && !(allowSlash && character == '/')))
        {
            throw new ArgumentException("A valid bounded identifier is required.", parameterName);
        }
    }

    private static void ValidateIdempotentRetry(
        GoalSubmissionRecord submission,
        GoalWorkItem existing)
    {
        if (existing.ExecutionId != submission.ExecutionId ||
            existing.GoalId != submission.GoalId ||
            existing.TaskId != submission.TaskId ||
            !StringComparer.Ordinal.Equals(existing.SubjectId, submission.SubjectId) ||
            !StringComparer.Ordinal.Equals(existing.ActorId, submission.ActorId) ||
            !StringComparer.OrdinalIgnoreCase.Equals(existing.ContentSha256, submission.ContentSha256))
        {
            throw new InvalidOperationException(
                "The idempotency key has already been used with a different tenant subject, execution or goal body.");
        }
    }
}
