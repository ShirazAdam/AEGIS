using System.Data;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Aegis.Persistence;

public sealed class SqlServerExecutionGraphMigrator
{
    private static readonly Migration[] Migrations =
    [
        new("001_ExecutionGraph", "Aegis.Persistence.Migrations.001_ExecutionGraph.sql"),
        new("002_ExecutionAuditEvents", "Aegis.Persistence.Migrations.002_ExecutionAuditEvents.sql"),
        new("003_OrleansQuery", "Aegis.Persistence.Migrations.003_OrleansQuery.sql"),
        new("004_OrleansGrainStorage", "Aegis.Persistence.Migrations.004_OrleansGrainStorage.sql"),
        new("005_OrleansClustering", "Aegis.Persistence.Migrations.005_OrleansClustering.sql"),
        new("006_OrleansReminders", "Aegis.Persistence.Migrations.006_OrleansReminders.sql"),
        new("007_ProviderAuditEvents", "Aegis.Persistence.Migrations.007_ProviderAuditEvents.sql"),
        new("008_GoalWorkItems", "Aegis.Persistence.Migrations.008_GoalWorkItems.sql"),
        new("009_GoalResponses", "Aegis.Persistence.Migrations.009_GoalResponses.sql"),
        new("010_ExecutionGraphOutboxDelivery", "Aegis.Persistence.Migrations.010_ExecutionGraphOutboxDelivery.sql"),
        new("011_ProviderExecutions", "Aegis.Persistence.Migrations.011_ProviderExecutions.sql"),
        new("012_ProviderOperationSeals", "Aegis.Persistence.Migrations.012_ProviderOperationSeals.sql"),
        new("013_EncryptionKeyLifecycle", "Aegis.Persistence.Migrations.013_EncryptionKeyLifecycle.sql"),
        new("014_GraphOutboxPolicies", "Aegis.Persistence.Migrations.014_GraphOutboxPolicies.sql"),
        new("015_DataCatalogue", "Aegis.Persistence.Migrations.015_DataCatalogue.sql"),
        new("016_DataDiscoveryRuns", "Aegis.Persistence.Migrations.016_DataDiscoveryRuns.sql")
    ];
    public static IReadOnlyList<string> ExpectedMigrationIds { get; } =
        Array.AsReadOnly(Migrations.Select(migration => migration.Id).ToArray());
    private readonly string _connectionString;

    public SqlServerExecutionGraphMigrator(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("A SQL Server connection string is required.", nameof(connectionString));
        }

        _connectionString = new SqlConnectionStringBuilder(connectionString).ConnectionString;
    }

    public async Task MigrateAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);

        await using (var lockCommand = new SqlCommand(
            """
            DECLARE @LockResult int;
            EXEC @LockResult = sys.sp_getapplock
                @Resource = N'Aegis.ExecutionGraph.Migrations',
                @LockMode = 'Exclusive',
                @LockOwner = 'Transaction',
                @LockTimeout = 60000,
                @DbPrincipal = 'public';
            SELECT @LockResult;
            """,
            connection,
            transaction))
        {
            var lockResult = Convert.ToInt32(await lockCommand.ExecuteScalarAsync(cancellationToken));
            if (lockResult < 0)
            {
                throw new InvalidOperationException(
                    $"Could not acquire the execution graph migration lock (SQL application lock result {lockResult}).");
            }
        }

        await using (var historyCommand = new SqlCommand(
            """
            IF OBJECT_ID(N'dbo.AegisSchemaMigrations', N'U') IS NULL
            BEGIN
                CREATE TABLE dbo.AegisSchemaMigrations
                (
                    MigrationId nvarchar(150) NOT NULL CONSTRAINT PK_AegisSchemaMigrations PRIMARY KEY,
                    AppliedAt datetimeoffset(7) NOT NULL
                );
            END;
            """,
            connection,
            transaction))
        {
            await historyCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var migration in Migrations)
        {
            await using (var existsCommand = new SqlCommand(
                "SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.AegisSchemaMigrations WHERE MigrationId = @MigrationId) THEN 1 ELSE 0 END;",
                connection,
                transaction))
            {
                existsCommand.Parameters.Add("@MigrationId", SqlDbType.NVarChar, 150).Value = migration.Id;
                if (Convert.ToInt32(await existsCommand.ExecuteScalarAsync(cancellationToken)) != 0)
                {
                    continue;
                }
            }

            var migrationSql = await ReadMigrationAsync(migration.ResourceName, cancellationToken);
            foreach (var batch in Regex.Split(migrationSql, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                         .Where(batch => !string.IsNullOrWhiteSpace(batch)))
            {
                await using var migrationCommand = new SqlCommand(batch, connection, transaction);
                await migrationCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var recordCommand = new SqlCommand(
                "INSERT INTO dbo.AegisSchemaMigrations (MigrationId, AppliedAt) VALUES (@MigrationId, @AppliedAt);",
                connection,
                transaction);
            recordCommand.Parameters.Add("@MigrationId", SqlDbType.NVarChar, 150).Value = migration.Id;
            recordCommand.Parameters.Add("@AppliedAt", SqlDbType.DateTimeOffset).Value = DateTimeOffset.UtcNow;
            await recordCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<string> ReadMigrationAsync(
        string resourceName,
        CancellationToken cancellationToken)
    {
        await using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded migration '{resourceName}' was not found.");
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    private sealed record Migration(string Id, string ResourceName);
}
