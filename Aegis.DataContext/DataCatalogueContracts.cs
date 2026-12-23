using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Aegis.DataContext;

public enum DataCatalogueWriteOutcome
{
    Created,
    Updated,
    Unchanged,
    VersionConflict,
    IdentityConflict
}

/// <summary>
/// Trusted write attribution supplied by a governed caller, never by connector or request data.
/// </summary>
public sealed record DataCatalogueWriteContext
{
    public Guid TenantId { get; }
    public Guid ExecutionId { get; }
    public string ActorId { get; }
    public Guid OperationId { get; }

    public DataCatalogueWriteContext(Guid tenantId, Guid executionId, string actorId, Guid operationId)
    {
        if (tenantId == Guid.Empty || executionId == Guid.Empty || operationId == Guid.Empty)
        {
            throw new ArgumentException("Tenant, execution and operation identifiers are required.");
        }

        if (string.IsNullOrWhiteSpace(actorId) || actorId.Length > 256 || actorId.Any(char.IsControl))
        {
            throw new ArgumentException("A bounded actor identifier is required.", nameof(actorId));
        }

        TenantId = tenantId;
        ExecutionId = executionId;
        ActorId = actorId;
        OperationId = operationId;
    }
}

public sealed record DataCatalogueWriteResult
{
    public Guid AssetId { get; }
    public DataCatalogueWriteOutcome Outcome { get; }
    public long Version { get; }
    public string ContentSha256 { get; }

    public DataCatalogueWriteResult(
        Guid assetId,
        DataCatalogueWriteOutcome outcome,
        long version,
        string contentSha256)
    {
        if (assetId == Guid.Empty)
        {
            throw new ArgumentException("An asset identifier is required.", nameof(assetId));
        }

        if (!Enum.IsDefined(outcome))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome));
        }

        if (version < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(version));
        }

        if (!DataCatalogueContent.IsSha256(contentSha256))
        {
            throw new ArgumentException("A SHA-256 content digest is required.", nameof(contentSha256));
        }

        AssetId = assetId;
        Outcome = outcome;
        Version = version;
        ContentSha256 = contentSha256;
    }

    public bool Persisted => Outcome is DataCatalogueWriteOutcome.Created or DataCatalogueWriteOutcome.Updated;
}

public sealed record DataCatalogueAssetSummary
{
    public Guid AssetId { get; }
    public DataSourceReference Source { get; }
    public string Name { get; }
    public DataClassification Classification { get; }
    public DataDiscoveryStatus DiscoveryStatus { get; }
    public int FieldCount { get; }
    public int LineageCount { get; }
    public long Version { get; }
    public DateTimeOffset UpdatedAt { get; }
    public DateTimeOffset? LastSeenAt { get; }
    public Guid? LastSeenRunId { get; }
    public Guid? StaleSinceRunId { get; }
    public bool IsStale => StaleSinceRunId.HasValue;

    public DataCatalogueAssetSummary(
        Guid assetId,
        DataSourceReference source,
        string name,
        DataClassification classification,
        DataDiscoveryStatus discoveryStatus,
        int fieldCount,
        int lineageCount,
        long version,
        DateTimeOffset updatedAt,
        DateTimeOffset? lastSeenAt = null,
        Guid? lastSeenRunId = null,
        Guid? staleSinceRunId = null)
    {
        if (assetId == Guid.Empty || version < 1 || fieldCount < 0 || lineageCount < 0)
        {
            throw new ArgumentException("Catalogue summaries require an asset, a positive version and non-negative counts.");
        }

        AssetId = assetId;
        Source = source ?? throw new ArgumentNullException(nameof(source));
        Name = DataContextValidation.Required(name, nameof(name));
        DataContextValidation.ValidateClassification(classification);
        if (!Enum.IsDefined(discoveryStatus))
        {
            throw new ArgumentOutOfRangeException(nameof(discoveryStatus));
        }

        Classification = classification;
        DiscoveryStatus = discoveryStatus;
        FieldCount = fieldCount;
        LineageCount = lineageCount;
        Version = version;
        UpdatedAt = updatedAt.ToUniversalTime();
        LastSeenAt = lastSeenAt?.ToUniversalTime();
        LastSeenRunId = lastSeenRunId;
        StaleSinceRunId = staleSinceRunId;
    }
}

public sealed record DataCataloguePage
{
    public IReadOnlyList<DataCatalogueAssetSummary> Items { get; }
    public Guid? NextAfter { get; }

    public DataCataloguePage(IEnumerable<DataCatalogueAssetSummary> items, Guid? nextAfter)
    {
        Items = DataContextValidation.Snapshot(items);
        if (nextAfter == Guid.Empty)
        {
            throw new ArgumentException("A continuation cursor must not be empty.", nameof(nextAfter));
        }

        NextAfter = nextAfter;
    }
}

/// <summary>
/// Durable, tenant-scoped metadata store. Implementations persist metadata only (never source rows,
/// endpoints or credentials) and record a write audit event under the supplied trusted context.
/// Callers must authorise access before reading; this contract does not authenticate users.
/// </summary>
public interface IDurableDataCatalogue
{
    ValueTask<DataCatalogueWriteResult> UpsertAssetAsync(
        DataCatalogueWriteContext context,
        IDataAsset asset,
        long? expectedVersion,
        CancellationToken cancellationToken = default);

    ValueTask<IReadOnlyList<IDataAsset>> GetAssetsAsync(
        Guid tenantId,
        IReadOnlyCollection<Guid> assetIds,
        CancellationToken cancellationToken = default);

    ValueTask<DataCataloguePage> ListAssetsAsync(
        Guid tenantId,
        DataSourceReference source,
        Guid? after,
        int pageSize,
        CancellationToken cancellationToken = default);
}

public sealed class DataCatalogueAccessDeniedException(string reasonCode)
    : InvalidOperationException($"Data catalogue access was denied: {reasonCode}.")
{
    public string ReasonCode { get; } = DataContextValidation.SafeCode(reasonCode, nameof(reasonCode));
}

public static class DataCatalogueLimits
{
    public const int MaximumAliasLength = 128;
    public const int MaximumNameLength = 256;
    public const int MaximumDataTypeLength = 128;
    public const int MaximumTextLength = 2_048;
    public const int MaximumOwnerLength = 256;
    public const int MaximumFieldsPerAsset = 2_000;
    public const int MaximumLineagePerAsset = 1_000;
    public const int MaximumReadBatch = 100;
    public const int MaximumPageSize = 100;
}

public static class DataCatalogueContent
{
    /// <summary>
    /// Validates that an asset is safe to persist durably. Source identifiers must be short aliases
    /// (letters, digits, '.', '_' or '-'), so connection strings, URLs and credentials are rejected.
    /// </summary>
    public static void ValidateForStorage(IDataAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ValidateSource(asset.Source);
        Text(asset.Name, nameof(asset.Name), DataCatalogueLimits.MaximumNameLength, required: true, multiline: false);
        Text(asset.Description, nameof(asset.Description), DataCatalogueLimits.MaximumTextLength, required: false, multiline: true);
        Text(asset.SemanticDescription, nameof(asset.SemanticDescription), DataCatalogueLimits.MaximumTextLength, required: false, multiline: true);
        Text(asset.BusinessMeaning, nameof(asset.BusinessMeaning), DataCatalogueLimits.MaximumTextLength, required: false, multiline: true);
        Text(asset.Owner, nameof(asset.Owner), DataCatalogueLimits.MaximumOwnerLength, required: false, multiline: false);
        Provenance(asset.Provenance, asset.Source);
        if (asset.Fields.Count > DataCatalogueLimits.MaximumFieldsPerAsset)
        {
            throw new ArgumentException("The asset has more fields than the catalogue accepts.", nameof(asset));
        }

        if (asset.Lineage.Count > DataCatalogueLimits.MaximumLineagePerAsset)
        {
            throw new ArgumentException("The asset has more lineage edges than the catalogue accepts.", nameof(asset));
        }

        var fieldIds = new HashSet<Guid>();
        foreach (var field in asset.Fields)
        {
            if (field is null || field.Id == Guid.Empty || field.TenantId != asset.TenantId ||
                field.AssetId != asset.Id || !fieldIds.Add(field.Id))
            {
                throw new ArgumentException("Catalogue fields must be unique and belong to the asset.", nameof(asset));
            }

            Text(field.Name, "FieldName", DataCatalogueLimits.MaximumNameLength, required: true, multiline: false);
            Text(field.DataType, "FieldDataType", DataCatalogueLimits.MaximumDataTypeLength, required: true, multiline: false);
            Text(field.Description, "FieldDescription", DataCatalogueLimits.MaximumTextLength, required: false, multiline: true);
            Text(field.BusinessMeaning, "FieldBusinessMeaning", DataCatalogueLimits.MaximumTextLength, required: false, multiline: true);
            DataContextValidation.ValidateClassification(field.Classification);
            Provenance(field.Provenance, asset.Source);
        }

        foreach (var edge in asset.Lineage)
        {
            if (edge is null || edge.TenantId != asset.TenantId || edge.TargetAssetId != asset.Id ||
                edge.SourceAssetId == Guid.Empty || edge.SourceFieldId == Guid.Empty ||
                edge.TargetFieldId == Guid.Empty || !Enum.IsDefined(edge.Kind))
            {
                throw new ArgumentException("Catalogue lineage must target the asset within its tenant.", nameof(asset));
            }

            Provenance(edge.Provenance, asset.Source);
        }
    }

    public static void ValidateSource(DataSourceReference source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Alias(source.ConnectorId, nameof(source.ConnectorId));
        Alias(source.SourceId, nameof(source.SourceId));
        if (!Enum.IsDefined(source.Kind))
        {
            throw new ArgumentOutOfRangeException(nameof(source), "Unknown data source kind.");
        }
    }

    /// <summary>
    /// Computes an upper-case SHA-256 digest over a canonical JSON projection of the metadata.
    /// Identical metadata always produces the same digest, which makes repeated writes idempotent.
    /// </summary>
    public static string ComputeSha256(IDataAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("tenantId", asset.TenantId.ToString("D"));
            writer.WriteString("assetId", asset.Id.ToString("D"));
            writer.WriteString("connectorId", asset.Source.ConnectorId);
            writer.WriteString("sourceId", asset.Source.SourceId);
            writer.WriteString("sourceKind", asset.Source.Kind.ToString());
            writer.WriteString("name", asset.Name);
            WriteOptional(writer, "description", asset.Description);
            WriteOptional(writer, "semanticDescription", asset.SemanticDescription);
            WriteOptional(writer, "businessMeaning", asset.BusinessMeaning);
            WriteOptional(writer, "owner", asset.Owner);
            writer.WriteString("classification", asset.Classification.ToString());
            writer.WriteString("discoveryStatus", asset.DiscoveryStatus.ToString());
            WriteProvenance(writer, asset.Provenance);
            writer.WriteStartArray("fields");
            foreach (var field in asset.Fields)
            {
                writer.WriteStartObject();
                writer.WriteString("id", field.Id.ToString("D"));
                writer.WriteString("name", field.Name);
                writer.WriteString("dataType", field.DataType);
                WriteOptional(writer, "description", field.Description);
                WriteOptional(writer, "businessMeaning", field.BusinessMeaning);
                writer.WriteString("classification", field.Classification.ToString());
                WriteProvenance(writer, field.Provenance);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteStartArray("lineage");
            foreach (var edge in asset.Lineage)
            {
                writer.WriteStartObject();
                writer.WriteString("sourceAssetId", edge.SourceAssetId.ToString("D"));
                WriteOptional(writer, "sourceFieldId", edge.SourceFieldId?.ToString("D"));
                WriteOptional(writer, "targetFieldId", edge.TargetFieldId?.ToString("D"));
                writer.WriteString("kind", edge.Kind.ToString());
                WriteProvenance(writer, edge.Provenance);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Convert.ToHexString(SHA256.HashData(buffer.ToArray()));
    }

    public static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(character => character is >= '0' and <= '9' or >= 'A' and <= 'F');

    public static string SourceResourceId(DataSourceReference source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return $"{source.Kind}:{source.ConnectorId.Length}:{source.ConnectorId}:{source.SourceId.Length}:{source.SourceId}";
    }

    private static void WriteProvenance(Utf8JsonWriter writer, DataMetadataProvenance provenance)
    {
        writer.WriteStartObject("provenance");
        writer.WriteString("method", provenance.Method.ToString());
        writer.WriteString("observedAt", provenance.ObservedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        writer.WriteString("confidence", provenance.Confidence.ToString("0.0000", CultureInfo.InvariantCulture));
        writer.WriteEndObject();
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null)
        {
            writer.WriteNull(name);
        }
        else
        {
            writer.WriteString(name, value);
        }
    }

    private static void Provenance(DataMetadataProvenance provenance, DataSourceReference source)
    {
        if (provenance is null || provenance.Source != source)
        {
            throw new ArgumentException("Catalogue provenance must identify the asset source.");
        }

        if (decimal.Round(provenance.Confidence, 4) != provenance.Confidence)
        {
            throw new ArgumentException("Catalogue provenance confidence may use at most four decimal places.");
        }

        if (provenance.ObservedAt == default)
        {
            throw new ArgumentException("Catalogue provenance requires an observation time.");
        }
    }

    private static void Alias(string value, string parameterName)
    {
        if (string.IsNullOrEmpty(value) ||
            value.Length > DataCatalogueLimits.MaximumAliasLength ||
            !char.IsAsciiLetterOrDigit(value[0]) ||
            value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '_' and not '-'))
        {
            throw new ArgumentException(
                "Catalogue connector and source identifiers must be non-secret aliases of letters, digits, '.', '_' or '-'.",
                parameterName);
        }
    }

    private static void Text(string? value, string parameterName, int maximumLength, bool required, bool multiline)
    {
        if (value is null)
        {
            if (required)
            {
                throw new ArgumentException("A value is required.", parameterName);
            }

            return;
        }

        if ((required && string.IsNullOrWhiteSpace(value)) ||
            value.Length > maximumLength ||
            value.Any(character => char.IsControl(character) &&
                                   !(multiline && character is '\r' or '\n' or '\t')))
        {
            throw new ArgumentException("Catalogue text must be bounded and must not contain control characters.", parameterName);
        }
    }
}
