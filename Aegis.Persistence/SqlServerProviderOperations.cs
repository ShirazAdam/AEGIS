using System.Data;
using Aegis.Agents;
using Aegis.Audit;
using Microsoft.Data.SqlClient;

namespace Aegis.Persistence;

public enum ProviderOperatorDisposition
{
    ConfirmedCompleted,
    ConfirmedNotExecuted,
    Abandoned
}

public sealed record ParkedProviderOperation(
    string State, int Attempt, string RequestHash, string? OutputHash, DateTimeOffset UpdatedAt,
    string? Disposition, string? EvidenceHash, DateTimeOffset? SealedAt);

public enum ProviderResolutionResult { Recorded, AlreadyRecorded, NotFound, Conflict }

public sealed class SqlServerProviderOperations(string connectionString)
{
    private const string Match = "TenantId = @TenantId AND ExecutionId = @ExecutionId AND OperationId = @OperationId";
    private const string ReadWork = """
        DECLARE @WorkStatus varchar(16), @RecoveryOnly bit;
        SELECT @WorkStatus = Status, @RecoveryOnly = ProviderRecoveryOnly
        FROM dbo.ExecutionWorkItems WITH (UPDLOCK, HOLDLOCK)
        WHERE
        """ + " " + Match + ";\n";

    private const string SelectParked = """
        SELECT CASE WHEN w.Status = 'Pending' AND w.ProviderRecoveryOnly = 1
                    THEN 'ReconciliationPending' ELSE 'Uncertain' END,
               p.Attempt, p.RequestHash, p.OutputHash, p.UpdatedAt,
               s.Disposition, s.EvidenceHash, s.SealedAt
        FROM dbo.ProviderExecutions p
        LEFT JOIN dbo.ExecutionWorkItems w ON w.TenantId = p.TenantId
            AND w.ExecutionId = p.ExecutionId AND w.OperationId = p.OperationId
        LEFT JOIN dbo.ProviderOperationSeals s ON s.TenantId = p.TenantId
            AND s.ExecutionId = p.ExecutionId AND s.OperationId = p.OperationId
        WHERE p.TenantId = @TenantId AND p.ExecutionId = @ExecutionId AND p.OperationId = @OperationId
          AND ((w.WorkId IS NULL AND p.Status = 'Uncertain')
               OR (p.Status IN ('Uncertain', 'Completed') AND
                   (w.Status = 'Uncertain' OR (w.Status = 'Pending' AND w.ProviderRecoveryOnly = 1))));
        """;

    public async ValueTask<ParkedProviderOperation?> InspectAsync(ProviderOperationKey key, CancellationToken token)
    {
        ValidateKey(key);
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = new SqlCommand(SelectParked, connection);
        Bind(command, key);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? new(reader.GetString(0), reader.GetInt32(1), reader.GetString(2), NullableString(reader, 3),
                reader.GetDateTimeOffset(4), NullableString(reader, 5), NullableString(reader, 6),
                reader.IsDBNull(7) ? null : reader.GetDateTimeOffset(7))
            : null;
    }

    public async ValueTask<ProviderResolutionResult> ResolveAsync(
        ProviderOperationKey key, ProviderOperatorDisposition disposition, string evidenceHash, string actor,
        CancellationToken token)
    {
        ValidateKey(key);
        if (!Enum.IsDefined(disposition) || !AuditEventIntegrity.IsHash(evidenceHash) ||
            string.IsNullOrWhiteSpace(actor) || actor.Length > 256)
        {
            throw new ArgumentException("A disposition, SHA-256 evidence digest and authenticated actor are required.");
        }

        evidenceHash = evidenceHash.ToUpperInvariant();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
        await using var command = new SqlCommand(ReadWork + """
            DECLARE @Status varchar(16), @Until datetimeoffset(7), @RequestHash char(64), @OutputHash char(64);
            SELECT @Status = Status, @Until = LeaseUntil, @RequestHash = RequestHash, @OutputHash = OutputHash
            FROM dbo.ProviderExecutions WITH (UPDLOCK, HOLDLOCK)
            WHERE
            """ + " " + Match + ";\n" + """
            IF @Status IS NULL BEGIN SELECT 2; RETURN; END;
            IF EXISTS (SELECT 1 FROM dbo.ProviderOperationSeals WHERE
            """ + " " + Match + """
            )
            BEGIN
                SELECT CASE WHEN Disposition = @Disposition AND EvidenceHash = @EvidenceHash THEN 1 ELSE 3 END
                FROM dbo.ProviderOperationSeals WHERE
            """ + " " + Match + ";\n" + """
                RETURN;
            END;
            IF @Status NOT IN ('Uncertain', 'Completed')
               OR (@WorkStatus IS NULL AND @Status <> 'Uncertain')
               OR (@WorkStatus IS NOT NULL AND @WorkStatus <> 'Uncertain'
                   AND NOT (@WorkStatus = 'Pending' AND @RecoveryOnly = 1))
               OR @Until > SYSUTCDATETIME()
               OR (@OutputHash IS NOT NULL AND @Disposition = 'ConfirmedNotExecuted')
            BEGIN SELECT 3; RETURN; END;

            INSERT dbo.ProviderOperationSeals (TenantId, ExecutionId, OperationId, Disposition, EvidenceHash, SealedAt)
            VALUES (@TenantId, @ExecutionId, @OperationId, @Disposition, @EvidenceHash, SYSUTCDATETIME());

            UPDATE dbo.ProviderExecutions SET LeaseToken = NULL, LeaseUntil = NULL WHERE
            """ + " " + Match + ";\n" + """
            UPDATE dbo.ExecutionWorkItems SET Status = 'Uncertain', LastErrorCode = 'ProviderOperatorResolved'
            WHERE
            """ + " " + Match + " AND Status = 'Pending' AND ProviderRecoveryOnly = 1;\n" + """
            SELECT 0, @RequestHash, @OutputHash;
            """, connection, transaction);
        Bind(command, key);
        command.Parameters.Add("@Disposition", SqlDbType.VarChar, 24).Value = disposition.ToString();
        command.Parameters.Add("@EvidenceHash", SqlDbType.Char, 64).Value = evidenceHash;
        ProviderResolutionResult result;
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["originalOperationId"] = key.OperationId.ToString("D"),
            ["disposition"] = disposition.ToString(),
            ["evidenceSha256"] = evidenceHash
        };
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            if (!await reader.ReadAsync(token))
            {
                throw new InvalidOperationException("Provider resolution did not return a decision.");
            }
            result = (ProviderResolutionResult)reader.GetInt32(0);
            if (result == ProviderResolutionResult.Recorded)
            {
                attributes["requestSha256"] = reader.GetString(1);
                if (!reader.IsDBNull(2))
                {
                    attributes["outputSha256"] = reader.GetString(2);
                }
            }
        }
        if (result == ProviderResolutionResult.Recorded)
        {
            await AppendAuditAsync(connection, transaction, key, actor, "ProviderOperatorResolution", attributes, token);
        }
        await transaction.CommitAsync(token);
        return result;
    }

    public async ValueTask<int> PruneCompletedAsync(
        Guid tenantId, int minimumAgeDays, int batchSize, string actor, CancellationToken token)
    {
        if (tenantId == Guid.Empty || minimumAgeDays is < 30 or > 3650 || batchSize is < 1 or > 100 ||
            string.IsNullOrWhiteSpace(actor) || actor.Length > 256)
        {
            throw new ArgumentException("Retention requires a tenant, age of 30 to 3650 days, batch of 1 to 100 and authenticated actor.");
        }
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(token);
        var candidates = new List<ProviderOperationKey>();
        await using (var list = new SqlCommand("""
            SELECT TOP (@BatchSize) p.ExecutionId, p.OperationId
            FROM dbo.ProviderExecutions p
            LEFT JOIN dbo.ExecutionWorkItems w ON w.TenantId = p.TenantId
                AND w.ExecutionId = p.ExecutionId AND w.OperationId = p.OperationId
            WHERE p.TenantId = @TenantId AND p.Status = 'Completed' AND p.LeaseToken IS NULL
              AND p.UpdatedAt <= DATEADD(DAY, -@MinimumAgeDays, SYSUTCDATETIME())
              AND (w.WorkId IS NULL OR w.Status = 'Completed')
            ORDER BY p.UpdatedAt, p.ExecutionId, p.OperationId;
            """, connection))
        {
            list.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = tenantId;
            list.Parameters.Add("@BatchSize", SqlDbType.Int).Value = batchSize;
            list.Parameters.Add("@MinimumAgeDays", SqlDbType.Int).Value = minimumAgeDays;
            await using var reader = await list.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                candidates.Add(new(tenantId, reader.GetGuid(0), reader.GetGuid(1)));
            }
        }

        var removed = 0;
        foreach (var key in candidates)
        {
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
            await using var command = new SqlCommand(ReadWork + """
                IF @WorkStatus IS NOT NULL AND @WorkStatus <> 'Completed' RETURN;
                DELETE FROM dbo.ProviderExecutions
                OUTPUT deleted.RequestHash, deleted.OutputHash
                WHERE
                """ + " " + Match + """
                  AND Status = 'Completed' AND LeaseToken IS NULL
                  AND UpdatedAt <= DATEADD(DAY, -@MinimumAgeDays, SYSUTCDATETIME());
                """, connection, transaction);
            Bind(command, key);
            command.Parameters.Add("@MinimumAgeDays", SqlDbType.Int).Value = minimumAgeDays;
            Dictionary<string, string>? attributes = null;
            await using (var reader = await command.ExecuteReaderAsync(token))
            {
                if (await reader.ReadAsync(token))
                {
                    attributes = new(StringComparer.Ordinal)
                    {
                        ["originalOperationId"] = key.OperationId.ToString("D"),
                        ["requestSha256"] = reader.GetString(0),
                        ["outputSha256"] = reader.GetString(1)
                    };
                }
            }
            if (attributes is not null)
            {
                await using var seal = new SqlCommand("""
                    INSERT dbo.ProviderOperationSeals
                        (TenantId, ExecutionId, OperationId, Disposition, SealedAt)
                    VALUES (@TenantId, @ExecutionId, @OperationId, 'RetainedCompletion', SYSUTCDATETIME());
                    """, connection, transaction);
                Bind(seal, key);
                await seal.ExecuteNonQueryAsync(token);
                await AppendAuditAsync(connection, transaction, key, actor, "ProviderLedgerPruned", attributes, token);
                removed++;
            }
            await transaction.CommitAsync(token);
        }
        return removed;
    }

    private static Task AppendAuditAsync(SqlConnection connection, SqlTransaction transaction,
        ProviderOperationKey key, string actor, string name, Dictionary<string, string> attributes,
        CancellationToken token) =>
        SqlServerGoalWorkStore.AppendAuditEventAsync(connection, transaction, AuditEvent.CreateObserved(
            Guid.NewGuid(), key.TenantId, key.ExecutionId, AuditEventKind.Governance, name, actor,
            DateTimeOffset.UtcNow, attributes), token);

    private static string? NullableString(SqlDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetString(index);

    private static void ValidateKey(ProviderOperationKey key)
    {
        if (key.TenantId == Guid.Empty || key.ExecutionId == Guid.Empty || key.OperationId == Guid.Empty)
        {
            throw new ArgumentException("Tenant, execution and operation identifiers are required.");
        }
    }

    private static void Bind(SqlCommand command, ProviderOperationKey key)
    {
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = key.TenantId;
        command.Parameters.Add("@ExecutionId", SqlDbType.UniqueIdentifier).Value = key.ExecutionId;
        command.Parameters.Add("@OperationId", SqlDbType.UniqueIdentifier).Value = key.OperationId;
    }
}
