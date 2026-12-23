using System.Collections.Frozen;

namespace Aegis.DataContext;

public enum DataSourceKind
{
    SqlServer,
    PostgreSql,
    Oracle,
    MySql,
    MicrosoftGraph,
    SharePoint,
    GitHub,
    Azure,
    Aws,
    GoogleCloud,
    Jira,
    Confluence,
    ServiceNow
}

public enum DataClassification
{
    Public,
    Internal,
    Confidential,
    Restricted,
    Unknown
}

public enum DataDiscoveryStatus
{
    Complete,
    Partial,
    Failed,
    Unsupported,
    NotAuthorised
}

public enum DataMetadataMethod
{
    NativeSchema,
    ConnectorMetadata,
    OwnerProvided,
    Inferred,
    Imported
}

public enum DataLineageKind
{
    DerivedFrom,
    CopiedFrom,
    TransformedFrom,
    AggregatedFrom,
    SynchronizedFrom
}

public enum DataAccessOperation
{
    Discover,
    GenerateContext
}

public sealed record DataSourceReference
{
    public string ConnectorId { get; }
    public string SourceId { get; }
    public DataSourceKind Kind { get; }

    public DataSourceReference(string connectorId, string sourceId, DataSourceKind kind)
    {
        ConnectorId = DataContextValidation.Required(connectorId, nameof(connectorId));
        SourceId = DataContextValidation.Required(sourceId, nameof(sourceId));
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown data source kind.");
        }

        Kind = kind;
    }
}

public sealed record DataAccessScope
{
    public Guid TenantId { get; }
    public string SubjectId { get; }

    public DataAccessScope(Guid tenantId, string subjectId)
    {
        if (tenantId == Guid.Empty)
        {
            throw new ArgumentException("A tenant identifier is required.", nameof(tenantId));
        }

        TenantId = tenantId;
        SubjectId = DataContextValidation.Required(subjectId, nameof(subjectId));
    }
}

public readonly record struct DataFieldReference
{
    public Guid AssetId { get; }
    public Guid FieldId { get; }

    public DataFieldReference(Guid assetId, Guid fieldId)
    {
        if (assetId == Guid.Empty || fieldId == Guid.Empty)
        {
            throw new ArgumentException("Asset and field identifiers must not be empty.");
        }

        AssetId = assetId;
        FieldId = fieldId;
    }
}

public sealed record DataMetadataProvenance
{
    public DataSourceReference Source { get; }
    public DataMetadataMethod Method { get; }
    public DateTimeOffset ObservedAt { get; }
    public decimal Confidence { get; }

    public DataMetadataProvenance(
        DataSourceReference source,
        DataMetadataMethod method,
        DateTimeOffset observedAt,
        decimal confidence)
    {
        Source = source ?? throw new ArgumentNullException(nameof(source));
        if (!Enum.IsDefined(method))
        {
            throw new ArgumentOutOfRangeException(nameof(method), method, "Unknown metadata method.");
        }

        if (confidence is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(confidence), "Confidence must be between zero and one.");
        }

        Method = method;
        ObservedAt = observedAt.ToUniversalTime();
        Confidence = confidence;
    }
}

public interface IDataField
{
    Guid TenantId { get; }
    Guid AssetId { get; }
    Guid Id { get; }
    string Name { get; }
    string DataType { get; }
    string? Description { get; }
    string? BusinessMeaning { get; }
    DataClassification Classification { get; }
    DataMetadataProvenance Provenance { get; }
}

public sealed record DataField : IDataField
{
    public Guid TenantId { get; }
    public Guid AssetId { get; }
    public Guid Id { get; }
    public string Name { get; }
    public string DataType { get; }
    public string? Description { get; }
    public string? BusinessMeaning { get; }
    public DataClassification Classification { get; }
    public DataMetadataProvenance Provenance { get; }

    public DataField(
        Guid tenantId,
        Guid assetId,
        Guid id,
        string name,
        string dataType,
        DataClassification classification,
        DataMetadataProvenance provenance,
        string? description = null,
        string? businessMeaning = null)
    {
        DataContextValidation.RequiredIdentity(tenantId, assetId, id);
        TenantId = tenantId;
        AssetId = assetId;
        Id = id;
        Name = DataContextValidation.Required(name, nameof(name));
        DataType = DataContextValidation.Required(dataType, nameof(dataType));
        DataContextValidation.ValidateClassification(classification);
        Classification = classification;
        Provenance = provenance ?? throw new ArgumentNullException(nameof(provenance));
        Description = description;
        BusinessMeaning = businessMeaning;
    }
}

public interface IDataLineage
{
    Guid TenantId { get; }
    Guid SourceAssetId { get; }
    Guid? SourceFieldId { get; }
    Guid TargetAssetId { get; }
    Guid? TargetFieldId { get; }
    DataLineageKind Kind { get; }
    DataMetadataProvenance Provenance { get; }
}

public sealed record DataLineage : IDataLineage
{
    public Guid TenantId { get; }
    public Guid SourceAssetId { get; }
    public Guid? SourceFieldId { get; }
    public Guid TargetAssetId { get; }
    public Guid? TargetFieldId { get; }
    public DataLineageKind Kind { get; }
    public DataMetadataProvenance Provenance { get; }

    public DataLineage(
        Guid tenantId,
        Guid sourceAssetId,
        Guid? sourceFieldId,
        Guid targetAssetId,
        Guid? targetFieldId,
        DataLineageKind kind,
        DataMetadataProvenance provenance)
    {
        if (tenantId == Guid.Empty || sourceAssetId == Guid.Empty || targetAssetId == Guid.Empty)
        {
            throw new ArgumentException("Tenant and asset identifiers must not be empty.");
        }

        if (sourceFieldId == Guid.Empty || targetFieldId == Guid.Empty)
        {
            throw new ArgumentException("Field identifiers, when supplied, must not be empty.");
        }

        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown lineage kind.");
        }

        TenantId = tenantId;
        SourceAssetId = sourceAssetId;
        SourceFieldId = sourceFieldId;
        TargetAssetId = targetAssetId;
        TargetFieldId = targetFieldId;
        Kind = kind;
        Provenance = provenance ?? throw new ArgumentNullException(nameof(provenance));
    }
}

public interface IDataAsset
{
    Guid TenantId { get; }
    Guid Id { get; }
    DataSourceReference Source { get; }
    string Name { get; }
    string? Description { get; }
    string? SemanticDescription { get; }
    string? BusinessMeaning { get; }
    string? Owner { get; }
    DataClassification Classification { get; }
    DataDiscoveryStatus DiscoveryStatus { get; }
    IReadOnlyList<IDataField> Fields { get; }
    IReadOnlyList<IDataLineage> Lineage { get; }
    DataMetadataProvenance Provenance { get; }
}

public sealed record DataAsset : IDataAsset
{
    public Guid TenantId { get; }
    public Guid Id { get; }
    public DataSourceReference Source { get; }
    public string Name { get; }
    public string? Description { get; }
    public string? SemanticDescription { get; }
    public string? BusinessMeaning { get; }
    public string? Owner { get; }
    public DataClassification Classification { get; }
    public DataDiscoveryStatus DiscoveryStatus { get; }
    public IReadOnlyList<IDataField> Fields { get; }
    public IReadOnlyList<IDataLineage> Lineage { get; }
    public DataMetadataProvenance Provenance { get; }

    public DataAsset(
        Guid tenantId,
        Guid id,
        DataSourceReference source,
        string name,
        DataClassification classification,
        DataDiscoveryStatus discoveryStatus,
        DataMetadataProvenance provenance,
        IEnumerable<IDataField>? fields = null,
        IEnumerable<IDataLineage>? lineage = null,
        string? description = null,
        string? semanticDescription = null,
        string? businessMeaning = null,
        string? owner = null)
    {
        if (tenantId == Guid.Empty || id == Guid.Empty)
        {
            throw new ArgumentException("Tenant and asset identifiers must not be empty.");
        }

        TenantId = tenantId;
        Id = id;
        Source = source ?? throw new ArgumentNullException(nameof(source));
        Name = DataContextValidation.Required(name, nameof(name));
        DataContextValidation.ValidateClassification(classification);
        if (!Enum.IsDefined(discoveryStatus))
        {
            throw new ArgumentOutOfRangeException(nameof(discoveryStatus), discoveryStatus, "Unknown discovery status.");
        }

        Provenance = provenance ?? throw new ArgumentNullException(nameof(provenance));
        if (Provenance.Source != Source)
        {
            throw new ArgumentException("Asset provenance must identify its source.", nameof(provenance));
        }

        Classification = classification;
        DiscoveryStatus = discoveryStatus;
        Description = description;
        SemanticDescription = semanticDescription;
        BusinessMeaning = businessMeaning;
        Owner = owner;
        Fields = DataContextValidation.Snapshot(fields);
        Lineage = DataContextValidation.Snapshot(lineage);

        if (Fields.Any(field => field is null || field.TenantId != tenantId || field.AssetId != id))
        {
            throw new ArgumentException("Every field must belong to this tenant and asset.", nameof(fields));
        }

        if (Fields.Any(field => field.Provenance.Source != Source))
        {
            throw new ArgumentException("Field provenance must identify the asset source.", nameof(fields));
        }

        if (Fields.Select(field => field.Id).Distinct().Count() != Fields.Count)
        {
            throw new ArgumentException("Field identifiers must be unique within an asset.", nameof(fields));
        }

        if (Lineage.Any(edge => edge is null || edge.TenantId != tenantId || edge.TargetAssetId != id))
        {
            throw new ArgumentException("Every lineage edge must belong to this tenant and target this asset.", nameof(lineage));
        }

        if (Lineage.Any(edge => edge.Provenance.Source != Source))
        {
            throw new ArgumentException("Lineage provenance must identify the target asset source.", nameof(lineage));
        }
    }
}

public sealed record DataDiscoveryIssue
{
    public string Code { get; }
    public bool Retryable { get; }

    public DataDiscoveryIssue(string code, bool retryable)
    {
        Code = DataContextValidation.SafeCode(code, nameof(code));
        Retryable = retryable;
    }
}

public sealed record DataAuthorisationRequest
{
    public DataAccessScope Scope { get; }
    public DataAccessOperation Operation { get; }
    public IReadOnlyList<DataSourceReference> Sources { get; }
    public IReadOnlyList<Guid> AssetIds { get; }
    public IReadOnlyList<DataFieldReference> Fields { get; }

    public DataAuthorisationRequest(
        DataAccessScope scope,
        DataAccessOperation operation,
        IEnumerable<DataSourceReference>? sources = null,
        IEnumerable<Guid>? assetIds = null,
        IEnumerable<DataFieldReference>? fields = null)
    {
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        if (!Enum.IsDefined(operation))
        {
            throw new ArgumentOutOfRangeException(nameof(operation), operation, "Unknown data access operation.");
        }

        Operation = operation;
        Sources = DataContextValidation.Snapshot(sources);
        AssetIds = DataContextValidation.Snapshot(assetIds);
        Fields = DataContextValidation.Snapshot(fields);
        if (AssetIds.Any(id => id == Guid.Empty) ||
            Fields.Any(field => field.AssetId == Guid.Empty || field.FieldId == Guid.Empty))
        {
            throw new ArgumentException("Requested asset and field references must not be empty.");
        }

        if (Fields.Any(field => !AssetIds.Contains(field.AssetId)))
        {
            throw new ArgumentException("Every requested field must belong to a requested asset.", nameof(fields));
        }
    }
}

public sealed record DataAuthorisationDecision
{
    public DataAccessScope Scope { get; }
    public DataAccessOperation Operation { get; }
    public bool IsAllowed { get; }
    public IReadOnlySet<DataSourceReference> AllowedSources { get; }
    public IReadOnlySet<Guid> AllowedAssetIds { get; }
    public IReadOnlySet<DataFieldReference> AllowedFields { get; }
    public DataClassification MaximumClassification { get; }

    public DataAuthorisationDecision(
        DataAccessScope scope,
        DataAccessOperation operation,
        bool isAllowed,
        IEnumerable<DataSourceReference>? allowedSources = null,
        IEnumerable<Guid>? allowedAssetIds = null,
        IEnumerable<DataFieldReference>? allowedFields = null,
        DataClassification maximumClassification = DataClassification.Public)
    {
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        if (!Enum.IsDefined(operation))
        {
            throw new ArgumentOutOfRangeException(nameof(operation), operation, "Unknown data access operation.");
        }

        DataContextValidation.ValidateClassification(maximumClassification);
        Operation = operation;
        IsAllowed = isAllowed;
        AllowedSources = DataContextValidation.Snapshot(allowedSources).ToFrozenSet();
        AllowedAssetIds = DataContextValidation.Snapshot(allowedAssetIds).ToFrozenSet();
        AllowedFields = DataContextValidation.Snapshot(allowedFields).ToFrozenSet();
        MaximumClassification = maximumClassification;

        if (AllowedAssetIds.Contains(Guid.Empty))
        {
            throw new ArgumentException("Allowed asset identifiers must not be empty.");
        }

        if (AllowedFields.Any(field => field.AssetId == Guid.Empty || field.FieldId == Guid.Empty))
        {
            throw new ArgumentException("Allowed field references must contain asset and field identifiers.");
        }

        if (!isAllowed && (AllowedSources.Count != 0 || AllowedAssetIds.Count != 0 || AllowedFields.Count != 0))
        {
            throw new ArgumentException("A denied decision cannot contain allowed resources.");
        }

        if (maximumClassification == DataClassification.Unknown)
        {
            throw new ArgumentException("Unknown cannot be used as an authorisation classification ceiling.", nameof(maximumClassification));
        }
    }
}

public interface IDataAccessAuthoriser
{
    ValueTask<DataAuthorisationDecision> AuthoriseAsync(
        DataAuthorisationRequest request,
        CancellationToken cancellationToken = default);
}

public interface IDataConnector
{
    string ConnectorId { get; }
    IReadOnlyCollection<DataSourceKind> SupportedSourceKinds { get; }

    ValueTask<DataConnectorDiscoveryBatch> DiscoverAsync(
        DataConnectorDiscoveryRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record DataConnectorDiscoveryRequest
{
    public DataAccessScope Scope { get; }
    public IReadOnlyList<DataSourceReference> Sources { get; }
    public int? MaximumAssetsPerSource { get; }

    public DataConnectorDiscoveryRequest(DataAccessScope scope, IEnumerable<DataSourceReference> sources,
        int? maximumAssetsPerSource = null)
    {
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        Sources = DataContextValidation.Snapshot(sources);
        MaximumAssetsPerSource = maximumAssetsPerSource is > 0 or null
            ? maximumAssetsPerSource
            : throw new ArgumentOutOfRangeException(nameof(maximumAssetsPerSource));
        if (Sources.Count == 0)
        {
            throw new ArgumentException("At least one authorised source is required.", nameof(sources));
        }
    }
}

public sealed record DataConnectorDiscoveryResult
{
    public DataSourceReference Source { get; }
    public DataDiscoveryStatus Status { get; }
    public IReadOnlyList<IDataAsset> Assets { get; }
    public IReadOnlyList<DataDiscoveryIssue> Issues { get; }
    /// <summary>
    /// An operator-pinned, non-secret identity for a complete and consistent enumeration of the
    /// exact source and its immutable coverage. Omit when coverage or visibility is uncertain.
    /// </summary>
    public Guid? AuthorityId { get; }

    public DataConnectorDiscoveryResult(
        DataSourceReference source,
        DataDiscoveryStatus status,
        IEnumerable<IDataAsset>? assets = null,
        IEnumerable<DataDiscoveryIssue>? issues = null,
        Guid? authorityId = null)
    {
        Source = source ?? throw new ArgumentNullException(nameof(source));
        if (!Enum.IsDefined(status))
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown discovery status.");
        }

        Status = status;
        Assets = DataContextValidation.Snapshot(assets);
        Issues = DataContextValidation.Snapshot(issues);
        if (authorityId == Guid.Empty || (authorityId.HasValue && status != DataDiscoveryStatus.Complete))
        {
            throw new ArgumentException("Only a complete enumeration may declare an authority identity.", nameof(authorityId));
        }

        AuthorityId = authorityId;
        if (Assets.Any(asset => asset is null))
        {
            throw new ArgumentException("Discovery assets must not contain null entries.", nameof(assets));
        }

        if (Assets.Count > 0 &&
            status is (DataDiscoveryStatus.Failed or
                DataDiscoveryStatus.Unsupported or
                DataDiscoveryStatus.NotAuthorised))
        {
            throw new ArgumentException("A failed, unsupported or unauthorised source cannot return assets.", nameof(assets));
        }
    }
}

public sealed record DataConnectorDiscoveryBatch
{
    public IReadOnlyList<DataConnectorDiscoveryResult> Results { get; }

    public DataConnectorDiscoveryBatch(IEnumerable<DataConnectorDiscoveryResult> results)
    {
        Results = DataContextValidation.Snapshot(results);
    }
}

public sealed record DataSourceDiscoveryResult
{
    public DataSourceReference Source { get; }
    public DataDiscoveryStatus Status { get; }
    public int AssetCount { get; }
    public IReadOnlyList<DataDiscoveryIssue> Issues { get; }

    public DataSourceDiscoveryResult(
        DataSourceReference source,
        DataDiscoveryStatus status,
        int assetCount,
        IEnumerable<DataDiscoveryIssue>? issues = null)
    {
        Source = source ?? throw new ArgumentNullException(nameof(source));
        if (!Enum.IsDefined(status))
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown discovery status.");
        }

        if (assetCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(assetCount));
        }

        Status = status;
        AssetCount = assetCount;
        Issues = DataContextValidation.Snapshot(issues);
    }
}

public sealed record DataDiscoveryRequest
{
    public DataAccessScope Scope { get; }
    public IReadOnlyList<DataSourceReference> Sources { get; }

    public DataDiscoveryRequest(DataAccessScope scope, IEnumerable<DataSourceReference> sources)
    {
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        Sources = DataContextValidation.Snapshot(sources);
        if (Sources.Select(source => (source.ConnectorId, source.SourceId)).Distinct().Count() != Sources.Count)
        {
            throw new ArgumentException("A source may be requested only once.", nameof(sources));
        }
    }
}

public sealed record DataDiscoveryResult
{
    public IReadOnlyList<DataSourceDiscoveryResult> Sources { get; }
    public DateTimeOffset CompletedAt { get; }
    public bool IsComplete => Sources.All(source => source.Status == DataDiscoveryStatus.Complete);

    public DataDiscoveryResult(IEnumerable<DataSourceDiscoveryResult> sources, DateTimeOffset completedAt)
    {
        Sources = DataContextValidation.Snapshot(sources);
        CompletedAt = completedAt.ToUniversalTime();
    }
}

public sealed record DataContextRequest
{
    public DataAccessScope Scope { get; }
    public IReadOnlyList<Guid> AssetIds { get; }
    public int MaximumAssets { get; }
    public int MaximumFields { get; }

    public DataContextRequest(
        DataAccessScope scope,
        IEnumerable<Guid> assetIds,
        int maximumAssets = 100,
        int maximumFields = 500)
    {
        Scope = scope ?? throw new ArgumentNullException(nameof(scope));
        AssetIds = DataContextValidation.Snapshot(assetIds);
        if (AssetIds.Count == 0 || AssetIds.Any(id => id == Guid.Empty))
        {
            throw new ArgumentException("Context generation requires non-empty asset identifiers.", nameof(assetIds));
        }

        if (AssetIds.Distinct().Count() != AssetIds.Count)
        {
            throw new ArgumentException("An asset may be requested only once.", nameof(assetIds));
        }

        if (maximumAssets is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumAssets), "Maximum assets must be between one and 100.");
        }

        if (maximumFields is < 1 or > 5000)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumFields), "Maximum fields must be between one and 5000.");
        }

        MaximumAssets = maximumAssets;
        MaximumFields = maximumFields;
    }
}

public sealed record DataContextField
{
    public Guid Id { get; }
    public string Name { get; }
    public string DataType { get; }
    public string? Description { get; }
    public string? BusinessMeaning { get; }
    public DataClassification Classification { get; }
    public DataMetadataProvenance Provenance { get; }

    public DataContextField(IDataField field)
    {
        ArgumentNullException.ThrowIfNull(field);
        Id = field.Id;
        Name = field.Name;
        DataType = field.DataType;
        Description = field.Description;
        BusinessMeaning = field.BusinessMeaning;
        Classification = field.Classification;
        Provenance = field.Provenance;
    }
}

public sealed record DataContextAsset
{
    public Guid Id { get; }
    public DataSourceReference Source { get; }
    public string Name { get; }
    public string? Description { get; }
    public string? SemanticDescription { get; }
    public string? BusinessMeaning { get; }
    public string? Owner { get; }
    public DataClassification Classification { get; }
    public DataDiscoveryStatus DiscoveryStatus { get; }
    public IReadOnlyList<DataContextField> Fields { get; }
    public IReadOnlyList<IDataLineage> Lineage { get; }
    public DataMetadataProvenance Provenance { get; }

    public DataContextAsset(
        IDataAsset asset,
        IEnumerable<IDataField> fields,
        IEnumerable<IDataLineage> lineage)
    {
        ArgumentNullException.ThrowIfNull(asset);
        Id = asset.Id;
        Source = asset.Source;
        Name = asset.Name;
        Description = asset.Description;
        SemanticDescription = asset.SemanticDescription;
        BusinessMeaning = asset.BusinessMeaning;
        Owner = asset.Owner;
        Classification = asset.Classification;
        DiscoveryStatus = asset.DiscoveryStatus;
        Fields = Array.AsReadOnly(fields.Select(field => new DataContextField(field)).ToArray());
        Lineage = DataContextValidation.Snapshot(lineage);
        Provenance = asset.Provenance;
    }
}

public sealed record DataContextDocument
{
    public IReadOnlyList<DataContextAsset> Assets { get; }
    public int OmittedAssetCount { get; }
    public int OmittedFieldCount { get; }
    public IReadOnlyList<DataDiscoveryIssue> Issues { get; }
    public DateTimeOffset GeneratedAt { get; }
    public bool IsComplete { get; }

    public DataContextDocument(
        IEnumerable<DataContextAsset> assets,
        int omittedAssetCount,
        int omittedFieldCount,
        IEnumerable<DataDiscoveryIssue> issues,
        DateTimeOffset generatedAt,
        bool isComplete)
    {
        if (omittedAssetCount < 0 || omittedFieldCount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(omittedAssetCount), "Omission counts must not be negative.");
        }

        Assets = DataContextValidation.Snapshot(assets);
        OmittedAssetCount = omittedAssetCount;
        OmittedFieldCount = omittedFieldCount;
        Issues = DataContextValidation.Snapshot(issues);
        GeneratedAt = generatedAt.ToUniversalTime();
        IsComplete = isComplete;
    }
}

public interface IDataCatalogue
{
    ValueTask UpsertAsync(
        DataAccessScope scope,
        IDataAsset asset,
        CancellationToken cancellationToken = default);

    ValueTask<IReadOnlyList<IDataAsset>> GetAssetsAsync(
        DataAccessScope scope,
        IReadOnlyCollection<Guid> assetIds,
        CancellationToken cancellationToken = default);
}

public interface IDataDiscoveryService
{
    ValueTask<DataDiscoveryResult> DiscoverAsync(
        DataDiscoveryRequest request,
        CancellationToken cancellationToken = default);
}

public interface IDataContextProvider
{
    ValueTask<DataContextDocument> CreateContextAsync(
        DataContextRequest request,
        CancellationToken cancellationToken = default);
}

public sealed class DataConnectorException : Exception
{
    public string IssueCode { get; }
    public bool Retryable { get; }

    public DataConnectorException(string issueCode, bool retryable, Exception? innerException = null)
        : base("A data connector could not complete discovery.", innerException)
    {
        IssueCode = DataContextValidation.SafeCode(issueCode, nameof(issueCode));
        Retryable = retryable;
    }
}

internal static class DataContextValidation
{
    public static string Required(string value, string parameterName) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("A non-empty value is required.", parameterName)
            : value;

    public static string SafeCode(string value, string parameterName)
    {
        Required(value, parameterName);
        if (value.Length > 64 ||
            value.Any(character =>
                !char.IsAsciiLetterOrDigit(character) &&
                character is not '.' and not '_' and not '-'))
        {
            throw new ArgumentException("Issue codes may contain only letters, digits, periods, underscores and hyphens.", parameterName);
        }

        return value;
    }

    public static void RequiredIdentity(Guid tenantId, Guid assetId, Guid id)
    {
        if (tenantId == Guid.Empty || assetId == Guid.Empty || id == Guid.Empty)
        {
            throw new ArgumentException("Tenant, asset and field identifiers must not be empty.");
        }
    }

    public static void ValidateClassification(DataClassification classification)
    {
        if (!Enum.IsDefined(classification))
        {
            throw new ArgumentOutOfRangeException(nameof(classification), classification, "Unknown data classification.");
        }
    }

    public static IReadOnlyList<T> Snapshot<T>(IEnumerable<T>? values) =>
        Array.AsReadOnly((values ?? Array.Empty<T>()).ToArray());
}
