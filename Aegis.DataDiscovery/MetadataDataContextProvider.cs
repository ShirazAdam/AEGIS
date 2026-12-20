using Aegis.DataContext;
using Aegis.Governance;

namespace Aegis.DataDiscovery;

public sealed class MetadataDataContextProvider : IExecutionScopedDataContextProvider
{
    private readonly IDataCatalogue _catalogue;
    private readonly IDataAccessAuthoriser _authoriser;

    public MetadataDataContextProvider(IDataCatalogue catalogue, IDataAccessAuthoriser authoriser)
    {
        _catalogue = catalogue ?? throw new ArgumentNullException(nameof(catalogue));
        _authoriser = authoriser ?? throw new ArgumentNullException(nameof(authoriser));
    }

    public ValueTask<DataContextDocument> CreateContextAsync(
        DataContextRequest request,
        CancellationToken cancellationToken = default) =>
        CreateContextCoreAsync(request, authorizationScope: null, cancellationToken);

    public ValueTask<DataContextDocument> CreateContextAsync(
        DataContextRequest request,
        ExecutionScope scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);
        if (!scope.IsAuthenticated ||
            scope.TenantId != request.Scope.TenantId ||
            !StringComparer.Ordinal.Equals(scope.SubjectId, request.Scope.SubjectId))
        {
            throw new InvalidOperationException(
                "An authenticated execution scope matching the data request tenant and subject is required.");
        }

        return CreateContextCoreAsync(request, scope, cancellationToken);
    }

    private async ValueTask<DataContextDocument> CreateContextCoreAsync(
        DataContextRequest request,
        ExecutionScope? authorizationScope,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var assetDecision = await AuthoriseAsync(
            new DataAuthorisationRequest(
                request.Scope,
                DataAccessOperation.GenerateContext,
                assetIds: request.AssetIds),
            authorizationScope,
            cancellationToken);
        DataDiscoveryService.EnsureMatchingDecision(
            assetDecision,
            request.Scope,
            DataAccessOperation.GenerateContext);

        if (!assetDecision.IsAllowed)
        {
            return new DataContextDocument(
                Array.Empty<DataContextAsset>(),
                request.AssetIds.Count,
                0,
                [new DataDiscoveryIssue("AuthorisationDenied", retryable: false)],
                DateTimeOffset.UtcNow,
                isComplete: false);
        }

        var authorisedIds = request.AssetIds
            .Where(assetDecision.AllowedAssetIds.Contains)
            .Take(request.MaximumAssets)
            .ToArray();
        var omittedAssets = request.AssetIds.Count - authorisedIds.Length;
        var catalogued = await _catalogue.GetAssetsAsync(request.Scope, authorisedIds, cancellationToken);
        var assetsById = new Dictionary<Guid, IDataAsset>();
        foreach (var asset in catalogued)
        {
            if (asset is null ||
                asset.Id == Guid.Empty ||
                asset.TenantId != request.Scope.TenantId ||
                !authorisedIds.Contains(asset.Id) ||
                !Enum.IsDefined(asset.Classification) ||
                !Enum.IsDefined(asset.DiscoveryStatus) ||
                asset.Provenance.Source != asset.Source ||
                asset.Fields.Any(field =>
                    field is null ||
                    field.Id == Guid.Empty ||
                    field.TenantId != request.Scope.TenantId ||
                    field.AssetId != asset.Id ||
                    field.Provenance.Source != asset.Source ||
                    !Enum.IsDefined(field.Classification)) ||
                asset.Lineage.Any(edge =>
                    edge is null ||
                    edge.TenantId != request.Scope.TenantId ||
                    edge.TargetAssetId != asset.Id ||
                    edge.Provenance.Source != asset.Source) ||
                !assetsById.TryAdd(asset.Id, asset))
            {
                throw new InvalidOperationException("The catalogue returned unrequested, cross-tenant or inconsistent metadata.");
            }
        }

        omittedAssets += authorisedIds.Length - assetsById.Count;
        var fieldReferences = assetsById.Values
            .SelectMany(asset => asset.Fields.Select(field => new DataFieldReference(asset.Id, field.Id)))
            .ToArray();
        var fieldDecision = fieldReferences.Length == 0
            ? assetDecision
            : await AuthoriseAsync(
                new DataAuthorisationRequest(
                    request.Scope,
                    DataAccessOperation.GenerateContext,
                    assetIds: assetsById.Keys,
                    fields: fieldReferences),
                authorizationScope,
                cancellationToken);
        DataDiscoveryService.EnsureMatchingDecision(
            fieldDecision,
            request.Scope,
            DataAccessOperation.GenerateContext);

        var permittedAssetIds = fieldDecision.IsAllowed
            ? assetsById.Keys.Where(fieldDecision.AllowedAssetIds.Contains).ToHashSet()
            : new HashSet<Guid>();
        omittedAssets += assetsById.Count - permittedAssetIds.Count;
        var maximumClassification = (DataClassification)Math.Min(
            (int)assetDecision.MaximumClassification,
            (int)fieldDecision.MaximumClassification);
        var eligibleAssets = request.AssetIds
            .Where(id => assetsById.ContainsKey(id) && permittedAssetIds.Contains(id))
            .Select(id => assetsById[id])
            .Where(asset => IsClassificationAllowed(asset.Classification, maximumClassification))
            .ToArray();
        omittedAssets += permittedAssetIds.Count - eligibleAssets.Length;

        var fieldSelections = new Dictionary<Guid, IDataField[]>();
        var visibleFieldReferences = new HashSet<DataFieldReference>();
        var omittedFields = 0;
        var fieldsRemaining = request.MaximumFields;
        foreach (var asset in eligibleAssets)
        {
            var selectedFields = new List<IDataField>();
            foreach (var field in asset.Fields)
            {
                if (!fieldDecision.AllowedFields.Contains(new DataFieldReference(asset.Id, field.Id)) ||
                    !IsClassificationAllowed(field.Classification, maximumClassification) ||
                    fieldsRemaining == 0)
                {
                    omittedFields++;
                    continue;
                }

                selectedFields.Add(field);
                visibleFieldReferences.Add(new DataFieldReference(asset.Id, field.Id));
                fieldsRemaining--;
            }

            fieldSelections.Add(asset.Id, selectedFields.ToArray());
        }

        var visibleAssetIds = eligibleAssets.Select(asset => asset.Id).ToHashSet();
        var lineageSelections = new Dictionary<Guid, IDataLineage[]>();
        var lineageOmitted = false;
        foreach (var asset in eligibleAssets)
        {
            var lineage = asset.Lineage.Where(edge =>
                edge.TenantId == request.Scope.TenantId &&
                visibleAssetIds.Contains(edge.SourceAssetId) &&
                visibleAssetIds.Contains(edge.TargetAssetId) &&
                (edge.SourceFieldId is null ||
                 visibleFieldReferences.Contains(new DataFieldReference(edge.SourceAssetId, edge.SourceFieldId.Value))) &&
                (edge.TargetFieldId is null ||
                 visibleFieldReferences.Contains(new DataFieldReference(edge.TargetAssetId, edge.TargetFieldId.Value))));

            var visibleLineage = lineage.ToArray();
            lineageSelections.Add(asset.Id, visibleLineage);
            lineageOmitted |= visibleLineage.Length != asset.Lineage.Count;
        }

        var contextualAssets = eligibleAssets.Select(asset =>
            new DataContextAsset(asset, fieldSelections[asset.Id], lineageSelections[asset.Id])).ToArray();

        var issues = new List<DataDiscoveryIssue>();
        if (omittedAssets > 0)
        {
            issues.Add(new DataDiscoveryIssue("AssetsOmitted", retryable: false));
        }

        if (omittedFields > 0)
        {
            issues.Add(new DataDiscoveryIssue("FieldsOmitted", retryable: false));
        }

        if (eligibleAssets.Any(asset => asset.DiscoveryStatus != DataDiscoveryStatus.Complete))
        {
            issues.Add(new DataDiscoveryIssue("DiscoveryIncomplete", retryable: false));
        }

        if (lineageOmitted)
        {
            issues.Add(new DataDiscoveryIssue("LineageOmitted", retryable: false));
        }

        var isComplete = omittedAssets == 0 &&
                         omittedFields == 0 &&
                         !lineageOmitted &&
                         eligibleAssets.All(asset => asset.DiscoveryStatus == DataDiscoveryStatus.Complete);

        return new DataContextDocument(
            contextualAssets,
            omittedAssets,
            omittedFields,
            issues,
            DateTimeOffset.UtcNow,
            isComplete);
    }

    private ValueTask<DataAuthorisationDecision> AuthoriseAsync(
        DataAuthorisationRequest request,
        ExecutionScope? authorizationScope,
        CancellationToken cancellationToken)
    {
        if (authorizationScope is null)
        {
            return _authoriser.AuthoriseAsync(request, cancellationToken);
        }

        if (_authoriser is not IExecutionScopedDataAccessAuthoriser scopedAuthoriser)
        {
            throw new InvalidOperationException(
                "An execution-scoped data authoriser is required for delegated context requests.");
        }

        return scopedAuthoriser.AuthoriseAsync(request, authorizationScope, cancellationToken);
    }

    private static bool IsClassificationAllowed(
        DataClassification classification,
        DataClassification maximumClassification) =>
        classification != DataClassification.Unknown &&
        classification <= maximumClassification;
}
