using System.Data;
using System.Globalization;
using System.Text;
using Aegis.Audit;
using Aegis.DataContext;
using Microsoft.Data.SqlClient;

namespace Aegis.Persistence;

/// <summary>
/// Tenant-scoped durable metadata catalogue. It stores source aliases, asset and field metadata and
/// lineage only; it never stores endpoints, credentials or source row values. Every write attempt
/// appends a hash-chained audit event in the same transaction as the metadata change.
/// </summary>
public sealed partial class SqlServerDataCatalogue : IDurableDataCatalogue, IDataDiscoveryRunStore
{
    private const int RowsPerInsert = 100;
    private readonly string _connectionString;

    public SqlServerDataCatalogue(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("A SQL Server connection string is required.", nameof(connectionString));
        }

        _connectionString = new SqlConnectionStringBuilder(connectionString).ConnectionString;
    }

    public async ValueTask<DataCatalogueWriteResult> UpsertAssetAsync(
        DataCatalogueWriteContext context,
        IDataAsset asset,
        long? expectedVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(asset);
        if (context.TenantId != asset.TenantId)
        {
            throw new InvalidOperationException("An asset cannot be catalogued outside its tenant.");
        }

        if (expectedVersion < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedVersion), "Expected versions must not be negative.");
        }

        DataCatalogueContent.ValidateForStorage(asset);
        cancellationToken.ThrowIfCancellationRequested();

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            cancellationToken);

        var (existingKind, _) = await LockSourceAsync(connection, transaction, context.TenantId, asset.Source, cancellationToken);
        await using (var busy = DiscoveryCommand(connection, transaction, context, asset.Source,
            """
            SELECT 1 FROM dbo.DataDiscoveryRuns
            WHERE TenantId = @TenantId AND ConnectorId = @ConnectorId AND SourceId = @SourceId
              AND SourceKind = @SourceKind AND Status = 'Running' AND LeaseUntil > SYSUTCDATETIME();
            """))
        {
            if (await busy.ExecuteScalarAsync(cancellationToken) is not null)
            {
                throw new InvalidOperationException("A governed discovery attempt is active for this source.");
            }
        }

        var result = await UpsertLockedAsync(connection, transaction, context, asset, expectedVersion, existingKind, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private static async Task<DataCatalogueWriteResult> UpsertLockedAsync(
        SqlConnection connection, SqlTransaction transaction, DataCatalogueWriteContext context,
        IDataAsset asset, long? expectedVersion, string? existingKind, CancellationToken cancellationToken)
    {
        var source = asset.Source;
        var contentSha256 = DataCatalogueContent.ComputeSha256(asset);
        (long Version, string Hash, string ConnectorId, string SourceId, string SourceKind)? current = null;
        await using (var assetCommand = new SqlCommand(
            """
            SELECT Version, ContentSha256, ConnectorId, SourceId, SourceKind
            FROM dbo.DataCatalogueAssets WITH (UPDLOCK, HOLDLOCK)
            WHERE TenantId = @TenantId AND AssetId = @AssetId;
            """,
            connection,
            transaction))
        {
            assetCommand.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = asset.TenantId;
            assetCommand.Parameters.Add("@AssetId", SqlDbType.UniqueIdentifier).Value = asset.Id;
            await using var reader = await assetCommand.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                current = (reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4));
            }
        }

        DataCatalogueWriteOutcome outcome;
        long version;
        if ((existingKind is not null && !StringComparer.Ordinal.Equals(existingKind, source.Kind.ToString())) ||
            (current is { } bound &&
             (!StringComparer.Ordinal.Equals(bound.ConnectorId, source.ConnectorId) ||
              !StringComparer.Ordinal.Equals(bound.SourceId, source.SourceId) ||
              !StringComparer.Ordinal.Equals(bound.SourceKind, source.Kind.ToString()))))
        {
            outcome = DataCatalogueWriteOutcome.IdentityConflict;
            version = current?.Version ?? 0;
        }
        else if (current is { } unchanged && StringComparer.Ordinal.Equals(unchanged.Hash, contentSha256))
        {
            outcome = DataCatalogueWriteOutcome.Unchanged;
            version = unchanged.Version;
        }
        else if (expectedVersion is { } expected && expected != (current?.Version ?? 0))
        {
            outcome = DataCatalogueWriteOutcome.VersionConflict;
            version = current?.Version ?? 0;
        }
        else
        {
            if (existingKind is null)
            {
                await InsertSourceAsync(connection, transaction, context, source, cancellationToken);
            }

            if (current is { } existing)
            {
                version = checked(existing.Version + 1);
                await UpdateAssetAsync(connection, transaction, context, asset, version, contentSha256, cancellationToken);
                await DeleteChildrenAsync(connection, transaction, asset, cancellationToken);
                outcome = DataCatalogueWriteOutcome.Updated;
            }
            else
            {
                version = 1;
                await InsertAssetAsync(connection, transaction, context, asset, contentSha256, cancellationToken);
                outcome = DataCatalogueWriteOutcome.Created;
            }

            await InsertFieldsAsync(connection, transaction, asset, cancellationToken);
            await InsertLineageAsync(connection, transaction, asset, cancellationToken);
        }

        var attributes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["operation"] = "CatalogueUpsert",
            ["assetId"] = asset.Id.ToString("D"),
            ["sourceResourceId"] = DataCatalogueContent.SourceResourceId(source),
            ["outcome"] = outcome.ToString(),
            ["version"] = version.ToString(CultureInfo.InvariantCulture),
            ["contentSha256"] = contentSha256,
            ["fieldCount"] = asset.Fields.Count.ToString(CultureInfo.InvariantCulture),
            ["lineageCount"] = asset.Lineage.Count.ToString(CultureInfo.InvariantCulture)
        };
        if (expectedVersion is { } supplied)
        {
            attributes["expectedVersion"] = supplied.ToString(CultureInfo.InvariantCulture);
        }

        await SqlServerGoalWorkStore.AppendAuditEventAsync(
            connection,
            transaction,
            AuditEvent.CreateUnpersisted(
                Guid.NewGuid(),
                context.TenantId,
                context.ExecutionId,
                AuditEventKind.DataAccess,
                "DataCatalogueWrite",
                context.ActorId,
                context.OperationId,
                AuditEventPhase.Observed,
                DateTimeOffset.UtcNow,
                attributes),
            cancellationToken);
        return new DataCatalogueWriteResult(asset.Id, outcome, version, contentSha256);
    }

    public async ValueTask<IReadOnlyList<IDataAsset>> GetAssetsAsync(
        Guid tenantId,
        IReadOnlyCollection<Guid> assetIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assetIds);
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("A tenant identifier is required.", nameof(tenantId));
        }

        var ids = assetIds.Distinct().ToArray();
        if (ids.Contains(Guid.Empty) || ids.Length > DataCatalogueLimits.MaximumReadBatch)
        {
            throw new ArgumentException(
                $"Catalogue reads accept up to {DataCatalogueLimits.MaximumReadBatch} non-empty asset identifiers.",
                nameof(assetIds));
        }

        if (ids.Length == 0)
        {
            return Array.Empty<IDataAsset>();
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        // Repeatable read keeps each asset row stable while its fields and lineage are read; writers
        // update the asset row before replacing its children, so readers never mix two versions.
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.RepeatableRead,
            cancellationToken);
        var idList = string.Join(", ", ids.Select((_, index) => $"@Asset{index}"));
        await using var command = new SqlCommand(
            $"""
            SELECT AssetId, ConnectorId, SourceId, SourceKind, Name, Description, SemanticDescription,
                   BusinessMeaning, Owner, Classification, DiscoveryStatus, ProvenanceMethod, ObservedAt, Confidence
            FROM dbo.DataCatalogueAssets
            WHERE TenantId = @TenantId AND AssetId IN ({idList}) AND StaleSinceRunId IS NULL;
            SELECT AssetId, FieldId, Name, DataType, Description, BusinessMeaning, Classification,
                   ProvenanceMethod, ObservedAt, Confidence
            FROM dbo.DataCatalogueFields
            WHERE TenantId = @TenantId AND AssetId IN ({idList})
            ORDER BY AssetId, Ordinal;
            SELECT TargetAssetId, SourceAssetId, SourceFieldId, TargetFieldId, LineageKind,
                   ProvenanceMethod, ObservedAt, Confidence
            FROM dbo.DataCatalogueLineage
            WHERE TenantId = @TenantId AND TargetAssetId IN ({idList})
            ORDER BY TargetAssetId, Ordinal;
            """,
            connection,
            transaction);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = tenantId;
        for (var index = 0; index < ids.Length; index++)
        {
            command.Parameters.Add($"@Asset{index}", SqlDbType.UniqueIdentifier).Value = ids[index];
        }

        var assets = new Dictionary<Guid, AssetRow>();
        var fields = new Dictionary<Guid, List<IDataField>>();
        var lineage = new Dictionary<Guid, List<IDataLineage>>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var source = new DataSourceReference(
                    reader.GetString(1),
                    reader.GetString(2),
                    ParseEnum<DataSourceKind>(reader.GetString(3)));
                assets.Add(reader.GetGuid(0), new AssetRow(
                    source,
                    reader.GetString(4),
                    NullableString(reader, 5),
                    NullableString(reader, 6),
                    NullableString(reader, 7),
                    NullableString(reader, 8),
                    ParseEnum<DataClassification>(reader.GetString(9)),
                    ParseEnum<DataDiscoveryStatus>(reader.GetString(10)),
                    new DataMetadataProvenance(
                        source,
                        ParseEnum<DataMetadataMethod>(reader.GetString(11)),
                        reader.GetDateTimeOffset(12),
                        reader.GetDecimal(13))));
            }

            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                // A concurrently created asset can expose committed children after its row was read;
                // children without a row in this snapshot are ignored rather than mixed in.
                var assetId = reader.GetGuid(0);
                if (!assets.TryGetValue(assetId, out var row))
                {
                    continue;
                }

                Append(fields, assetId, new DataField(
                    tenantId,
                    assetId,
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    ParseEnum<DataClassification>(reader.GetString(6)),
                    new DataMetadataProvenance(
                        row.Source,
                        ParseEnum<DataMetadataMethod>(reader.GetString(7)),
                        reader.GetDateTimeOffset(8),
                        reader.GetDecimal(9)),
                    NullableString(reader, 4),
                    NullableString(reader, 5)));
            }

            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var assetId = reader.GetGuid(0);
                if (!assets.TryGetValue(assetId, out var row))
                {
                    continue;
                }

                Append(lineage, assetId, new DataLineage(
                    tenantId,
                    reader.GetGuid(1),
                    reader.IsDBNull(2) ? null : reader.GetGuid(2),
                    assetId,
                    reader.IsDBNull(3) ? null : reader.GetGuid(3),
                    ParseEnum<DataLineageKind>(reader.GetString(4)),
                    new DataMetadataProvenance(
                        row.Source,
                        ParseEnum<DataMetadataMethod>(reader.GetString(5)),
                        reader.GetDateTimeOffset(6),
                        reader.GetDecimal(7))));
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return Array.AsReadOnly(ids
            .Where(assets.ContainsKey)
            .Select(id =>
            {
                var row = assets[id];
                return (IDataAsset)new DataAsset(
                    tenantId,
                    id,
                    row.Source,
                    row.Name,
                    row.Classification,
                    row.Status,
                    row.Provenance,
                    fields.GetValueOrDefault(id),
                    lineage.GetValueOrDefault(id),
                    row.Description,
                    row.SemanticDescription,
                    row.BusinessMeaning,
                    row.Owner);
            })
            .ToArray());
    }

    public ValueTask<DataCataloguePage> ListAssetsAsync(
        Guid tenantId,
        DataSourceReference source,
        Guid? after,
        int pageSize,
        CancellationToken cancellationToken = default) =>
        ListAssetsCoreAsync(tenantId, source, after, pageSize, staleOnly: false, cancellationToken);

    public ValueTask<DataCataloguePage> ListStaleAssetsAsync(
        Guid tenantId, DataSourceReference source, Guid? after, int pageSize, CancellationToken cancellationToken) =>
        ListAssetsCoreAsync(tenantId, source, after, pageSize, staleOnly: true, cancellationToken);

    private async ValueTask<DataCataloguePage> ListAssetsCoreAsync(
        Guid tenantId, DataSourceReference source, Guid? after, int pageSize, bool staleOnly,
        CancellationToken cancellationToken)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("A tenant identifier is required.", nameof(tenantId));
        }

        DataCatalogueContent.ValidateSource(source);
        if (after == Guid.Empty)
        {
            throw new ArgumentException("A continuation cursor must not be empty.", nameof(after));
        }

        if (pageSize is < 1 or > DataCatalogueLimits.MaximumPageSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pageSize),
                $"Page size must be between one and {DataCatalogueLimits.MaximumPageSize}.");
        }

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            """
            SELECT TOP (@Take) AssetId, Name, Classification, DiscoveryStatus, FieldCount, LineageCount, Version, UpdatedAt,
                LastSeenAt, LastSeenRunId, StaleSinceRunId
            FROM dbo.DataCatalogueAssets
            WHERE TenantId = @TenantId AND ConnectorId = @ConnectorId AND SourceId = @SourceId
              AND SourceKind = @SourceKind AND (@After IS NULL OR AssetId > @After)
              AND ((@StaleOnly = 0 AND StaleSinceRunId IS NULL) OR (@StaleOnly = 1 AND StaleSinceRunId IS NOT NULL))
            ORDER BY AssetId;
            """,
            connection);
        BindSource(command, tenantId, source);
        command.Parameters.Add("@SourceKind", SqlDbType.VarChar, 32).Value = source.Kind.ToString();
        command.Parameters.Add("@Take", SqlDbType.Int).Value = pageSize + 1;
        command.Parameters.Add("@StaleOnly", SqlDbType.Bit).Value = staleOnly;
        command.Parameters.Add("@After", SqlDbType.UniqueIdentifier).Value = after.HasValue ? after.Value : DBNull.Value;
        var items = new List<DataCatalogueAssetSummary>(pageSize + 1);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                items.Add(new DataCatalogueAssetSummary(
                    reader.GetGuid(0),
                    source,
                    reader.GetString(1),
                    ParseEnum<DataClassification>(reader.GetString(2)),
                    ParseEnum<DataDiscoveryStatus>(reader.GetString(3)),
                    reader.GetInt32(4),
                    reader.GetInt32(5),
                    reader.GetInt64(6),
                    reader.GetDateTimeOffset(7),
                    reader.IsDBNull(8) ? null : reader.GetDateTimeOffset(8),
                    reader.IsDBNull(9) ? null : reader.GetGuid(9),
                    reader.IsDBNull(10) ? null : reader.GetGuid(10)));
            }
        }

        if (items.Count <= pageSize)
        {
            return new DataCataloguePage(items, null);
        }

        items.RemoveAt(items.Count - 1);
        return new DataCataloguePage(items, items[^1].AssetId);
    }

    private static async Task InsertSourceAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        DataCatalogueWriteContext context,
        DataSourceReference source,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            INSERT dbo.DataCatalogueSources (TenantId, ConnectorId, SourceId, SourceKind, FirstCataloguedAt, FirstExecutionId)
            VALUES (@TenantId, @ConnectorId, @SourceId, @SourceKind, SYSUTCDATETIME(), @ExecutionId);
            """,
            connection,
            transaction);
        BindSource(command, context.TenantId, source);
        command.Parameters.Add("@SourceKind", SqlDbType.VarChar, 32).Value = source.Kind.ToString();
        command.Parameters.Add("@ExecutionId", SqlDbType.UniqueIdentifier).Value = context.ExecutionId;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertAssetAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        DataCatalogueWriteContext context,
        IDataAsset asset,
        string contentSha256,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            INSERT dbo.DataCatalogueAssets
                (TenantId, AssetId, ConnectorId, SourceId, SourceKind, Name, Description, SemanticDescription,
                 BusinessMeaning, Owner, Classification, DiscoveryStatus, ProvenanceMethod, ObservedAt, Confidence,
                 FieldCount, LineageCount, Version, ContentSha256, CreatedAt, UpdatedAt, LastExecutionId, LastOperationId)
            VALUES
                (@TenantId, @AssetId, @ConnectorId, @SourceId, @SourceKind, @Name, @Description, @SemanticDescription,
                 @BusinessMeaning, @Owner, @Classification, @DiscoveryStatus, @Method, @ObservedAt, @Confidence,
                 @FieldCount, @LineageCount, 1, @ContentSha256, SYSUTCDATETIME(), SYSUTCDATETIME(), @ExecutionId, @OperationId);
            """,
            connection,
            transaction);
        BindAsset(command, context, asset, contentSha256);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpdateAssetAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        DataCatalogueWriteContext context,
        IDataAsset asset,
        long version,
        string contentSha256,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            UPDATE dbo.DataCatalogueAssets
            SET Name = @Name, Description = @Description, SemanticDescription = @SemanticDescription,
                BusinessMeaning = @BusinessMeaning, Owner = @Owner, Classification = @Classification,
                DiscoveryStatus = @DiscoveryStatus, ProvenanceMethod = @Method, ObservedAt = @ObservedAt,
                Confidence = @Confidence, FieldCount = @FieldCount, LineageCount = @LineageCount, Version = @Version,
                ContentSha256 = @ContentSha256, UpdatedAt = SYSUTCDATETIME(), LastExecutionId = @ExecutionId,
                LastOperationId = @OperationId
            WHERE TenantId = @TenantId AND AssetId = @AssetId AND Version = @Version - 1
              AND ConnectorId = @ConnectorId AND SourceId = @SourceId AND SourceKind = @SourceKind;
            """,
            connection,
            transaction);
        BindAsset(command, context, asset, contentSha256);
        command.Parameters.Add("@Version", SqlDbType.BigInt).Value = version;
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("The catalogued asset changed during the locked update.");
        }
    }

    private static async Task DeleteChildrenAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        IDataAsset asset,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(
            """
            DELETE FROM dbo.DataCatalogueFields WHERE TenantId = @TenantId AND AssetId = @AssetId;
            DELETE FROM dbo.DataCatalogueLineage WHERE TenantId = @TenantId AND TargetAssetId = @AssetId;
            """,
            connection,
            transaction);
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = asset.TenantId;
        command.Parameters.Add("@AssetId", SqlDbType.UniqueIdentifier).Value = asset.Id;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertFieldsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        IDataAsset asset,
        CancellationToken cancellationToken)
    {
        for (var offset = 0; offset < asset.Fields.Count; offset += RowsPerInsert)
        {
            var batch = asset.Fields.Skip(offset).Take(RowsPerInsert).ToArray();
            var sql = new StringBuilder(
                """
                INSERT dbo.DataCatalogueFields
                    (TenantId, AssetId, FieldId, Ordinal, Name, DataType, Description, BusinessMeaning,
                     Classification, ProvenanceMethod, ObservedAt, Confidence)
                VALUES
                """);
            await using var command = new SqlCommand { Connection = connection, Transaction = transaction };
            command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = asset.TenantId;
            command.Parameters.Add("@AssetId", SqlDbType.UniqueIdentifier).Value = asset.Id;
            for (var index = 0; index < batch.Length; index++)
            {
                var field = batch[index];
                var p = $"@F{index}";
                sql.Append(index == 0 ? "\n" : ",\n").Append(CultureInfo.InvariantCulture,
                    $"(@TenantId, @AssetId, {p}Id, {p}Ordinal, {p}Name, {p}Type, {p}Description, {p}Meaning, {p}Classification, {p}Method, {p}ObservedAt, {p}Confidence)");
                command.Parameters.Add($"{p}Id", SqlDbType.UniqueIdentifier).Value = field.Id;
                command.Parameters.Add($"{p}Ordinal", SqlDbType.Int).Value = offset + index;
                command.Parameters.Add($"{p}Name", SqlDbType.NVarChar, DataCatalogueLimits.MaximumNameLength).Value = field.Name;
                command.Parameters.Add($"{p}Type", SqlDbType.NVarChar, DataCatalogueLimits.MaximumDataTypeLength).Value = field.DataType;
                AddText(command, $"{p}Description", field.Description, DataCatalogueLimits.MaximumTextLength);
                AddText(command, $"{p}Meaning", field.BusinessMeaning, DataCatalogueLimits.MaximumTextLength);
                command.Parameters.Add($"{p}Classification", SqlDbType.VarChar, 16).Value = field.Classification.ToString();
                AddProvenance(command, p, field.Provenance);
            }

            command.CommandText = sql.Append(';').ToString();
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task InsertLineageAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        IDataAsset asset,
        CancellationToken cancellationToken)
    {
        for (var offset = 0; offset < asset.Lineage.Count; offset += RowsPerInsert)
        {
            var batch = asset.Lineage.Skip(offset).Take(RowsPerInsert).ToArray();
            var sql = new StringBuilder(
                """
                INSERT dbo.DataCatalogueLineage
                    (TenantId, TargetAssetId, Ordinal, SourceAssetId, SourceFieldId, TargetFieldId, LineageKind,
                     ProvenanceMethod, ObservedAt, Confidence)
                VALUES
                """);
            await using var command = new SqlCommand { Connection = connection, Transaction = transaction };
            command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = asset.TenantId;
            command.Parameters.Add("@AssetId", SqlDbType.UniqueIdentifier).Value = asset.Id;
            for (var index = 0; index < batch.Length; index++)
            {
                var edge = batch[index];
                var p = $"@L{index}";
                sql.Append(index == 0 ? "\n" : ",\n").Append(CultureInfo.InvariantCulture,
                    $"(@TenantId, @AssetId, {p}Ordinal, {p}SourceAsset, {p}SourceField, {p}TargetField, {p}Kind, {p}Method, {p}ObservedAt, {p}Confidence)");
                command.Parameters.Add($"{p}Ordinal", SqlDbType.Int).Value = offset + index;
                command.Parameters.Add($"{p}SourceAsset", SqlDbType.UniqueIdentifier).Value = edge.SourceAssetId;
                command.Parameters.Add($"{p}SourceField", SqlDbType.UniqueIdentifier).Value =
                    edge.SourceFieldId.HasValue ? edge.SourceFieldId.Value : DBNull.Value;
                command.Parameters.Add($"{p}TargetField", SqlDbType.UniqueIdentifier).Value =
                    edge.TargetFieldId.HasValue ? edge.TargetFieldId.Value : DBNull.Value;
                command.Parameters.Add($"{p}Kind", SqlDbType.VarChar, 24).Value = edge.Kind.ToString();
                AddProvenance(command, p, edge.Provenance);
            }

            command.CommandText = sql.Append(';').ToString();
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static void BindAsset(
        SqlCommand command,
        DataCatalogueWriteContext context,
        IDataAsset asset,
        string contentSha256)
    {
        BindSource(command, asset.TenantId, asset.Source);
        command.Parameters.Add("@AssetId", SqlDbType.UniqueIdentifier).Value = asset.Id;
        command.Parameters.Add("@SourceKind", SqlDbType.VarChar, 32).Value = asset.Source.Kind.ToString();
        command.Parameters.Add("@Name", SqlDbType.NVarChar, DataCatalogueLimits.MaximumNameLength).Value = asset.Name;
        AddText(command, "@Description", asset.Description, DataCatalogueLimits.MaximumTextLength);
        AddText(command, "@SemanticDescription", asset.SemanticDescription, DataCatalogueLimits.MaximumTextLength);
        AddText(command, "@BusinessMeaning", asset.BusinessMeaning, DataCatalogueLimits.MaximumTextLength);
        AddText(command, "@Owner", asset.Owner, DataCatalogueLimits.MaximumOwnerLength);
        command.Parameters.Add("@Classification", SqlDbType.VarChar, 16).Value = asset.Classification.ToString();
        command.Parameters.Add("@DiscoveryStatus", SqlDbType.VarChar, 16).Value = asset.DiscoveryStatus.ToString();
        AddProvenance(command, "@", asset.Provenance);
        command.Parameters.Add("@FieldCount", SqlDbType.Int).Value = asset.Fields.Count;
        command.Parameters.Add("@LineageCount", SqlDbType.Int).Value = asset.Lineage.Count;
        command.Parameters.Add("@ContentSha256", SqlDbType.Char, 64).Value = contentSha256;
        command.Parameters.Add("@ExecutionId", SqlDbType.UniqueIdentifier).Value = context.ExecutionId;
        command.Parameters.Add("@OperationId", SqlDbType.UniqueIdentifier).Value = context.OperationId;
    }

    private static void BindSource(SqlCommand command, Guid tenantId, DataSourceReference source)
    {
        command.Parameters.Add("@TenantId", SqlDbType.UniqueIdentifier).Value = tenantId;
        command.Parameters.Add("@ConnectorId", SqlDbType.VarChar, DataCatalogueLimits.MaximumAliasLength).Value = source.ConnectorId;
        command.Parameters.Add("@SourceId", SqlDbType.VarChar, DataCatalogueLimits.MaximumAliasLength).Value = source.SourceId;
    }

    private static void AddProvenance(SqlCommand command, string prefix, DataMetadataProvenance provenance)
    {
        command.Parameters.Add($"{prefix}Method", SqlDbType.VarChar, 24).Value = provenance.Method.ToString();
        var observedAt = command.Parameters.Add($"{prefix}ObservedAt", SqlDbType.DateTimeOffset);
        observedAt.Scale = 7;
        observedAt.Value = provenance.ObservedAt;
        var confidence = command.Parameters.Add($"{prefix}Confidence", SqlDbType.Decimal);
        confidence.Precision = 5;
        confidence.Scale = 4;
        confidence.Value = provenance.Confidence;
    }

    private static void AddText(SqlCommand command, string name, string? value, int size) =>
        command.Parameters.Add(name, SqlDbType.NVarChar, size).Value = value is null ? DBNull.Value : value;

    private static string? NullableString(SqlDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetString(index);

    private static T ParseEnum<T>(string value) where T : struct, Enum =>
        Enum.TryParse<T>(value, ignoreCase: false, out var parsed) &&
        StringComparer.Ordinal.Equals(parsed.ToString(), value)
            ? parsed
            : throw new InvalidOperationException("The catalogue contains an unrecognised enumeration value.");

    private static void Append<T>(Dictionary<Guid, List<T>> values, Guid key, T value)
    {
        if (!values.TryGetValue(key, out var list))
        {
            list = [];
            values.Add(key, list);
        }

        list.Add(value);
    }

    private sealed record AssetRow(
        DataSourceReference Source,
        string Name,
        string? Description,
        string? SemanticDescription,
        string? BusinessMeaning,
        string? Owner,
        DataClassification Classification,
        DataDiscoveryStatus Status,
        DataMetadataProvenance Provenance);
}
