using System.Security.Cryptography;
using System.Text;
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
                    ;THROW 51020, 'Injected completion audit failure.', 1;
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
                    ;THROW 51020, 'Injected lease audit failure.', 1;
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
                    ;THROW 51020, 'Injected audit failure.', 1;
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
