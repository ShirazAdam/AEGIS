using System.Security.Cryptography;
using System.Text;
using Aegis.Agents;
using Aegis.Api;
using Aegis.Audit;
using Aegis.ExecutionGraph;
using Aegis.Orchestration;
using Aegis.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace Aegis.IntegrationTests;

[Collection(SqlServerExecutionGraphCollection.Name)]
public sealed class SqlServerGoalWorkTests
{
    [GoalWorkSqlServerFact]
    public async Task OperatorResolutionIsTenantScopedFencedAndAuditedOnce()
    {
        var connectionString = Environment.GetEnvironmentVariable("AEGIS_GOAL_TEST_SQLSERVER_CONNECTION_STRING")!;
        await new SqlServerExecutionGraphMigrator(connectionString).MigrateAsync();
        var key = new ProviderOperationKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var hash = new string('A', 64);
        var evidence = new string('C', 64);
        var ledger = new SqlServerProviderExecutionLedger(connectionString);
        var operation = new SqlServerProviderOperations(connectionString);
        var claim = Assert.IsType<ProviderExecutionClaim>(await ledger.ClaimAsync(key, hash, true, null));
        Assert.True(await ledger.MarkStartedAsync(claim));
        Assert.Equal(ProviderResolutionResult.Conflict, await operation.ResolveAsync(key,
            ProviderOperatorDisposition.ConfirmedNotExecuted, evidence, "operator", default));
        Assert.True(await ledger.FinishAsync(claim, ProviderExecutionOutcome.Uncertain, null));

        var lookup = Assert.IsType<ProviderExecutionClaim>(await ledger.ClaimAsync(key, hash, true, null));
        Assert.Equal(ProviderResolutionResult.Conflict, await operation.ResolveAsync(key,
            ProviderOperatorDisposition.ConfirmedNotExecuted, evidence, "operator", default));
        Assert.Null(await operation.InspectAsync(key with { TenantId = Guid.NewGuid() }, default));
        await ExpireProviderLeaseAsync(connectionString, lookup);

        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => operation.ResolveAsync(key,
            ProviderOperatorDisposition.ConfirmedNotExecuted, evidence, "operator", default).AsTask()));
        Assert.Single(results, x => x == ProviderResolutionResult.Recorded);
        Assert.Equal(2, results.Count(x => x == ProviderResolutionResult.AlreadyRecorded));
        Assert.Equal(ProviderResolutionResult.Conflict, await operation.ResolveAsync(key,
            ProviderOperatorDisposition.Abandoned, evidence, "operator", default));
        Assert.False(await ledger.MarkStartedAsync(lookup));
        Assert.Null(await ledger.ClaimAsync(key, hash, true, null));
        Assert.NotNull(await ledger.ClaimAsync(key with { OperationId = Guid.NewGuid() }, hash, true, null));
        Assert.Equal(evidence, (await operation.InspectAsync(key, default))!.EvidenceHash);
        var item = Assert.Single(await new SqlServerAuditEventStore(connectionString)
            .GetExecutionEventsAsync(key.TenantId, key.ExecutionId), x => x.Name == "ProviderOperatorResolution");
        Assert.Equal("operator", item.ActorId);
        Assert.Equal(evidence, item.Attributes["evidenceSha256"]);
    }

    [GoalWorkSqlServerFact]
    public async Task RetentionPrunesOnlyOldCompletionsAndTheSealBlocksReplay()
    {
        var connectionString = Environment.GetEnvironmentVariable("AEGIS_GOAL_TEST_SQLSERVER_CONNECTION_STRING")!;
        await new SqlServerExecutionGraphMigrator(connectionString).MigrateAsync();
        var ledger = new SqlServerProviderExecutionLedger(connectionString);
        var operations = new SqlServerProviderOperations(connectionString);
        var old = new ProviderOperationKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var young = old with { OperationId = Guid.NewGuid() };
        var parked = old with { OperationId = Guid.NewGuid() };
        var digest = new string('A', 64);
        foreach (var key in new[] { old, young, parked })
        {
            var claim = Assert.IsType<ProviderExecutionClaim>(await ledger.ClaimAsync(key, digest, true, null));
            Assert.True(await ledger.MarkStartedAsync(claim));
            Assert.True(key == parked
                ? await ledger.FinishAsync(claim, ProviderExecutionOutcome.Uncertain, null)
                : await ledger.FinishAsync(claim, ProviderExecutionOutcome.Completed, digest));
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var age = new SqlCommand("""
            UPDATE dbo.ProviderExecutions SET UpdatedAt = DATEADD(DAY, -31, SYSUTCDATETIME())
            WHERE TenantId = @tenant AND OperationId <> @young;
            """, connection);
        age.Parameters.AddWithValue("@tenant", old.TenantId);
        age.Parameters.AddWithValue("@young", young.OperationId);
        Assert.Equal(2, await age.ExecuteNonQueryAsync());
        Assert.Equal(1, await operations.PruneCompletedAsync(old.TenantId, 30, 1, "operator", default));
        Assert.Equal(0, await operations.PruneCompletedAsync(old.TenantId, 30, 1, "operator", default));
        Assert.NotNull(await operations.InspectAsync(parked, default));
        Assert.Null(await ledger.ClaimAsync(old, digest, true, null));
        var item = Assert.Single(await new SqlServerAuditEventStore(connectionString)
            .GetExecutionEventsAsync(old.TenantId, old.ExecutionId), x => x.Name == "ProviderLedgerPruned");
        Assert.Equal(digest, item.Attributes["outputSha256"]);
    }

    [GoalWorkSqlServerFact]
    public async Task CompletionPersistsEncryptedResponseAndRestrictsRetrieval()
    {
        var connectionString = Environment.GetEnvironmentVariable("AEGIS_GOAL_TEST_SQLSERVER_CONNECTION_STRING")!;
        await new SqlServerExecutionGraphMigrator(connectionString).MigrateAsync();
        var submission = CreateSubmission(Guid.NewGuid(), Guid.NewGuid());
        var store = new SqlServerGoalWorkStore(connectionString);
        var pending = await store.SubmitAsync(submission);
        var claimed = await store.ClaimNextAsync("response-test", TimeSpan.FromMinutes(2));
        Assert.Equal(pending.WorkId, claimed!.WorkId);
        var agentId = GoalSubmissionService.StableId(submission.TenantId, submission.OperationId, "goal-agent");
        await new SqlServerExecutionGraph(connectionString).AddNodeAsync(
            new ExecutionNode(submission.TenantId, agentId, ExecutionNodeType.Agent, "goal-worker", DateTimeOffset.UtcNow));
        Assert.True(await store.MarkDispatchStartedAsync(claimed.WorkId, claimed.LeaseToken!.Value));
        var protector = new GoalResponseProtector(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Aegis:GoalResponses:KeyId"] = "test-key",
                ["Aegis:GoalResponses:Key"] = Convert.ToBase64String(new byte[32])
            }).Build());
        const string text = "sensitive goal response";
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        var encrypted = protector.Protect(submission.TenantId, submission.ExecutionId, claimed.WorkId, text);
        Assert.False(await store.CompleteAsync(claimed.WorkId, claimed.LeaseToken.Value,
            digest, encrypted, "provider", "model"));
        await RecordProviderCompletionAsync(connectionString, claimed, digest);
        Assert.False(await store.CompleteAsync(claimed.WorkId, claimed.LeaseToken.Value,
            new string('B', 64), encrypted, "provider", "model"));
        Assert.True(await store.CompleteAsync(claimed.WorkId, claimed.LeaseToken.Value,
            digest, encrypted, "provider", "model"));

        var restarted = new SqlServerGoalWorkStore(connectionString);
        Assert.Null(await restarted.GetResponseAsync(Guid.NewGuid(), submission.ExecutionId, submission.SubjectId));
        Assert.Null(await restarted.GetResponseAsync(submission.TenantId, submission.ExecutionId, "SUBJECT"));
        var response = await restarted.GetResponseAsync(submission.TenantId, submission.ExecutionId, submission.SubjectId);
        Assert.NotNull(response);
        Assert.Equal(text, protector.Unprotect(submission.TenantId, submission.ExecutionId, response!.WorkId, response.Response));
        Assert.DoesNotContain(text, response.Response.Ciphertext);
        Assert.Equal(digest, response.ResponseSha256);
    }

    [GoalWorkSqlServerFact]
    public async Task ExpiredPreDispatchLeaseCanBeRedeliveredButOldTokenIsFenced()
    {
        var connectionString = Environment.GetEnvironmentVariable("AEGIS_GOAL_TEST_SQLSERVER_CONNECTION_STRING")!;
        await new SqlServerExecutionGraphMigrator(connectionString).MigrateAsync();
        var store = new SqlServerGoalWorkStore(connectionString);
        var submission = CreateSubmission(Guid.NewGuid(), Guid.NewGuid());
        var pending = await store.SubmitAsync(submission);
        var first = await store.ClaimNextAsync("first", TimeSpan.FromSeconds(10));
        Assert.Equal(pending.WorkId, first!.WorkId);
        await using (var connection = new SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var expire = new SqlCommand(
                "UPDATE dbo.ExecutionWorkItems SET LeaseUntil = DATEADD(SECOND, -1, SYSUTCDATETIME()) WHERE WorkId = @id",
                connection);
            expire.Parameters.AddWithValue("@id", first.WorkId);
            await expire.ExecuteNonQueryAsync();
        }

        var restartedStore = new SqlServerGoalWorkStore(connectionString);
        Assert.Null(await restartedStore.ClaimNextAsync("restart", TimeSpan.FromSeconds(10)));
        Assert.Equal(GoalWorkStatus.Pending, (await restartedStore.GetAsync(submission.TenantId, pending.WorkId))!.Status);
        await using (var makeDue = new SqlConnection(connectionString))
        {
            await makeDue.OpenAsync();
            await using var update = new SqlCommand(
                "UPDATE dbo.ExecutionWorkItems SET NextAttemptAt = DATEADD(SECOND, -1, SYSUTCDATETIME()) WHERE WorkId = @id",
                makeDue);
            update.Parameters.AddWithValue("@id", pending.WorkId);
            await update.ExecuteNonQueryAsync();
        }

        var second = await restartedStore.ClaimNextAsync("restart", TimeSpan.FromSeconds(10));
        Assert.NotNull(second);
        Assert.Equal(first.WorkId, second!.WorkId);
        Assert.Equal(first.Attempt + 1, second.Attempt);
        Assert.NotEqual(first.LeaseToken, second.LeaseToken);
        Assert.False(await store.MarkDispatchStartedAsync(first.WorkId, first.LeaseToken!.Value));
        Assert.True(await store.MarkDispatchStartedAsync(second.WorkId, second.LeaseToken!.Value));
        Assert.True(await store.FailAsync(second.WorkId, second.LeaseToken.Value, "TestFailure", false));
        var replay = await new ExecutionReplayService(new SqlServerAuditEventStore(connectionString))
            .ReplayAsync(submission.TenantId, submission.ExecutionId);
        Assert.True(replay.IntegrityVerified);
        Assert.Contains(replay.Events, item => item.Attributes.Values.Contains("RetryPending"));
        Assert.Contains(replay.Events, item => item.Attributes.Values.Contains("DispatchStarted"));
    }

    [GoalWorkSqlServerFact]
    public async Task CompletionAuditFailureRollsBackResponseAndAllowsRetry()
    {
        var connectionString = Environment.GetEnvironmentVariable("AEGIS_GOAL_TEST_SQLSERVER_CONNECTION_STRING")!;
        await new SqlServerExecutionGraphMigrator(connectionString).MigrateAsync();
        var submission = CreateSubmission(Guid.NewGuid(), Guid.NewGuid());
        var store = new SqlServerGoalWorkStore(connectionString);
        var pending = await store.SubmitAsync(submission);
        var claimed = await store.ClaimNextAsync("audit-failure", TimeSpan.FromMinutes(2));
        Assert.Equal(pending.WorkId, claimed!.WorkId);
        await new SqlServerExecutionGraph(connectionString).AddNodeAsync(new ExecutionNode(
            submission.TenantId, GoalSubmissionService.StableId(submission.TenantId, submission.OperationId, "goal-agent"),
            ExecutionNodeType.Agent, "goal-worker", DateTimeOffset.UtcNow));
        Assert.True(await store.MarkDispatchStartedAsync(claimed.WorkId, claimed.LeaseToken!.Value));
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("response")));
        await RecordProviderCompletionAsync(connectionString, claimed, digest);
        var protector = new GoalResponseProtector(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Aegis:GoalResponses:KeyId"] = "test-key",
                ["Aegis:GoalResponses:Key"] = Convert.ToBase64String(new byte[32])
            }).Build());
        var encrypted = protector.Protect(submission.TenantId, submission.ExecutionId, claimed.WorkId, "response");
        var eventId = GoalSubmissionService.StableId(submission.TenantId, submission.OperationId, "goal-succeeded-audit");
        var trigger = $"TR_AegisCompletionAuditFailure_{Guid.NewGuid():N}";
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var create = new SqlCommand($"""
            CREATE TRIGGER dbo.{trigger} ON dbo.ExecutionAuditEvents AFTER INSERT AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM inserted WHERE EventId = '{eventId:D}')
                    THROW 51020, 'Injected completion audit failure.', 1;
            END;
            """, connection))
        {
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            await Assert.ThrowsAsync<SqlException>(async () =>
                await store.CompleteAsync(claimed.WorkId, claimed.LeaseToken.Value, digest, encrypted, "provider", "model"));
            Assert.Null(await store.GetResponseAsync(submission.TenantId, submission.ExecutionId, submission.SubjectId));
            Assert.Equal(GoalWorkStatus.Dispatching, (await store.GetAsync(submission.TenantId, claimed.WorkId))!.Status);
        }
        finally
        {
            await using var drop = new SqlCommand($"DROP TRIGGER IF EXISTS dbo.{trigger};", connection);
            await drop.ExecuteNonQueryAsync();
        }

        Assert.True(await store.CompleteAsync(claimed.WorkId, claimed.LeaseToken.Value, digest, encrypted, "provider", "model"));
        Assert.NotNull(await store.GetResponseAsync(submission.TenantId, submission.ExecutionId, submission.SubjectId));
    }

    [GoalWorkSqlServerFact]
    public async Task LeaseAuditFailureDoesNotClaimWork()
    {
        var connectionString = Environment.GetEnvironmentVariable("AEGIS_GOAL_TEST_SQLSERVER_CONNECTION_STRING")!;
        await new SqlServerExecutionGraphMigrator(connectionString).MigrateAsync();
        var store = new SqlServerGoalWorkStore(connectionString);
        var submission = CreateSubmission(Guid.NewGuid(), Guid.NewGuid());
        var pending = await store.SubmitAsync(submission);
        var eventId = GoalSubmissionService.StableId(submission.TenantId, submission.OperationId, "lease-1-audit");
        var trigger = $"TR_AegisLeaseAuditFailure_{Guid.NewGuid():N}";
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var create = new SqlCommand($"""
            CREATE TRIGGER dbo.{trigger} ON dbo.ExecutionAuditEvents AFTER INSERT AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM inserted WHERE EventId = '{eventId:D}')
                    THROW 51020, 'Injected lease audit failure.', 1;
            END;
            """, connection))
        {
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            await Assert.ThrowsAsync<SqlException>(async () =>
                await store.ClaimNextAsync("lease-failure", TimeSpan.FromSeconds(10)));
            var unchanged = await store.GetAsync(submission.TenantId, pending.WorkId);
            Assert.Equal(GoalWorkStatus.Pending, unchanged!.Status);
            Assert.Equal(0, unchanged.Attempt);
        }
        finally
        {
            await using var drop = new SqlCommand($"DROP TRIGGER IF EXISTS dbo.{trigger};", connection);
            await drop.ExecuteNonQueryAsync();
        }

        var claimed = await store.ClaimNextAsync("lease-retry", TimeSpan.FromSeconds(10));
        Assert.Equal(pending.WorkId, claimed!.WorkId);
        Assert.True(await store.FailAsync(claimed.WorkId, claimed.LeaseToken!.Value, "TestFailure", false));
    }

    [GoalWorkSqlServerFact]
    public async Task AuditFailureRollsBackGoalAndWork()
    {
        var connectionString = Environment.GetEnvironmentVariable("AEGIS_GOAL_TEST_SQLSERVER_CONNECTION_STRING")!;
        await new SqlServerExecutionGraphMigrator(connectionString).MigrateAsync();
        var submission = CreateSubmission(Guid.NewGuid(), Guid.NewGuid());
        var trigger = $"TR_AegisGoalAuditFailure_{Guid.NewGuid():N}";
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var create = new SqlCommand($"""
            CREATE TRIGGER dbo.{trigger} ON dbo.ExecutionAuditEvents AFTER INSERT AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM inserted WHERE TenantId = '{submission.TenantId:D}')
                    THROW 51020, 'Injected audit failure.', 1;
            END;
            """, connection))
        {
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            await Assert.ThrowsAsync<SqlException>(async () =>
                await new SqlServerGoalWorkStore(connectionString).SubmitAsync(submission));
            Assert.Null(await new SqlServerExecutionGraph(connectionString)
                .GetNodeAsync(submission.TenantId, submission.GoalId));
            var workId = GoalSubmissionService.StableId(submission.TenantId, submission.OperationId, "goal-work");
            Assert.Null(await new SqlServerGoalWorkStore(connectionString).GetAsync(submission.TenantId, workId));
        }
        finally
        {
            await using var drop = new SqlCommand($"DROP TRIGGER IF EXISTS dbo.{trigger};", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [GoalWorkSqlServerFact]
    public async Task SubmissionIsIdempotentTenantScopedAndMaintainsDependencyClosure()
    {
        var connectionString = Environment.GetEnvironmentVariable("AEGIS_GOAL_TEST_SQLSERVER_CONNECTION_STRING")!;
        await new SqlServerExecutionGraphMigrator(connectionString).MigrateAsync();
        var store = new SqlServerGoalWorkStore(connectionString);
        var tenant = Guid.NewGuid();
        var operation = Guid.NewGuid();
        var submission = CreateSubmission(tenant, operation);
        var attempts = await Task.WhenAll(Enumerable.Range(0, 3)
            .Select(_ => store.SubmitAsync(submission).AsTask()));
        Assert.All(attempts, item => Assert.Equal(attempts[0].WorkId, item.WorkId));
        var other = await store.SubmitAsync(
            CreateSubmission(Guid.NewGuid(), operation));
        Assert.NotEqual(attempts[0].WorkId, other.WorkId);
        Assert.Null(await store.GetAsync(other.TenantId, attempts[0].WorkId));

        var graph = new SqlServerExecutionGraph(connectionString);
        await Assert.ThrowsAsync<InvalidOperationException>(() => graph.AddRelationshipAsync(
            new ExecutionRelationship(tenant, Guid.NewGuid(), submission.GoalId, submission.TaskId,
                ExecutionRelationshipType.DependsOn, DateTimeOffset.UtcNow)));
        var replay = await new ExecutionReplayService(new SqlServerAuditEventStore(connectionString))
            .ReplayAsync(tenant, operation);
        Assert.True(replay.IntegrityVerified);
        Assert.Equal(2, replay.Events.Count);
        var outstanding = new HashSet<Guid> { attempts[0].WorkId, other.WorkId };
        for (var index = 0; index < 2; index++)
        {
            var claimed = await store.ClaimNextAsync("idempotency-cleanup", TimeSpan.FromSeconds(10));
            Assert.NotNull(claimed);
            Assert.True(outstanding.Remove(claimed!.WorkId));
            Assert.True(await store.FailAsync(
                claimed.WorkId,
                claimed.LeaseToken!.Value,
                "TestCleanup",
                uncertain: false));
        }
    }

    [GoalWorkSqlServerFact]
    public async Task ExpiredDispatchIsNotRedeliveredAndIsRecordedAsUncertain()
    {
        var connectionString = Environment.GetEnvironmentVariable("AEGIS_GOAL_TEST_SQLSERVER_CONNECTION_STRING")!;
        await new SqlServerExecutionGraphMigrator(connectionString).MigrateAsync();
        var store = new SqlServerGoalWorkStore(connectionString);
        var submission = CreateSubmission(Guid.NewGuid(), Guid.NewGuid());
        var pending = await store.SubmitAsync(submission);
        var claimed = await store.ClaimNextAsync("test-worker", TimeSpan.FromSeconds(10));
        Assert.NotNull(claimed);
        Assert.Equal(pending.WorkId, claimed!.WorkId);
        Assert.True(await store.MarkDispatchStartedAsync(claimed.WorkId, claimed.LeaseToken!.Value));
        await using (var connection = new SqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = new SqlCommand(
                "UPDATE dbo.ExecutionWorkItems SET LeaseUntil = DATEADD(SECOND, -1, SYSUTCDATETIME()) WHERE WorkId = @id",
                connection);
            command.Parameters.AddWithValue("@id", claimed.WorkId);
            await command.ExecuteNonQueryAsync();
        }

        await new SqlServerGoalWorkStore(connectionString).ClaimNextAsync("restarted-worker", TimeSpan.FromSeconds(10));
        var recovered = await store.GetAsync(submission.TenantId, claimed.WorkId);
        Assert.Equal(GoalWorkStatus.Uncertain, recovered!.Status);
        Assert.False(await store.CompleteAsync(claimed.WorkId, claimed.LeaseToken.Value,
            new string('A', 64), new ProtectedGoalResponse("key", "AAAAAAAAAAAAAAAA", "", "AAAAAAAAAAAAAAAAAAAAAA=="), "provider", "model"));
        var replay = await new ExecutionReplayService(new SqlServerAuditEventStore(connectionString))
            .ReplayAsync(submission.TenantId, submission.ExecutionId);
        Assert.True(replay.IntegrityVerified);
        Assert.Contains(replay.Events, item => item.Attributes.Values.Contains("Uncertain"));
    }

    [GoalWorkSqlServerFact]
    public async Task ConcurrentProviderClaimsAreScopedAndExpiryFencesBothDispatchAndReconciliation()
    {
        var connectionString = Environment.GetEnvironmentVariable("AEGIS_GOAL_TEST_SQLSERVER_CONNECTION_STRING")!;
        await new SqlServerExecutionGraphMigrator(connectionString).MigrateAsync();
        var key = new ProviderOperationKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var hash = new string('A', 64);
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            new SqlServerProviderExecutionLedger(connectionString).ClaimAsync(key, hash, true, null).AsTask()));
        var first = Assert.Single(results.OfType<ProviderExecutionClaim>());
        var ledger = new SqlServerProviderExecutionLedger(connectionString);
        Assert.NotNull(await ledger.ClaimAsync(key with { TenantId = Guid.NewGuid() }, hash, true, null));
        Assert.NotNull(await ledger.ClaimAsync(key with { ExecutionId = Guid.NewGuid() }, hash, true, null));

        await ExpireProviderLeaseAsync(connectionString, first);
        Assert.False(await ledger.MarkStartedAsync(first));
        var replacement = Assert.IsType<ProviderExecutionClaim>(await ledger.ClaimAsync(key, hash, true, null));
        Assert.False(replacement.ReconciliationOnly);
        Assert.NotEqual(first.LeaseToken, replacement.LeaseToken);
        Assert.False(await ledger.MarkStartedAsync(first));
        Assert.True(await ledger.MarkStartedAsync(replacement));
        Assert.False(await ledger.MarkStartedAsync(replacement));
        await ExpireProviderLeaseAsync(connectionString, replacement);
        Assert.Null(await ledger.ClaimAsync(key, new string('B', 64), true, null));
        Assert.Null(await ledger.ClaimAsync(key, hash, false, null));
        var lookup = Assert.IsType<ProviderExecutionClaim>(await ledger.ClaimAsync(key, hash, true, null));
        Assert.True(lookup.ReconciliationOnly);
        Assert.False(await ledger.FinishAsync(replacement, ProviderExecutionOutcome.Rejected, null));
        Assert.Null(await ledger.ClaimAsync(key, hash, true, null));
        Assert.True(await ledger.MarkStartedAsync(lookup));
        Assert.False(await ledger.FinishAsync(lookup with { ReconciliationOnly = false }, ProviderExecutionOutcome.Rejected, null));
        Assert.True(await ledger.FinishAsync(lookup, ProviderExecutionOutcome.Completed, hash));
        Assert.False(await ledger.FinishAsync(lookup, ProviderExecutionOutcome.Uncertain, null));
        Assert.Null(await ledger.ClaimAsync(key, hash, true, null));
    }

    [GoalWorkSqlServerFact]
    public async Task OnlyConfirmedNonDeliveryPermitsAnIdenticalRetryAndNeverAReplayOfAFallbackRoute()
    {
        var connectionString = Environment.GetEnvironmentVariable("AEGIS_GOAL_TEST_SQLSERVER_CONNECTION_STRING")!;
        await new SqlServerExecutionGraphMigrator(connectionString).MigrateAsync();
        var key = new ProviderOperationKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var hash = new string('A', 64);
        var ledger = new SqlServerProviderExecutionLedger(connectionString);
        var first = Assert.IsType<ProviderExecutionClaim>(await ledger.ClaimAsync(key, hash, false, null));
        Assert.False(await ledger.FinishAsync(first, ProviderExecutionOutcome.Rejected, null));
        Assert.True(await ledger.MarkStartedAsync(first));
        Assert.True(await ledger.FinishAsync(first, ProviderExecutionOutcome.Rejected, null));
        Assert.Null(await ledger.ClaimAsync(key, new string('B', 64), false, null));
        Assert.Null(await ledger.ClaimAsync(key, hash, false, null, allowRejectedRetry: false));
        var restarted = new SqlServerProviderExecutionLedger(connectionString);
        var retry = Assert.IsType<ProviderExecutionClaim>(await restarted.ClaimAsync(key, hash, false, null));
        Assert.False(retry.ReconciliationOnly);
        Assert.True(await restarted.MarkStartedAsync(retry));
        await ExpireProviderLeaseAsync(connectionString, retry);
        Assert.Null(await restarted.ClaimAsync(key, hash, false, null));
        Assert.Null(await restarted.ClaimAsync(key, hash, true, null));
        Assert.False(await ledger.FinishAsync(retry, ProviderExecutionOutcome.Completed, hash));
    }

    [GoalWorkSqlServerFact]
    public async Task CrashBeforeGoalCommitPinsCompletedDigestAndFailedLookupCannotPublishIt()
    {
        var connectionString = Environment.GetEnvironmentVariable("AEGIS_GOAL_TEST_SQLSERVER_CONNECTION_STRING")!;
        await new SqlServerExecutionGraphMigrator(connectionString).MigrateAsync();
        var store = new SqlServerGoalWorkStore(connectionString);
        var submission = CreateSubmission(Guid.NewGuid(), Guid.NewGuid());
        var work = await store.SubmitAsync(submission);
        await new SqlServerExecutionGraph(connectionString).AddNodeAsync(new ExecutionNode(
            work.TenantId, GoalSubmissionService.StableId(work.TenantId, work.OperationId, "goal-agent"),
            ExecutionNodeType.Agent, "goal-worker", DateTimeOffset.UtcNow));
        var first = Assert.IsType<GoalWorkItem>(await store.ClaimNextAsync("first", TimeSpan.FromMinutes(2)));
        Assert.Equal(work.WorkId, first.WorkId);
        Assert.True(await store.MarkDispatchStartedAsync(first.WorkId, first.LeaseToken!.Value));
        var key = new ProviderOperationKey(work.TenantId, work.ExecutionId, work.OperationId);
        var ledger = new SqlServerProviderExecutionLedger(connectionString);
        var claim = Assert.IsType<ProviderExecutionClaim>(
            await ledger.ClaimAsync(key, work.ContentSha256, true, first.LeaseToken));
        Assert.True(await ledger.MarkStartedAsync(claim));
        var hash = new string('A', 64);
        Assert.True(await ledger.FinishAsync(claim, ProviderExecutionOutcome.Completed, hash));

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var expire = new SqlCommand("""
            UPDATE dbo.ExecutionWorkItems SET LeaseUntil = DATEADD(SECOND, -1, SYSUTCDATETIME()) WHERE WorkId = @id;
            """, connection);
        expire.Parameters.AddWithValue("@id", work.WorkId);
        Assert.Equal(1, await expire.ExecuteNonQueryAsync());
        Assert.Null(await store.ClaimNextAsync("recover", TimeSpan.FromMinutes(2)));
        await using var due = new SqlCommand("""
            UPDATE dbo.ExecutionWorkItems SET NextAttemptAt = DATEADD(SECOND, -1, SYSUTCDATETIME())
            WHERE WorkId = @id AND ProviderRecoveryOnly = 1;
            """, connection);
        due.Parameters.AddWithValue("@id", work.WorkId);
        Assert.Equal(1, await due.ExecuteNonQueryAsync());
        var second = Assert.IsType<GoalWorkItem>(await store.ClaimNextAsync("second", TimeSpan.FromMinutes(2)));
        Assert.True(await store.MarkDispatchStartedAsync(work.WorkId, second.LeaseToken!.Value));
        var lookup = Assert.IsType<ProviderExecutionClaim>(
            await ledger.ClaimAsync(key, work.ContentSha256, true, second.LeaseToken));
        Assert.True(lookup.ReconciliationOnly);
        Assert.Equal(hash, lookup.CompletedOutputHash);
        Assert.True(await ledger.MarkStartedAsync(lookup));
        Assert.False(await ledger.FinishAsync(lookup, ProviderExecutionOutcome.Completed, new string('B', 64)));
        Assert.True(await ledger.FinishAsync(lookup, ProviderExecutionOutcome.Uncertain, null));
        Assert.False(await store.CompleteAsync(work.WorkId, second.LeaseToken.Value, hash,
            new ProtectedGoalResponse("key", "AAAAAAAAAAAAAAAA", "", "AAAAAAAAAAAAAAAAAAAAAA=="), "provider", "model"));
        Assert.True(await store.FailAsync(work.WorkId, second.LeaseToken.Value, "LookupFailed", true));
        Assert.Equal(GoalWorkStatus.Uncertain, (await store.GetAsync(work.TenantId, work.WorkId))!.Status);
        Assert.Null(await store.GetResponseAsync(work.TenantId, work.ExecutionId, work.SubjectId));
    }

    [GoalWorkSqlServerFact]
    public async Task ExistingProviderAuditWithoutALedgerRowDoesNotPermitLegacyReplay()
    {
        var connectionString = Environment.GetEnvironmentVariable("AEGIS_GOAL_TEST_SQLSERVER_CONNECTION_STRING")!;
        await new SqlServerExecutionGraphMigrator(connectionString).MigrateAsync();
        var key = new ProviderOperationKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var hash = new string('A', 64);
        await new SqlServerAuditEventStore(connectionString).AppendAsync(
            new ProviderExecutionEvent("provider", "model", "agent", "Conversation", key.OperationId,
                AuditEventPhase.Started, "Started", hash).ToAuditEvent(key.TenantId, key.ExecutionId, "actor"));
        Assert.Null(await new SqlServerProviderExecutionLedger(connectionString).ClaimAsync(key, hash, true, null));
    }

    private static async Task ExpireProviderLeaseAsync(string connectionString, ProviderExecutionClaim claim)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            UPDATE dbo.ProviderExecutions SET LeaseUntil = DATEADD(SECOND, -1, SYSUTCDATETIME())
            WHERE LeaseToken = @token;
            """, connection);
        command.Parameters.AddWithValue("@token", claim.LeaseToken);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static async Task RecordProviderCompletionAsync(string connectionString, GoalWorkItem work, string digest)
    {
        var ledger = new SqlServerProviderExecutionLedger(connectionString);
        var key = new ProviderOperationKey(work.TenantId, work.ExecutionId, work.OperationId);
        Assert.Null(await ledger.ClaimAsync(key, work.ContentSha256, false, null));
        Assert.Null(await ledger.ClaimAsync(key, work.ContentSha256, false, Guid.NewGuid()));
        var claim = Assert.IsType<ProviderExecutionClaim>(
            await ledger.ClaimAsync(key, work.ContentSha256, false, work.LeaseToken));
        Assert.True(await ledger.MarkStartedAsync(claim));
        Assert.True(await ledger.FinishAsync(claim, ProviderExecutionOutcome.Completed, digest));
    }

    private static GoalSubmissionRecord CreateSubmission(Guid tenant, Guid operation)
    {
        const string goal = "Prepare a report";
        return new GoalSubmissionRecord(
            tenant, operation, operation,
            GoalSubmissionService.StableId(tenant, operation, "goal"),
            GoalSubmissionService.StableId(tenant, operation, "goal-task"),
            "subject", "subject", goal,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(goal))),
            DateTimeOffset.UtcNow);
    }
}

public sealed class GoalWorkSqlServerFactAttribute : FactAttribute
{
    public GoalWorkSqlServerFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AEGIS_GOAL_TEST_SQLSERVER_CONNECTION_STRING")))
        {
            Skip = "Set AEGIS_GOAL_TEST_SQLSERVER_CONNECTION_STRING to an isolated disposable test database.";
        }
    }
}
