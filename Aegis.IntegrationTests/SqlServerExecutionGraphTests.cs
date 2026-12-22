using System.Diagnostics;
using Aegis.Audit;
using Aegis.ExecutionGraph;
using Aegis.Persistence;
using Microsoft.Data.SqlClient;

namespace Aegis.IntegrationTests;

[CollectionDefinition("SQL Server execution graph", DisableParallelization = true)]
public sealed class SqlServerExecutionGraphCollection
{
    public const string Name = "SQL Server execution graph";
}

[Collection(SqlServerExecutionGraphCollection.Name)]
public sealed class SqlServerExecutionGraphTests
{
    private const string ConnectionStringVariable = "AEGIS_SQLSERVER_CONNECTION_STRING";

    [SqlServerFact]
    public async Task GraphWritesSurviveAProcessRestart()
    {
        var (connectionString, graph) = await CreateGraphAsync();
        var tenantId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();

        await RunProcessRestartHelperAsync(connectionString, "write", tenantId, nodeId);
        await RunProcessRestartHelperAsync(connectionString, "read", tenantId, nodeId);

        var persistedNode = await graph.GetNodeAsync(tenantId, nodeId);
        Assert.NotNull(persistedNode);
        Assert.Equal("process restart goal", persistedNode!.Name);
        Assert.Equal((1, 1), await ReadAuditAndOutboxCountsAsync(connectionString, tenantId));
    }

    [SqlServerFact]
    public async Task ExecutionAuditEventsSurviveAProcessRestart()
    {
        var (connectionString, _) = await CreateGraphAsync();
        var tenantId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        var decisionId = Guid.NewGuid();

        await RunAuditProcessRestartHelperAsync(
            connectionString,
            "write",
            tenantId,
            executionId,
            decisionId);
        await RunAuditProcessRestartHelperAsync(
            connectionString,
            "read",
            tenantId,
            executionId,
            decisionId);
    }

    [AuditProcessRestartFact]
    public async Task AuditProcessRestartHelper()
    {
        var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable)!;
        var mode = Environment.GetEnvironmentVariable("AEGIS_AUDIT_PROCESS_RESTART_MODE");
        var tenantId = Guid.Parse(Environment.GetEnvironmentVariable("AEGIS_AUDIT_PROCESS_RESTART_TENANT")!);
        var executionId = Guid.Parse(Environment.GetEnvironmentVariable("AEGIS_AUDIT_PROCESS_RESTART_EXECUTION")!);
        var decisionId = Guid.Parse(Environment.GetEnvironmentVariable("AEGIS_AUDIT_PROCESS_RESTART_DECISION")!);
        var store = new SqlServerAuditEventStore(connectionString);
        await new SqlServerExecutionGraph(connectionString).MigrateAsync();

        if (mode == "write")
        {
            await store.AppendAsync(CreateProcessAuditEvent(tenantId, executionId, decisionId));
            return;
        }

        var replay = await new ExecutionReplayService(store).ReplayAsync(tenantId, executionId);
        Assert.True(replay.IntegrityVerified);
        Assert.Single(replay.Events);
        Assert.Equal(decisionId, replay.Events[0].EventId);
    }

    [SqlServerFact]
    public async Task ConcurrentAuditWritesHaveOneContiguousHashChain()
    {
        var (connectionString, _) = await CreateGraphAsync();
        var tenantId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        var store = new SqlServerAuditEventStore(connectionString);
        var writes = Enumerable.Range(0, 20)
            .Select(_ => store.AppendAsync(new DecisionEvent(
                Guid.NewGuid(),
                "Approved").ToAuditEvent(tenantId, executionId, "agent-a")).AsTask())
            .ToArray();

        await Task.WhenAll(writes);
        var events = await store.GetExecutionEventsAsync(tenantId, executionId);
        Assert.Equal(20, events.Count);
        Assert.Equal(Enumerable.Range(1, 20).Select(value => (long)value), events.Select(item => item.SequenceNumber));
        var replay = await new ExecutionReplayService(store).ReplayAsync(tenantId, executionId);
        Assert.True(replay.IntegrityVerified);
    }

    [SqlServerFact]
    public async Task ConcurrentAuditWritesForDifferentExecutionsDoNotDeadlock()
    {
        var (connectionString, _) = await CreateGraphAsync();
        var tenantId = Guid.NewGuid();
        var executions = Enumerable.Range(0, 24).Select(_ => Guid.NewGuid()).ToArray();
        var store = new SqlServerAuditEventStore(connectionString);
        var writes = executions
            .SelectMany(executionId => Enumerable.Range(0, 4).Select(_ => executionId))
            .Select(executionId => Task.Run(async () => await store.AppendAsync(new DecisionEvent(
                Guid.NewGuid(),
                "Approved").ToAuditEvent(tenantId, executionId, "agent-a"))))
            .ToArray();

        await Task.WhenAll(writes);
        foreach (var executionId in executions)
        {
            var events = await store.GetExecutionEventsAsync(tenantId, executionId);
            Assert.Equal(new long[] { 1, 2, 3, 4 }, events.Select(item => item.SequenceNumber));
            Assert.True((await new ExecutionReplayService(store).ReplayAsync(tenantId, executionId)).IntegrityVerified);
        }
    }

    [SqlServerFact]
    public async Task FailedAuditInsertCanBeRetriedWithoutASequenceGap()
    {
        var (connectionString, _) = await CreateGraphAsync();
        var tenantId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        var decisionId = Guid.NewGuid();
        var store = new SqlServerAuditEventStore(connectionString);
        var auditEvent = CreateProcessAuditEvent(tenantId, executionId, decisionId);
        var triggerName = $"TR_AegisRejectAudit_{Guid.NewGuid():N}";
        var sqlTriggerName = $"dbo.{triggerName}";
        var createTrigger = $"""
            CREATE TRIGGER {sqlTriggerName}
            ON dbo.ExecutionAuditEvents
            AFTER INSERT
            AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM inserted WHERE EventId = '{decisionId:D}')
                    THROW 51020, 'Injected audit insert failure.', 1;
            END;
            """;

        try
        {
            await ExecuteSqlAsync(connectionString, createTrigger);
            await Assert.ThrowsAsync<SqlException>(async () => await store.AppendAsync(auditEvent));
        }
        finally
        {
            await ExecuteSqlAsync(connectionString, $"DROP TRIGGER IF EXISTS {sqlTriggerName};");
        }

        var persisted = await store.AppendAsync(auditEvent);
        Assert.Equal(1, persisted.SequenceNumber);
        var replay = await new ExecutionReplayService(store).ReplayAsync(tenantId, executionId);
        Assert.True(replay.IntegrityVerified);
        Assert.Single(replay.Events);
    }

    [ProcessRestartFact]
    public async Task ProcessRestartHelper()
    {
        var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable)!;
        var mode = Environment.GetEnvironmentVariable("AEGIS_GRAPH_PROCESS_RESTART_MODE");
        var tenantId = Guid.Parse(Environment.GetEnvironmentVariable("AEGIS_GRAPH_PROCESS_RESTART_TENANT")!);
        var nodeId = Guid.Parse(Environment.GetEnvironmentVariable("AEGIS_GRAPH_PROCESS_RESTART_NODE")!);
        var graph = new SqlServerExecutionGraph(connectionString);
        await graph.MigrateAsync();

        if (mode == "write")
        {
            await graph.AddNodeAsync(new ExecutionNode(
                tenantId,
                nodeId,
                ExecutionNodeType.Goal,
                "process restart goal",
                DateTimeOffset.UtcNow));
            return;
        }

        Assert.Equal(
            "process restart goal",
            (await graph.GetNodeAsync(tenantId, nodeId))?.Name);
    }

    [SqlServerFact]
    public async Task TenantScopedReadsAndEdgesCannotCrossTenantBoundaries()
    {
        var (connectionString, graph) = await CreateGraphAsync();
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        var nodeId = Guid.NewGuid();
        var tenantNode = new ExecutionNode(tenantId, nodeId, ExecutionNodeType.Task, "tenant task", DateTimeOffset.UtcNow);
        var otherTenantNode = new ExecutionNode(otherTenantId, nodeId, ExecutionNodeType.Task, "other task", DateTimeOffset.UtcNow);
        var otherTenantAgent = ExecutionNode.Create(otherTenantId, ExecutionNodeType.Agent, "other agent");
        await graph.AddNodeAsync(tenantNode);
        await graph.AddNodeAsync(otherTenantNode);
        await graph.AddNodeAsync(otherTenantAgent);

        Assert.Equal("tenant task", (await graph.GetNodeAsync(tenantId, nodeId))!.Name);
        Assert.Equal("other task", (await graph.GetNodeAsync(otherTenantId, nodeId))!.Name);
        Assert.Single(await graph.GetNodesAsync(tenantId));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => graph.AddRelationshipAsync(
            ExecutionRelationship.Create(
                tenantId,
                tenantNode.Id,
                otherTenantAgent.Id,
                ExecutionRelationshipType.AssignedTo)));
        Assert.Empty(await graph.GetRelationshipsAsync(tenantId, tenantNode.Id));
    }

    [SqlServerFact]
    public async Task ConcurrentDependencyWritesCannotIntroduceACycle()
    {
        var (connectionString, graph) = await CreateGraphAsync();
        var tenantId = Guid.NewGuid();
        var first = ExecutionNode.Create(tenantId, ExecutionNodeType.Task, "first");
        var second = ExecutionNode.Create(tenantId, ExecutionNodeType.Task, "second");
        await graph.AddNodeAsync(first);
        await graph.AddNodeAsync(second);

        var results = await Task.WhenAll(
            TryAddDependencyAsync(graph, tenantId, first.Id, second.Id),
            TryAddDependencyAsync(graph, tenantId, second.Id, first.Id));

        Assert.Single(results, result => result is null);
        Assert.IsType<InvalidOperationException>(Assert.Single(results, result => result is not null));
        Assert.Single(await graph.GetRelationshipsAsync(
            tenantId,
            first.Id,
            ExecutionGraphDirection.Both,
            ExecutionRelationshipType.DependsOn));
        Assert.Equal((3, 3), await ReadAuditAndOutboxCountsAsync(connectionString, tenantId));
    }

    [SqlServerFact]
    public async Task FailedOutboxInsertRollsBackGraphAndAuditAndCanBeRetried()
    {
        var (connectionString, graph) = await CreateGraphAsync();
        var tenantId = Guid.NewGuid();
        var source = ExecutionNode.Create(tenantId, ExecutionNodeType.Task, "retry source");
        var target = ExecutionNode.Create(tenantId, ExecutionNodeType.Task, "retry target");
        await graph.AddNodeAsync(source);
        await graph.AddNodeAsync(target);
        var relationship = ExecutionRelationship.Create(
            tenantId,
            source.Id,
            target.Id,
            ExecutionRelationshipType.DependsOn);
        const string triggerName = "TR_Integration_FailExecutionGraphOutbox";
        var triggerCreated = false;

        try
        {
            await ExecuteSqlAsync(
                connectionString,
                $"""
                CREATE OR ALTER TRIGGER dbo.{triggerName}
                ON dbo.ExecutionGraphOutbox
                AFTER INSERT
                AS
                BEGIN
                    IF EXISTS (SELECT 1 FROM inserted WHERE TenantId = '{tenantId:D}')
                        THROW 51010, 'Injected outbox failure for integration test.', 1;
                END;
                """);
            triggerCreated = true;

            await Assert.ThrowsAsync<SqlException>(() => graph.AddRelationshipAsync(relationship));
            Assert.Empty(await graph.GetRelationshipsAsync(tenantId, source.Id));
            Assert.Equal((2, 2), await ReadAuditAndOutboxCountsAsync(connectionString, tenantId));
        }
        finally
        {
            if (triggerCreated)
            {
                await ExecuteSqlAsync(connectionString, $"DROP TRIGGER dbo.{triggerName};");
            }
        }

        await graph.AddRelationshipAsync(relationship);
        Assert.Single(await graph.GetRelationshipsAsync(tenantId, source.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => graph.AddRelationshipAsync(
            ExecutionRelationship.Create(
                tenantId,
                target.Id,
                source.Id,
                ExecutionRelationshipType.DependsOn)));
        Assert.Equal((3, 3), await ReadAuditAndOutboxCountsAsync(connectionString, tenantId));
    }

    private static async Task<(string ConnectionString, SqlServerExecutionGraph Graph)> CreateGraphAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"The {nameof(SqlServerExecutionGraphTests)} requires {ConnectionStringVariable}.");
        }

        var graph = new SqlServerExecutionGraph(connectionString);
        await graph.MigrateAsync();
        return (connectionString, graph);
    }

    private static async Task RunProcessRestartHelperAsync(
        string connectionString,
        string mode,
        Guid tenantId,
        Guid nodeId)
    {
        var solutionRoot = FindSolutionRoot();
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = solutionRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("test");
        startInfo.ArgumentList.Add(Path.Combine(
            solutionRoot,
            "Aegis.IntegrationTests",
            "Aegis.IntegrationTests.csproj"));
        startInfo.ArgumentList.Add("--no-build");
        startInfo.ArgumentList.Add("--no-restore");
        startInfo.ArgumentList.Add("--nologo");
        startInfo.ArgumentList.Add("--filter");
        startInfo.ArgumentList.Add("FullyQualifiedName~Aegis.IntegrationTests.SqlServerExecutionGraphTests.ProcessRestartHelper");
        startInfo.Environment[ConnectionStringVariable] = connectionString;
        startInfo.Environment["AEGIS_GRAPH_PROCESS_RESTART_MODE"] = mode;
        startInfo.Environment["AEGIS_GRAPH_PROCESS_RESTART_TENANT"] = tenantId.ToString("D");
        startInfo.Environment["AEGIS_GRAPH_PROCESS_RESTART_NODE"] = nodeId.ToString("D");

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the process-restart integration helper.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        var output = await standardOutput;
        var error = await standardError;
        Assert.True(process.ExitCode == 0, $"Restart helper failed ({mode}).{Environment.NewLine}{output}{Environment.NewLine}{error}");
    }

    private static async Task RunAuditProcessRestartHelperAsync(
        string connectionString,
        string mode,
        Guid tenantId,
        Guid executionId,
        Guid decisionId)
    {
        var solutionRoot = FindSolutionRoot();
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = solutionRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("test");
        startInfo.ArgumentList.Add(Path.Combine(
            solutionRoot,
            "Aegis.IntegrationTests",
            "Aegis.IntegrationTests.csproj"));
        startInfo.ArgumentList.Add("--no-build");
        startInfo.ArgumentList.Add("--no-restore");
        startInfo.ArgumentList.Add("--nologo");
        startInfo.ArgumentList.Add("--filter");
        startInfo.ArgumentList.Add("FullyQualifiedName~Aegis.IntegrationTests.SqlServerExecutionGraphTests.AuditProcessRestartHelper");
        startInfo.Environment[ConnectionStringVariable] = connectionString;
        startInfo.Environment["AEGIS_AUDIT_PROCESS_RESTART_MODE"] = mode;
        startInfo.Environment["AEGIS_AUDIT_PROCESS_RESTART_TENANT"] = tenantId.ToString("D");
        startInfo.Environment["AEGIS_AUDIT_PROCESS_RESTART_EXECUTION"] = executionId.ToString("D");
        startInfo.Environment["AEGIS_AUDIT_PROCESS_RESTART_DECISION"] = decisionId.ToString("D");

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start the audit process-restart integration helper.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        var output = await standardOutput;
        var error = await standardError;
        Assert.True(process.ExitCode == 0, $"Audit restart helper failed ({mode}).{Environment.NewLine}{output}{Environment.NewLine}{error}");
    }

    private static AuditEvent CreateProcessAuditEvent(Guid tenantId, Guid executionId, Guid decisionId) =>
        new GovernanceEvent(
            decisionId,
            Guid.NewGuid(),
            "restart-test-subject",
            "audit.replay",
            "Execution",
            executionId.ToString("D"),
            true,
            "RestartTest")
            .ToAuditEvent(tenantId, executionId, "restart-test-actor", DateTimeOffset.UnixEpoch);

    private static string FindSolutionRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Aegis.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new DirectoryNotFoundException("Could not find Aegis.sln for process-restart testing.");
    }

    private static async Task<Exception?> TryAddDependencyAsync(
        IExecutionGraph graph,
        Guid tenantId,
        Guid sourceId,
        Guid targetId)
    {
        try
        {
            await graph.AddRelationshipAsync(ExecutionRelationship.Create(
                tenantId,
                sourceId,
                targetId,
                ExecutionRelationshipType.DependsOn));
            return null;
        }
        catch (InvalidOperationException exception)
        {
            return exception;
        }
    }

    private static async Task<(int AuditEvents, int OutboxEvents)> ReadAuditAndOutboxCountsAsync(
        string connectionString,
        Guid tenantId)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            """
            SELECT
                (SELECT COUNT(*) FROM dbo.ExecutionGraphAuditEvents WHERE TenantId = @TenantId),
                (SELECT COUNT(*) FROM dbo.ExecutionGraphOutbox WHERE TenantId = @TenantId);
            """,
            connection);
        command.Parameters.Add("@TenantId", System.Data.SqlDbType.UniqueIdentifier).Value = tenantId;
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    private static async Task ExecuteSqlAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}

public sealed class SqlServerFactAttribute : FactAttribute
{
    public SqlServerFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("AEGIS_SQLSERVER_CONNECTION_STRING")))
        {
            Skip = "Set AEGIS_SQLSERVER_CONNECTION_STRING to run SQL Server integration tests.";
        }
    }
}

public sealed class ProcessRestartFactAttribute : FactAttribute
{
    public ProcessRestartFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("AEGIS_GRAPH_PROCESS_RESTART_MODE")))
        {
            Skip = "This helper is invoked by the SQL Server process-restart integration test.";
        }
    }
}

public sealed class AuditProcessRestartFactAttribute : FactAttribute
{
    public AuditProcessRestartFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(
                Environment.GetEnvironmentVariable("AEGIS_AUDIT_PROCESS_RESTART_MODE")))
        {
            Skip = "This helper is invoked by the SQL Server audit process-restart integration test.";
        }
    }
}
