using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Aegis.DataContext;
using Microsoft.Data.SqlClient;

namespace Aegis.DataDiscovery;

/// <summary>
/// Operator registration of one SQL Server database as a tenant-bound metadata source. The
/// connection string is never part of the registration: <see cref="ConnectionStringReference"/>
/// names the external configuration or secret-store key that holds it.
/// </summary>
public sealed record SqlServerMetadataSource
{
    public const int DefaultMaximumAssets = 200;
    public const int MaximumAssetsLimit = 1_000;
    public const int MaximumSchemas = 32;

    public Guid TenantId { get; }
    public string SourceId { get; }
    public string ConnectionStringReference { get; }
    public IReadOnlyList<string> Schemas { get; }
    public int MaximumAssets { get; }
    public DataClassification DefaultClassification { get; }

    public SqlServerMetadataSource(
        Guid tenantId,
        string sourceId,
        string connectionStringReference,
        IEnumerable<string>? schemas = null,
        int maximumAssets = DefaultMaximumAssets,
        DataClassification defaultClassification = DataClassification.Unknown)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("A source registration must be bound to a tenant.", nameof(tenantId));
        }

        DataCatalogueContent.ValidateSource(new DataSourceReference("registration", sourceId, DataSourceKind.SqlServer));
        if (string.IsNullOrWhiteSpace(connectionStringReference) ||
            connectionStringReference.Length > 256 ||
            connectionStringReference.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character is not '_' and not '.' and not ':' and not '-'))
        {
            throw new ArgumentException(
                "The connection string reference must name a configuration key, not contain a connection string.",
                nameof(connectionStringReference));
        }

        var schemaList = (schemas ?? Array.Empty<string>()).ToArray();
        if (schemaList.Length > MaximumSchemas ||
            schemaList.Any(schema => string.IsNullOrWhiteSpace(schema) || schema.Length > 128 || schema.Any(char.IsControl)) ||
            schemaList.Distinct(StringComparer.Ordinal).Count() != schemaList.Length)
        {
            throw new ArgumentException($"Up to {MaximumSchemas} distinct, bounded schema names may be listed.", nameof(schemas));
        }

        if (maximumAssets is < 1 or > MaximumAssetsLimit)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumAssets), $"Maximum assets must be between one and {MaximumAssetsLimit}.");
        }

        if (!Enum.IsDefined(defaultClassification))
        {
            throw new ArgumentOutOfRangeException(nameof(defaultClassification));
        }

        TenantId = tenantId;
        SourceId = sourceId;
        ConnectionStringReference = connectionStringReference;
        Schemas = Array.AsReadOnly(schemaList);
        MaximumAssets = maximumAssets;
        DefaultClassification = defaultClassification;
    }
}

/// <summary>
/// Discovers table and view metadata from SQL Server system catalogue views only. It never selects
/// from user tables, so no row values are read. Visibility follows the login's metadata permissions
/// (for example <c>VIEW DEFINITION</c>); no <c>SELECT</c> permission on user data is required.
/// Classification is not inferred: assets and fields receive the registration's default, which is
/// <see cref="DataClassification.Unknown"/> unless an operator chooses otherwise.
/// </summary>
public sealed class SqlServerMetadataConnector : IDataConnector
{
    public const string DefaultConnectorId = "sqlserver";
    private const int CommandTimeoutSeconds = 30;
    private readonly IReadOnlyDictionary<(Guid TenantId, string SourceId), SqlServerMetadataSource> _sources;
    private readonly Func<string, string?> _resolveConnectionString;
    private readonly TimeProvider _timeProvider;

    public SqlServerMetadataConnector(
        string connectorId,
        IEnumerable<SqlServerMetadataSource> sources,
        Func<string, string?> resolveConnectionString,
        TimeProvider? timeProvider = null)
    {
        DataCatalogueContent.ValidateSource(new DataSourceReference(connectorId, "registration", DataSourceKind.SqlServer));
        ArgumentNullException.ThrowIfNull(sources);
        _resolveConnectionString = resolveConnectionString ?? throw new ArgumentNullException(nameof(resolveConnectionString));
        _timeProvider = timeProvider ?? TimeProvider.System;
        var map = new Dictionary<(Guid, string), SqlServerMetadataSource>();
        foreach (var source in sources)
        {
            ArgumentNullException.ThrowIfNull(source);
            if (!map.TryAdd((source.TenantId, source.SourceId), source))
            {
                throw new ArgumentException("A tenant's SQL Server source can be registered only once.", nameof(sources));
            }
        }

        ConnectorId = connectorId;
        _sources = map;
    }

    public string ConnectorId { get; }

    public IReadOnlyCollection<DataSourceKind> SupportedSourceKinds { get; } = [DataSourceKind.SqlServer];

    public async ValueTask<DataConnectorDiscoveryBatch> DiscoverAsync(
        DataConnectorDiscoveryRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var results = new List<DataConnectorDiscoveryResult>(request.Sources.Count);
        foreach (var source in request.Sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!StringComparer.Ordinal.Equals(source.ConnectorId, ConnectorId) ||
                source.Kind != DataSourceKind.SqlServer ||
                !_sources.TryGetValue((request.Scope.TenantId, source.SourceId), out var registration))
            {
                results.Add(Issue(source, DataDiscoveryStatus.Unsupported, "SourceNotRegistered", retryable: false));
                continue;
            }

            string connectionString;
            try
            {
                var resolved = _resolveConnectionString(registration.ConnectionStringReference);
                if (string.IsNullOrWhiteSpace(resolved))
                {
                    results.Add(Issue(source, DataDiscoveryStatus.Failed, "ConnectionReferenceUnresolved", retryable: false));
                    continue;
                }

                connectionString = new SqlConnectionStringBuilder(resolved)
                {
                    ApplicationName = "Aegis.DataCatalogue.Metadata",
                    ApplicationIntent = ApplicationIntent.ReadOnly
                }.ConnectionString;
            }
            catch (Exception exception) when (exception is ArgumentException or FormatException or KeyNotFoundException)
            {
                // The exception text can echo connection string content, so only a fixed code is returned.
                results.Add(Issue(source, DataDiscoveryStatus.Failed, "ConnectionReferenceInvalid", retryable: false));
                continue;
            }

            try
            {
                results.Add(await DiscoverSourceAsync(
                    request.Scope.TenantId,
                    source,
                    registration,
                    connectionString,
                    Math.Min(registration.MaximumAssets, request.MaximumAssetsPerSource ?? registration.MaximumAssets),
                    cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is SqlException or InvalidOperationException or TimeoutException)
            {
                results.Add(Issue(source, DataDiscoveryStatus.Failed, "SourceUnavailable", retryable: true));
            }
            catch (ArgumentException)
            {
                results.Add(Issue(source, DataDiscoveryStatus.Failed, "MetadataRejected", retryable: false));
            }
        }

        return new DataConnectorDiscoveryBatch(results);
    }

    private async ValueTask<DataConnectorDiscoveryResult> DiscoverSourceAsync(
        Guid tenantId,
        DataSourceReference source,
        SqlServerMetadataSource registration,
        string connectionString,
        int maximumAssets,
        CancellationToken cancellationToken)
    {
        var observedAt = _timeProvider.GetUtcNow();
        var provenance = new DataMetadataProvenance(source, DataMetadataMethod.NativeSchema, observedAt, 1m);
        var schemaFilter = registration.Schemas.Count == 0
            ? string.Empty
            : $" AND s.name IN ({string.Join(", ", registration.Schemas.Select((_, index) => $"@Schema{index}"))})";
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(
            $"""
            SET NOCOUNT ON;
            DECLARE @Objects TABLE
            (
                ObjectId int NOT NULL PRIMARY KEY,
                SchemaName sysname NOT NULL,
                ObjectName sysname NOT NULL,
                ObjectType char(2) NOT NULL,
                Description nvarchar(2048) NULL
            );
            INSERT @Objects (ObjectId, SchemaName, ObjectName, ObjectType, Description)
            SELECT TOP (@Take) o.object_id, s.name, o.name, o.type,
                   LEFT(CONVERT(nvarchar(max), ep.value), 2048)
            FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            LEFT JOIN sys.extended_properties ep
                ON ep.class = 1 AND ep.major_id = o.object_id AND ep.minor_id = 0 AND ep.name = N'MS_Description'
            WHERE o.type IN ('U', 'V') AND o.is_ms_shipped = 0{schemaFilter}
            ORDER BY s.name, o.name;
            SELECT ObjectId, SchemaName, ObjectName, ObjectType, Description FROM @Objects ORDER BY SchemaName, ObjectName;
            SELECT c.object_id, c.name, t.name, c.max_length, c.precision, c.scale,
                   LEFT(CONVERT(nvarchar(max), ep.value), 2048)
            FROM sys.columns c
            JOIN @Objects o ON o.ObjectId = c.object_id
            JOIN sys.types t ON t.user_type_id = c.user_type_id
            LEFT JOIN sys.extended_properties ep
                ON ep.class = 1 AND ep.major_id = c.object_id AND ep.minor_id = c.column_id AND ep.name = N'MS_Description'
            ORDER BY c.object_id, c.column_id;
            SELECT DISTINCT d.referencing_id, d.referenced_id
            FROM sys.sql_expression_dependencies d
            JOIN @Objects v ON v.ObjectId = d.referencing_id AND v.ObjectType = 'V'
            JOIN @Objects r ON r.ObjectId = d.referenced_id
            WHERE d.referencing_minor_id = 0 AND d.referenced_id <> d.referencing_id;
            """,
            connection)
        {
            CommandTimeout = CommandTimeoutSeconds
        };
        command.Parameters.Add("@Take", SqlDbType.Int).Value = maximumAssets + 1;
        for (var index = 0; index < registration.Schemas.Count; index++)
        {
            command.Parameters.Add($"@Schema{index}", SqlDbType.NVarChar, 128).Value = registration.Schemas[index];
        }

        var objects = new List<(int ObjectId, string Schema, string Name, bool IsView, string? Description)>();
        var columns = new Dictionary<int, List<(string Name, string Type, string? Description)>>();
        var dependencies = new List<(int View, int Referenced)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                objects.Add((
                    reader.GetInt32(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3).Trim() == "V",
                    reader.IsDBNull(4) ? null : reader.GetString(4)));
            }

            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var objectId = reader.GetInt32(0);
                if (!columns.TryGetValue(objectId, out var list))
                {
                    list = [];
                    columns.Add(objectId, list);
                }

                list.Add((
                    reader.GetString(1),
                    FormatType(reader.GetString(2), reader.GetInt16(3), reader.GetByte(4), reader.GetByte(5)),
                    reader.IsDBNull(6) ? null : reader.GetString(6)));
            }

            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                dependencies.Add((reader.GetInt32(0), reader.GetInt32(1)));
            }
        }

        var truncated = objects.Count > maximumAssets;
        var selected = objects.Take(maximumAssets).ToArray();
        var assetIds = selected.ToDictionary(
            item => item.ObjectId,
            item => StableId(tenantId, source, "asset", item.Schema, item.Name));
        var assets = new List<IDataAsset>(selected.Length);
        foreach (var item in selected)
        {
            var assetId = assetIds[item.ObjectId];
            var objectColumns = columns.GetValueOrDefault(item.ObjectId) ?? [];
            var fieldsTruncated = objectColumns.Count > DataCatalogueLimits.MaximumFieldsPerAsset;
            var fields = objectColumns
                .Take(DataCatalogueLimits.MaximumFieldsPerAsset)
                .Select(column => (IDataField)new DataField(
                    tenantId,
                    assetId,
                    StableId(tenantId, source, "field", item.Schema, item.Name, column.Name),
                    Bounded(column.Name, DataCatalogueLimits.MaximumNameLength, multiline: false)!,
                    column.Type,
                    registration.DefaultClassification,
                    provenance,
                    description: Bounded(column.Description, DataCatalogueLimits.MaximumTextLength, multiline: true)))
                .ToArray();
            var lineage = dependencies
                .Where(dependency => dependency.View == item.ObjectId && assetIds.ContainsKey(dependency.Referenced))
                .Select(dependency => (IDataLineage)new DataLineage(
                    tenantId,
                    assetIds[dependency.Referenced],
                    null,
                    assetId,
                    null,
                    DataLineageKind.DerivedFrom,
                    provenance))
                .ToArray();
            assets.Add(new DataAsset(
                tenantId,
                assetId,
                source,
                Bounded($"{item.Schema}.{item.Name}", DataCatalogueLimits.MaximumNameLength, multiline: false)!,
                registration.DefaultClassification,
                fieldsTruncated ? DataDiscoveryStatus.Partial : DataDiscoveryStatus.Complete,
                provenance,
                fields,
                lineage,
                description: Bounded(item.Description, DataCatalogueLimits.MaximumTextLength, multiline: true),
                semanticDescription: item.IsView ? "SQL Server view" : "SQL Server table"));
        }

        return new DataConnectorDiscoveryResult(
            source,
            truncated ? DataDiscoveryStatus.Partial : DataDiscoveryStatus.Complete,
            assets,
            truncated ? [new DataDiscoveryIssue("AssetLimitReached", retryable: false)] : null);
    }

    /// <summary>
    /// Derives a stable RFC 9562 version 8 identifier from the tenant, source alias and object names,
    /// so repeated discovery updates the same catalogue entries.
    /// </summary>
    internal static Guid StableId(Guid tenantId, DataSourceReference source, string kind, params string[] names)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[4];
        foreach (var part in new[] { tenantId.ToString("D"), source.ConnectorId, source.SourceId, kind }.Concat(names))
        {
            var bytes = Encoding.UTF8.GetBytes(part);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }

        Span<byte> digest = stackalloc byte[32];
        hash.GetHashAndReset(digest);
        var guid = digest[..16];
        guid[6] = (byte)((guid[6] & 0x0F) | 0x80);
        guid[8] = (byte)((guid[8] & 0x3F) | 0x80);
        return new Guid(guid, bigEndian: true);
    }

    private static string FormatType(string type, short maximumLength, byte precision, byte scale)
    {
        var formatted = type switch
        {
            "varchar" or "char" or "varbinary" or "binary" =>
                $"{type}({(maximumLength == -1 ? "max" : maximumLength.ToString(CultureInfo.InvariantCulture))})",
            "nvarchar" or "nchar" =>
                $"{type}({(maximumLength == -1 ? "max" : (maximumLength / 2).ToString(CultureInfo.InvariantCulture))})",
            "decimal" or "numeric" => string.Create(CultureInfo.InvariantCulture, $"{type}({precision},{scale})"),
            "datetime2" or "datetimeoffset" or "time" => string.Create(CultureInfo.InvariantCulture, $"{type}({scale})"),
            _ => type
        };
        return Bounded(formatted, DataCatalogueLimits.MaximumDataTypeLength, multiline: false)!;
    }

    private static string? Bounded(string? value, int maximumLength, bool multiline)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var cleaned = new string(value
            .Select(character => char.IsControl(character) && !(multiline && character is '\r' or '\n' or '\t')
                ? ' '
                : character)
            .ToArray());
        return cleaned.Length <= maximumLength ? cleaned : cleaned[..maximumLength];
    }

    private static DataConnectorDiscoveryResult Issue(
        DataSourceReference source,
        DataDiscoveryStatus status,
        string code,
        bool retryable) =>
        new(source, status, issues: [new DataDiscoveryIssue(code, retryable)]);
}
