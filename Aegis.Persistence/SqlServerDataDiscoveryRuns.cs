using System.Data;
using System.Globalization;
using Aegis.Audit;
using Aegis.DataContext;
using Microsoft.Data.SqlClient;

namespace Aegis.Persistence;

public sealed partial class SqlServerDataCatalogue
{
    private const string SourceFilter =
        "TenantId = @TenantId AND ConnectorId = @ConnectorId AND SourceId = @SourceId AND SourceKind = @SourceKind";

    public ValueTask<DataDiscoveryRun> StartDiscoveryAsync(DataDiscoveryRunContext context, DataSourceReference source,
        CancellationToken cancellationToken) =>
        InDiscoveryTransactionAsync(context, source, async (connection, transaction, kind, _) =>
        {
            var existing = await ReadRunAsync(connection, transaction, context, source, cancellationToken);
            if (existing is { } recorded)
            {
                return recorded.Run;
            }

            if (kind is null)
            {
                await InsertSourceAsync(connection, transaction, context.Write, source, cancellationToken);
            }

            await using var command = DiscoveryCommand(connection, transaction, context.Write, source,
                """
                INSERT dbo.DataDiscoveryRuns
                    (TenantId, RunId, ConnectorId, SourceId, SourceKind, ExecutionId, ActorId,
                     SubjectId, Status, Attempt, StartedAt, SeenAssets, StaledAssets)
                VALUES (@TenantId, @RunId, @ConnectorId, @SourceId, @SourceKind, @ExecutionId, @ActorId,
                        @SubjectId, 'Pending', 0, SYSUTCDATETIME(), 0, 0);
                """);
            command.Parameters.Add("@ActorId", SqlDbType.NVarChar, 256).Value = context.Write.ActorId;
            command.Parameters.Add("@SubjectId", SqlDbType.NVarChar, 256).Value = context.SubjectId;
            await command.ExecuteNonQueryAsync(cancellationToken);
            var run = (await RequireRunAsync(connection, transaction, context, source, cancellationToken)).Run;
            await AuditRunAsync(connection, transaction, context.Write, run, "Started", cancellationToken);
            return run;
        }, cancellationToken);

    public ValueTask<(DataDiscoveryRun Run, bool Claimed)> ClaimDiscoveryAsync(DataDiscoveryRunContext context,
        DataSourceReference source, CancellationToken cancellationToken) =>
        InDiscoveryTransactionAsync(context, source, async (connection, transaction, _, _) =>
        {
            var (run, liveLease) = await RequireRunAsync(connection, transaction, context, source, cancellationToken);
            if (liveLease || run.Status is not (DataDiscoveryRunStatus.Pending or DataDiscoveryRunStatus.Running))
            {
                return (run, false);
            }

            Guid? expiredRun;
            await using (var competing = DiscoveryCommand(connection, transaction, context.Write, source,
                $"""
                SELECT RunId, CASE WHEN LeaseUntil > SYSUTCDATETIME() THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END
                FROM dbo.DataDiscoveryRuns WHERE {SourceFilter} AND Status = 'Running' AND RunId <> @RunId;
                """))
            {
                await using var reader = await competing.ExecuteReaderAsync(cancellationToken);
                expiredRun = await reader.ReadAsync(cancellationToken) ? reader.GetGuid(0) : null;
                if (expiredRun.HasValue && reader.GetBoolean(1))
                {
                    throw new InvalidOperationException("Another discovery attempt is active for this source.");
                }
            }

            if (expiredRun is { } previousId)
            {
                var previousContext = new DataCatalogueWriteContext(
                    context.Write.TenantId, context.Write.ExecutionId, context.Write.ActorId, previousId);
                await using var expire = DiscoveryCommand(connection, transaction, previousContext, source,
                    $"""
                    UPDATE dbo.DataDiscoveryRuns
                    SET Status = 'Failed', LeaseUntil = NULL, FinishedAt = SYSUTCDATETIME(), ReasonCode = 'LeaseSuperseded'
                    OUTPUT inserted.Attempt, inserted.StartedAt, inserted.FinishedAt
                    WHERE {SourceFilter} AND RunId = @RunId AND Status = 'Running' AND LeaseUntil <= SYSUTCDATETIME();
                    """);
                DataDiscoveryRun previous;
                await using (var reader = await expire.ExecuteReaderAsync(cancellationToken))
                {
                    if (!await reader.ReadAsync(cancellationToken))
                    {
                        throw new InvalidOperationException("The expired discovery lease could not be superseded.");
                    }

                    previous = new(previousId, source, DataDiscoveryRunStatus.Failed, reader.GetInt32(0),
                        reader.GetDateTimeOffset(1), null, reader.GetDateTimeOffset(2), 0, 0, "LeaseSuperseded");
                }

                await AuditRunAsync(connection, transaction, previousContext, previous, "Finished", cancellationToken);
            }

            await using var claim = DiscoveryCommand(connection, transaction, context.Write, source,
                $"""
                UPDATE dbo.DataDiscoveryRuns
                SET Status = 'Running', Attempt = Attempt + 1, LeaseUntil = DATEADD(minute, 5, SYSUTCDATETIME())
                WHERE {SourceFilter} AND RunId = @RunId;
                """);
            await claim.ExecuteNonQueryAsync(cancellationToken);
            run = (await RequireRunAsync(connection, transaction, context, source, cancellationToken)).Run;
            await AuditRunAsync(connection, transaction, context.Write, run, "Claimed", cancellationToken);
            return (run, true);
        }, cancellationToken);

    public ValueTask<DataDiscoveryRun> CancelDiscoveryAsync(DataDiscoveryRunContext context, DataSourceReference source,
        CancellationToken cancellationToken) =>
        InDiscoveryTransactionAsync(context, source, async (connection, transaction, _, _) =>
        {
            var (run, _) = await RequireRunAsync(connection, transaction, context, source, cancellationToken);
            return run.Status is DataDiscoveryRunStatus.Pending or DataDiscoveryRunStatus.Running
                ? await RecordFinishAsync(connection, transaction, context, run,
                    DataDiscoveryRunStatus.Cancelled, 0, 0, "Cancelled", cancellationToken)
                : run;
        }, cancellationToken);

    public ValueTask<DataDiscoveryRun> FinishDiscoveryAsync(DataDiscoveryRunContext context, DataSourceReference source,
        int attempt, DataDiscoverySnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (attempt < 1 || snapshot.Assets.Count > DataDiscoverySnapshot.MaximumAssets ||
            snapshot.Status is not (DataDiscoveryRunStatus.Complete or DataDiscoveryRunStatus.Partial or
                DataDiscoveryRunStatus.Failed or DataDiscoveryRunStatus.Cancelled) ||
            snapshot.AuthorityId == Guid.Empty ||
            (snapshot.Status == DataDiscoveryRunStatus.Complete) != snapshot.AuthorityId.HasValue ||
            (snapshot.Assets.Count != 0 && snapshot.Status is DataDiscoveryRunStatus.Failed or DataDiscoveryRunStatus.Cancelled))
        {
            throw new ArgumentException("Discovery completion must contain a bounded, valid snapshot.", nameof(snapshot));
        }

        return InDiscoveryTransactionAsync(context, source, async (connection, transaction, kind, authority) =>
        {
            var (run, liveLease) = await RequireRunAsync(connection, transaction, context, source, cancellationToken);
            if (run.Status != DataDiscoveryRunStatus.Running || run.Attempt != attempt)
            {
                return run;
            }

            if (snapshot.Status == DataDiscoveryRunStatus.Cancelled)
            {
                return await RecordFinishAsync(connection, transaction, context, run, snapshot.Status, 0, 0,
                    "Cancelled", cancellationToken);
            }

            if (!liveLease)
            {
                throw new InvalidOperationException("The discovery attempt expired; explicitly retry the run.");
            }

            var status = snapshot.Status;
            var reason = snapshot.ReasonCode;
            if (snapshot.AuthorityId.HasValue && authority.HasValue && snapshot.AuthorityId != authority)
            {
                return await RecordFinishAsync(connection, transaction, context, run, DataDiscoveryRunStatus.Failed,
                    0, 0, "AuthorityChanged", cancellationToken);
            }

            var seen = 0;
            if (snapshot.Assets.Count != 0)
            {
                transaction.Save("DiscoveryAssets");
            }

            var assetIds = new HashSet<Guid>();
            foreach (var asset in snapshot.Assets)
            {
                if (asset.TenantId != context.Write.TenantId || asset.Source != source ||
                    asset.Id == Guid.Empty || !assetIds.Add(asset.Id) ||
                    (snapshot.Status == DataDiscoveryRunStatus.Complete && asset.DiscoveryStatus != DataDiscoveryStatus.Complete))
                {
                    throw new ArgumentException("Discovery metadata is outside the run scope.", nameof(snapshot));
                }

                DataCatalogueContent.ValidateForStorage(asset);
                var write = await UpsertLockedAsync(connection, transaction, context.Write, asset, null, kind, cancellationToken);
                if (write.Outcome == DataCatalogueWriteOutcome.IdentityConflict)
                {
                    transaction.Rollback("DiscoveryAssets");
                    return await RecordFinishAsync(connection, transaction, context, run, DataDiscoveryRunStatus.Failed,
                        0, 0, "AssetIdentityConflict", cancellationToken);
                }

                await using var sighting = DiscoveryCommand(connection, transaction, context.Write, source,
                    $"""
                    UPDATE dbo.DataCatalogueAssets
                    SET LastSeenRunId = @RunId, LastSeenAt = SYSUTCDATETIME()
                    WHERE {SourceFilter} AND AssetId = @AssetId;
                    """);
                sighting.Parameters.Add("@AssetId", SqlDbType.UniqueIdentifier).Value = asset.Id;
                if (await sighting.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new InvalidOperationException("A discovery sighting could not be recorded.");
                }

                seen++;
            }

            var staled = 0;
            if (status == DataDiscoveryRunStatus.Complete)
            {
                await using var sweep = DiscoveryCommand(connection, transaction, context.Write, source,
                    $"""
                    DECLARE @Missing TABLE (AssetId uniqueidentifier PRIMARY KEY);
                    INSERT @Missing (AssetId)
                    SELECT TOP (@ProbeLimit) AssetId FROM dbo.DataCatalogueAssets
                    WHERE {SourceFilter} AND StaleSinceRunId IS NULL
                      AND (LastSeenRunId IS NULL OR LastSeenRunId <> @RunId);
                    IF (SELECT COUNT(*) FROM @Missing) = @ProbeLimit
                    BEGIN
                        SELECT -1;
                        RETURN;
                    END;

                    UPDATE dbo.DataCatalogueAssets
                    SET StaleSinceRunId = NULL, Version = Version + 1, UpdatedAt = SYSUTCDATETIME(),
                        LastExecutionId = @ExecutionId, LastOperationId = @RunId
                    WHERE {SourceFilter} AND LastSeenRunId = @RunId AND StaleSinceRunId IS NOT NULL;

                    UPDATE a
                    SET StaleSinceRunId = @RunId, Version = Version + 1, UpdatedAt = SYSUTCDATETIME(),
                        LastExecutionId = @ExecutionId, LastOperationId = @RunId
                    FROM dbo.DataCatalogueAssets a
                    WHERE {SourceFilter} AND a.AssetId IN (SELECT AssetId FROM @Missing);
                    DECLARE @Changed int = @@ROWCOUNT;

                    UPDATE dbo.DataCatalogueSources SET DiscoveryAuthorityId = @AuthorityId
                    WHERE {SourceFilter} AND DiscoveryAuthorityId IS NULL;
                    SELECT @Changed;
                    """);
                sweep.Parameters.Add("@ProbeLimit", SqlDbType.Int).Value = DataDiscoverySnapshot.MaximumStaleChanges + 1;
                sweep.Parameters.Add("@AuthorityId", SqlDbType.UniqueIdentifier).Value = snapshot.AuthorityId!.Value;
                staled = (int)(await sweep.ExecuteScalarAsync(cancellationToken)
                    ?? throw new InvalidOperationException("The discovery sweep did not report an outcome."));
                if (staled < 0)
                {
                    staled = 0;
                    status = DataDiscoveryRunStatus.Partial;
                    reason = "StaleChangeLimitReached";
                }
            }

            return await RecordFinishAsync(connection, transaction, context, run, status, seen, staled, reason, cancellationToken);
        }, cancellationToken);
    }

    private async ValueTask<T> InDiscoveryTransactionAsync<T>(DataDiscoveryRunContext context, DataSourceReference source,
        Func<SqlConnection, SqlTransaction, string?, Guid?, Task<T>> action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(context.SubjectId) || context.SubjectId.Length > 256 || context.Write.ActorId.Length > 256)
        {
            throw new ArgumentException("Discovery attribution exceeds the catalogue identity bounds.", nameof(context));
        }

        DataCatalogueContent.ValidateSource(source);
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted, cancellationToken);
        var (kind, authority) = await LockSourceAsync(connection, transaction, context.Write.TenantId, source, cancellationToken);
        if (kind is not null && !StringComparer.Ordinal.Equals(kind, source.Kind.ToString()))
        {
            throw new DataCatalogueAccessDeniedException("SourceIdentityConflict");
        }

        var result = await action(connection, transaction, kind, authority);
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private static async Task<(string? Kind, Guid? Authority)> LockSourceAsync(SqlConnection connection,
        SqlTransaction transaction, Guid tenantId, DataSourceReference source, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            SELECT SourceKind, DiscoveryAuthorityId FROM dbo.DataCatalogueSources WITH (UPDLOCK, HOLDLOCK)
            WHERE TenantId = @TenantId AND ConnectorId = @ConnectorId AND SourceId = @SourceId;
            """, connection, transaction);
        BindSource(command, tenantId, source);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetGuid(1))
            : (null, null);
    }

    private static async Task<(DataDiscoveryRun Run, bool LiveLease)> RequireRunAsync(SqlConnection connection,
        SqlTransaction transaction, DataDiscoveryRunContext context, DataSourceReference source,
        CancellationToken cancellationToken) =>
        await ReadRunAsync(connection, transaction, context, source, cancellationToken)
        ?? throw new KeyNotFoundException("No discovery run exists in the authorised scope.");

    private static async Task<(DataDiscoveryRun Run, bool LiveLease)?> ReadRunAsync(SqlConnection connection,
        SqlTransaction transaction, DataDiscoveryRunContext context, DataSourceReference source,
        CancellationToken cancellationToken)
    {
        await using var command = DiscoveryCommand(connection, transaction, context.Write, source,
            """
            SELECT ConnectorId, SourceId, SourceKind, ExecutionId, ActorId, SubjectId, Status, Attempt,
                   StartedAt, LeaseUntil, FinishedAt, SeenAssets, StaledAssets, ReasonCode,
                   CASE WHEN LeaseUntil > SYSUTCDATETIME() THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END
            FROM dbo.DataDiscoveryRuns WITH (UPDLOCK, HOLDLOCK) WHERE TenantId = @TenantId AND RunId = @RunId;
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        if (reader.GetString(0) != source.ConnectorId || reader.GetString(1) != source.SourceId ||
            reader.GetString(2) != source.Kind.ToString() || reader.GetGuid(3) != context.Write.ExecutionId ||
            reader.GetString(4) != context.Write.ActorId || reader.GetString(5) != context.SubjectId)
        {
            throw new DataCatalogueAccessDeniedException("RunScopeMismatch");
        }

        return (new(context.Write.OperationId, source, ParseEnum<DataDiscoveryRunStatus>(reader.GetString(6)), reader.GetInt32(7),
            reader.GetDateTimeOffset(8), reader.IsDBNull(9) ? null : reader.GetDateTimeOffset(9),
            reader.IsDBNull(10) ? null : reader.GetDateTimeOffset(10), reader.GetInt32(11), reader.GetInt32(12),
            NullableString(reader, 13)), reader.GetBoolean(14));
    }

    private static async Task<DataDiscoveryRun> RecordFinishAsync(SqlConnection connection, SqlTransaction transaction,
        DataDiscoveryRunContext context, DataDiscoveryRun run, DataDiscoveryRunStatus status, int seen, int staled,
        string? reason, CancellationToken cancellationToken)
    {
        await using var command = DiscoveryCommand(connection, transaction, context.Write, run.Source,
            $"""
            UPDATE dbo.DataDiscoveryRuns
            SET Status = @Status, LeaseUntil = NULL, FinishedAt = SYSUTCDATETIME(),
                SeenAssets = @Seen, StaledAssets = @Staled, ReasonCode = @Reason
            WHERE {SourceFilter} AND RunId = @RunId AND Attempt = @Attempt
              AND (@Status = 'Cancelled' OR LeaseUntil > SYSUTCDATETIME());
            """);
        command.Parameters.Add("@Attempt", SqlDbType.Int).Value = run.Attempt;
        command.Parameters.Add("@Status", SqlDbType.VarChar, 16).Value = status.ToString();
        command.Parameters.Add("@Seen", SqlDbType.Int).Value = seen;
        command.Parameters.Add("@Staled", SqlDbType.Int).Value = staled;
        command.Parameters.Add("@Reason", SqlDbType.VarChar, 64).Value = reason is null ? DBNull.Value : reason;
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("The discovery attempt expired before committing; explicitly retry the run.");
        }

        var finished = (await RequireRunAsync(connection, transaction, context, run.Source, cancellationToken)).Run;
        await AuditRunAsync(connection, transaction, context.Write, finished, "Finished", cancellationToken);
        return finished;
    }

    private static SqlCommand DiscoveryCommand(SqlConnection connection, SqlTransaction transaction,
        DataCatalogueWriteContext context, DataSourceReference source, string sql)
    {
        var command = new SqlCommand(sql, connection, transaction);
        BindSource(command, context.TenantId, source);
        command.Parameters.Add("@SourceKind", SqlDbType.VarChar, 32).Value = source.Kind.ToString();
        command.Parameters.Add("@RunId", SqlDbType.UniqueIdentifier).Value = context.OperationId;
        command.Parameters.Add("@ExecutionId", SqlDbType.UniqueIdentifier).Value = context.ExecutionId;
        return command;
    }

    private static Task AuditRunAsync(SqlConnection connection, SqlTransaction transaction,
        DataCatalogueWriteContext context, DataDiscoveryRun run, string transition, CancellationToken cancellationToken)
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["transition"] = transition,
            ["sourceResourceId"] = DataCatalogueContent.SourceResourceId(run.Source),
            ["runId"] = run.RunId.ToString("D"),
            ["status"] = run.Status.ToString(),
            ["attempt"] = run.Attempt.ToString(CultureInfo.InvariantCulture),
            ["seenAssets"] = run.SeenAssets.ToString(CultureInfo.InvariantCulture),
            ["staledAssets"] = run.StaledAssets.ToString(CultureInfo.InvariantCulture)
        };
        if (run.ReasonCode is { } reason)
        {
            attributes["reasonCode"] = reason;
        }

        return SqlServerGoalWorkStore.AppendAuditEventAsync(connection, transaction,
            AuditEvent.CreateUnpersisted(Guid.NewGuid(), context.TenantId, context.ExecutionId, AuditEventKind.DataAccess,
                "DataDiscoveryRun", context.ActorId, run.RunId, AuditEventPhase.Observed, DateTimeOffset.UtcNow, attributes),
            cancellationToken);
    }
}
