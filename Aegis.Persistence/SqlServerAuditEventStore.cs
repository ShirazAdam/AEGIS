using System.Data;
using System.Text.Json;
using Aegis.Audit;
using Microsoft.Data.SqlClient;

namespace Aegis.Persistence;

public sealed class SqlServerAuditEventStore : IAuditEventStore
{
    private readonly string _connectionString;

    public SqlServerAuditEventStore(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("A SQL Server connection string is required.", nameof(connectionString));
        }

        _connectionString = new SqlConnectionStringBuilder(connectionString).ConnectionString;
    }

    public async ValueTask<AuditEvent> AppendAsync(
        AuditEvent auditEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(auditEvent);
        if (auditEvent.IsPersisted)
        {
            throw new ArgumentException("Only a new audit event can be appended.", nameof(auditEvent));
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        // The execution application lock serialises sequencing. Serializable key-range locks on the shared
        // tenant/event index made concurrent appends for different executions deadlock each other.
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);

        var lockResource = $"Aegis.Audit:{auditEvent.TenantId:D}:{auditEvent.ExecutionId:D}";
        await using (var lockCommand = new SqlCommand(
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
            transaction))
        {
            lockCommand.Parameters.Add("@Resource", SqlDbType.NVarChar, 255).Value = lockResource;
            var lockResult = Convert.ToInt32(await lockCommand.ExecuteScalarAsync(cancellationToken));
            if (lockResult < 0)
            {
                throw new InvalidOperationException(
                    $"Could not acquire the execution audit lock (SQL application lock result {lockResult}).");
            }
        }

        await using (var existingCommand = new SqlCommand(
            """
            SELECT TenantId, ExecutionId, SequenceNumber, EventId, EventKind, EventName,
                   ActorId, OperationId, Phase, OccurredAt, RecordedAt, AttributesJson,
                   PreviousHash, EventHash
            FROM dbo.ExecutionAuditEvents
            WHERE TenantId = @TenantId AND EventId = @EventId;
            """,
            connection,
            transaction))
        {
            existingCommand.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = auditEvent.TenantId;
            existingCommand.Parameters.Add("@EventId", SqlDbType.UniqueIdentifier).Value = auditEvent.EventId;
            await using var reader = await existingCommand.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                var existing = ReadEvent(reader);
                if (!AuditEventIntegrity.HasSameContent(existing, auditEvent))
                {
                    throw new InvalidOperationException(
                        "An audit event identifier cannot be reused with different content or execution scope.");
                }

                await reader.DisposeAsync();
                await transaction.CommitAsync(cancellationToken);
                return existing;
            }
        }

        long sequenceNumber;
        string previousHash;
        await using (var latestCommand = new SqlCommand(
            """
            SELECT TOP (1) SequenceNumber, EventHash
            FROM dbo.ExecutionAuditEvents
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
        await using (var insertCommand = new SqlCommand(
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
            transaction))
        {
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

        await transaction.CommitAsync(cancellationToken);
        return persisted;
    }

    public async ValueTask<IReadOnlyList<AuditEvent>> GetExecutionEventsAsync(
        Guid tenantId,
        Guid executionId,
        CancellationToken cancellationToken = default)
    {
        if (tenantId == Guid.Empty || executionId == Guid.Empty)
        {
            throw new ArgumentException("Tenant and execution identifiers must not be empty.");
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT TenantId, ExecutionId, SequenceNumber, EventId, EventKind, EventName,
                   ActorId, OperationId, Phase, OccurredAt, RecordedAt, AttributesJson,
                   PreviousHash, EventHash
            FROM dbo.ExecutionAuditEvents
            WHERE TenantId = @TenantId AND ExecutionId = @ExecutionId
            ORDER BY SequenceNumber;
            """,
            connection);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = tenantId;
        command.Parameters.Add("@ExecutionId", SqlDbType.UniqueIdentifier).Value = executionId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var events = new List<AuditEvent>();
        while (await reader.ReadAsync(cancellationToken))
        {
            events.Add(ReadEvent(reader));
        }

        return Array.AsReadOnly(events.ToArray());
    }

    private static AuditEvent ReadEvent(SqlDataReader reader)
    {
        var attributes = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(11))
            ?? throw new InvalidOperationException("The persisted audit event attributes are invalid.");
        Guid? operationId = reader.IsDBNull(7) ? null : reader.GetGuid(7);
        return AuditEvent.Restore(
            reader.GetGuid(3),
            reader.GetGuid(0),
            reader.GetGuid(1),
            (AuditEventKind)reader.GetInt32(4),
            reader.GetString(5),
            reader.GetString(6),
            operationId,
            (AuditEventPhase)reader.GetInt32(8),
            reader.GetFieldValue<DateTimeOffset>(9),
            attributes,
            reader.GetInt64(2),
            reader.GetFieldValue<DateTimeOffset>(10),
            reader.GetString(12),
            reader.GetString(13));
    }
}
