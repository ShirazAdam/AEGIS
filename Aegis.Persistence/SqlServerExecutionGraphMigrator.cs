using System.Data;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Aegis.Persistence;

public sealed class SqlServerExecutionGraphMigrator
{
    private const string MigrationId = "001_ExecutionGraph";
    private const string MigrationResourceName = "Aegis.Persistence.Migrations.001_ExecutionGraph.sql";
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

        await using (var existsCommand = new SqlCommand(
            "SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.AegisSchemaMigrations WHERE MigrationId = @MigrationId) THEN 1 ELSE 0 END;",
            connection,
            transaction))
        {
            existsCommand.Parameters.Add("@MigrationId", SqlDbType.NVarChar, 150).Value = MigrationId;
            if (Convert.ToInt32(await existsCommand.ExecuteScalarAsync(cancellationToken)) != 0)
            {
                await transaction.CommitAsync(cancellationToken);
                return;
            }
        }

        var migrationSql = await ReadMigrationAsync(cancellationToken);
        foreach (var batch in Regex.Split(migrationSql, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                     .Where(batch => !string.IsNullOrWhiteSpace(batch)))
        {
            await using var migrationCommand = new SqlCommand(batch, connection, transaction);
            await migrationCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var recordCommand = new SqlCommand(
            "INSERT INTO dbo.AegisSchemaMigrations (MigrationId, AppliedAt) VALUES (@MigrationId, @AppliedAt);",
            connection,
            transaction))
        {
            recordCommand.Parameters.Add("@MigrationId", SqlDbType.NVarChar, 150).Value = MigrationId;
            recordCommand.Parameters.Add("@AppliedAt", SqlDbType.DateTimeOffset).Value = DateTimeOffset.UtcNow;
            await recordCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<string> ReadMigrationAsync(CancellationToken cancellationToken)
    {
        await using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(MigrationResourceName)
            ?? throw new InvalidOperationException($"Embedded migration '{MigrationResourceName}' was not found.");
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(cancellationToken);
    }
}
