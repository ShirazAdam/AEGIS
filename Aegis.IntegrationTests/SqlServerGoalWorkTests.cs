using System.Security.Cryptography;
using System.Text;
using Aegis.Audit;
using Aegis.ExecutionGraph;
using Aegis.Orchestration;
using Aegis.Persistence;
using Microsoft.Data.SqlClient;

namespace Aegis.IntegrationTests;

[Collection(SqlServerExecutionGraphCollection.Name)]
public sealed class SqlServerGoalWorkTests
{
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
        var submission = CreateSubmission(tenant, operation) with { SubmittedAt = DateTimeOffset.UtcNow.AddDays(1) };
        var attempts = await Task.WhenAll(Enumerable.Range(0, 3)
            .Select(_ => store.SubmitAsync(submission).AsTask()));
        Assert.All(attempts, item => Assert.Equal(attempts[0].WorkId, item.WorkId));
        var other = await store.SubmitAsync(
            CreateSubmission(Guid.NewGuid(), operation) with { SubmittedAt = DateTimeOffset.UtcNow.AddDays(1) });
        Assert.NotEqual(attempts[0].WorkId, other.WorkId);
        Assert.Null(await store.GetAsync(other.TenantId, attempts[0].WorkId));

        var graph = new SqlServerExecutionGraph(connectionString);
        await Assert.ThrowsAsync<InvalidOperationException>(() => graph.AddRelationshipAsync(
            new ExecutionRelationship(tenant, Guid.NewGuid(), submission.TaskId, submission.GoalId,
                ExecutionRelationshipType.DependsOn, DateTimeOffset.UtcNow)));
        var replay = await new ExecutionReplayService(new SqlServerAuditEventStore(connectionString))
            .ReplayAsync(tenant, operation);
        Assert.True(replay.IntegrityVerified);
        Assert.Equal(2, replay.Events.Count);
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
            new string('A', 64), "provider", "model"));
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
