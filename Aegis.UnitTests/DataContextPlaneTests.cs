using Aegis.DataContext;
using Aegis.DataDiscovery;

namespace Aegis.UnitTests;

public sealed class DataContextPlaneTests
{
    [Fact]
    public async Task ContextContainsOnlyAuthorisedFieldsWithinTheClassificationCeiling()
    {
        var scope = NewScope();
        var source = NewSource();
        var assetId = Guid.NewGuid();
        var publicField = NewField(scope.TenantId, assetId, source, DataClassification.Public);
        var confidentialField = NewField(scope.TenantId, assetId, source, DataClassification.Confidential);
        var unknownField = NewField(scope.TenantId, assetId, source, DataClassification.Unknown);
        var asset = NewAsset(scope.TenantId, assetId, source, [publicField, confidentialField, unknownField]);
        var catalogue = new InMemoryDataCatalogue();
        await catalogue.UpsertAsync(scope, asset);
        var authoriser = new TestAuthoriser(request => new DataAuthorisationDecision(
            request.Scope,
            request.Operation,
            isAllowed: true,
            allowedAssetIds: [assetId],
            allowedFields: [new DataFieldReference(assetId, publicField.Id)],
            maximumClassification: DataClassification.Internal));
        var provider = new MetadataDataContextProvider(catalogue, authoriser);

        var context = await provider.CreateContextAsync(new DataContextRequest(scope, [assetId]));

        var contextualAsset = Assert.Single(context.Assets);
        Assert.Equal(publicField.Id, Assert.Single(contextualAsset.Fields).Id);
        Assert.Equal(2, context.OmittedFieldCount);
        Assert.False(context.IsComplete);
        Assert.DoesNotContain(contextualAsset.Fields, field => field.Classification == DataClassification.Unknown);
    }

    [Fact]
    public async Task ContextRejectsAnAuthorisationDecisionForAnotherTenant()
    {
        var scope = NewScope();
        var assetId = Guid.NewGuid();
        var authoriser = new TestAuthoriser(request => new DataAuthorisationDecision(
            NewScope(),
            request.Operation,
            isAllowed: true,
            allowedAssetIds: [assetId]));
        var provider = new MetadataDataContextProvider(new InMemoryDataCatalogue(), authoriser);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await provider.CreateContextAsync(new DataContextRequest(scope, [assetId])));
    }

    [Fact]
    public async Task ContextOmitsLineageOutsideTheAuthorisedAssetScopeAndMarksItIncomplete()
    {
        var scope = NewScope();
        var source = NewSource();
        var sourceAssetId = Guid.NewGuid();
        var targetAssetId = Guid.NewGuid();
        var sourceField = NewField(scope.TenantId, sourceAssetId, source, DataClassification.Public);
        var targetField = NewField(scope.TenantId, targetAssetId, source, DataClassification.Public);
        var lineage = new DataLineage(
            scope.TenantId,
            sourceAssetId,
            sourceField.Id,
            targetAssetId,
            targetField.Id,
            DataLineageKind.DerivedFrom,
            NewProvenance(source));
        var sourceAsset = NewAsset(scope.TenantId, sourceAssetId, source, [sourceField]);
        var targetAsset = new DataAsset(
            scope.TenantId,
            targetAssetId,
            source,
            "Derived customer summary",
            DataClassification.Internal,
            DataDiscoveryStatus.Complete,
            NewProvenance(source),
            [targetField],
            [lineage]);
        var catalogue = new InMemoryDataCatalogue();
        await catalogue.UpsertAsync(scope, sourceAsset);
        await catalogue.UpsertAsync(scope, targetAsset);
        var authoriser = new TestAuthoriser(request =>
        {
            var includeSource = request.AssetIds.Contains(sourceAssetId);
            return new DataAuthorisationDecision(
                request.Scope,
                request.Operation,
                isAllowed: true,
                allowedAssetIds: includeSource ? [sourceAssetId, targetAssetId] : [targetAssetId],
                allowedFields: includeSource
                    ? [new DataFieldReference(sourceAssetId, sourceField.Id), new DataFieldReference(targetAssetId, targetField.Id)]
                    : [new DataFieldReference(targetAssetId, targetField.Id)],
                maximumClassification: DataClassification.Internal);
        });
        var provider = new MetadataDataContextProvider(catalogue, authoriser);

        var scopedContext = await provider.CreateContextAsync(new DataContextRequest(scope, [targetAssetId]));
        var completeContext = await provider.CreateContextAsync(
            new DataContextRequest(scope, [sourceAssetId, targetAssetId]));

        Assert.Empty(Assert.Single(scopedContext.Assets).Lineage);
        Assert.False(scopedContext.IsComplete);
        Assert.Contains(scopedContext.Issues, issue => issue.Code == "LineageOmitted");
        Assert.Single(completeContext.Assets.Single(asset => asset.Id == targetAssetId).Lineage);
        Assert.True(completeContext.IsComplete);
    }

    [Fact]
    public async Task DiscoverySendsOnlyAuthorisedSourcesAndReportsPartialAndDeniedResults()
    {
        var scope = NewScope();
        var allowedSource = NewSource();
        var deniedSource = new DataSourceReference("sql", "denied", DataSourceKind.SqlServer);
        var asset = NewAsset(scope.TenantId, Guid.NewGuid(), allowedSource, []);
        var connector = new TestConnector(
            "sql",
            [DataSourceKind.SqlServer],
            request => new DataConnectorDiscoveryBatch(
            [
                new DataConnectorDiscoveryResult(
                    request.Sources[0],
                    DataDiscoveryStatus.Partial,
                    [asset],
                    [new DataDiscoveryIssue("SchemaPartiallyUnavailable", retryable: true)])
            ]));
        var authoriser = new TestAuthoriser(request => new DataAuthorisationDecision(
            request.Scope,
            request.Operation,
            isAllowed: true,
            allowedSources: [allowedSource]));
        var service = new DataDiscoveryService([connector], new InMemoryDataCatalogue(), authoriser);

        var result = await service.DiscoverAsync(
            new DataDiscoveryRequest(scope, [allowedSource, deniedSource]));

        Assert.Equal(new[] { DataDiscoveryStatus.Partial, DataDiscoveryStatus.NotAuthorised },
            result.Sources.Select(source => source.Status));
        Assert.Equal(new[] { allowedSource }, connector.LastRequest!.Sources);
        Assert.False(result.IsComplete);
    }

    [Fact]
    public async Task DiscoveryMarksOmittedConnectorResultsAsPartial()
    {
        var scope = NewScope();
        var source = NewSource();
        var connector = new TestConnector(
            source.ConnectorId,
            [source.Kind],
            _ => new DataConnectorDiscoveryBatch([]));
        var authoriser = new TestAuthoriser(request => new DataAuthorisationDecision(
            request.Scope,
            request.Operation,
            isAllowed: true,
            allowedSources: [source]));
        var service = new DataDiscoveryService([connector], new InMemoryDataCatalogue(), authoriser);

        var result = await service.DiscoverAsync(new DataDiscoveryRequest(scope, [source]));

        var sourceResult = Assert.Single(result.Sources);
        Assert.Equal(DataDiscoveryStatus.Partial, sourceResult.Status);
        Assert.Equal("ConnectorOmittedSourceResult", Assert.Single(sourceResult.Issues).Code);
    }

    [Fact]
    public async Task DiscoveryRejectsConnectorAssetsFromAnotherTenant()
    {
        var scope = NewScope();
        var source = NewSource();
        var asset = NewAsset(Guid.NewGuid(), Guid.NewGuid(), source, []);
        var connector = new TestConnector(
            source.ConnectorId,
            [source.Kind],
            request => new DataConnectorDiscoveryBatch(
            [
                new DataConnectorDiscoveryResult(
                    request.Sources[0],
                    DataDiscoveryStatus.Complete,
                    [asset])
            ]));
        var authoriser = new TestAuthoriser(request => new DataAuthorisationDecision(
            request.Scope,
            request.Operation,
            isAllowed: true,
            allowedSources: [source]));
        var service = new DataDiscoveryService([connector], new InMemoryDataCatalogue(), authoriser);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await service.DiscoverAsync(new DataDiscoveryRequest(scope, [source])));
    }

    [Fact]
    public async Task InMemoryCatalogueIsolatesIdenticalAssetIdentifiersByTenant()
    {
        var catalogue = new InMemoryDataCatalogue();
        var source = NewSource();
        var assetId = Guid.NewGuid();
        var firstScope = NewScope();
        var secondScope = NewScope();
        await catalogue.UpsertAsync(firstScope, NewAsset(firstScope.TenantId, assetId, source, []));
        await catalogue.UpsertAsync(secondScope, NewAsset(secondScope.TenantId, assetId, source, []));

        var firstTenantAsset = Assert.Single(await catalogue.GetAssetsAsync(firstScope, [assetId]));
        var secondTenantAsset = Assert.Single(await catalogue.GetAssetsAsync(secondScope, [assetId]));

        Assert.NotEqual(firstTenantAsset.TenantId, secondTenantAsset.TenantId);
        Assert.Equal(firstScope.TenantId, firstTenantAsset.TenantId);
        Assert.Equal(secondScope.TenantId, secondTenantAsset.TenantId);
    }

    [Fact]
    public async Task ConnectorFailureReturnsOnlySafeIssueCode()
    {
        var scope = NewScope();
        var source = NewSource();
        var connector = new TestConnector(
            source.ConnectorId,
            [source.Kind],
            _ => throw new DataConnectorException(
                "ConnectionFailed",
                retryable: true,
                new InvalidOperationException("credential=must-not-be-returned")));
        var authoriser = new TestAuthoriser(request => new DataAuthorisationDecision(
            request.Scope,
            request.Operation,
            isAllowed: true,
            allowedSources: [source]));
        var service = new DataDiscoveryService([connector], new InMemoryDataCatalogue(), authoriser);

        var result = await service.DiscoverAsync(new DataDiscoveryRequest(scope, [source]));

        var sourceResult = Assert.Single(result.Sources);
        Assert.Equal(DataDiscoveryStatus.Failed, sourceResult.Status);
        Assert.Equal("ConnectionFailed", Assert.Single(sourceResult.Issues).Code);
        Assert.DoesNotContain("credential", sourceResult.Issues[0].Code, StringComparison.OrdinalIgnoreCase);
    }

    private static DataAccessScope NewScope() => new(Guid.NewGuid(), "test-subject");

    private static DataSourceReference NewSource() =>
        new("sql", $"source-{Guid.NewGuid():N}", DataSourceKind.SqlServer);

    private static DataMetadataProvenance NewProvenance(DataSourceReference source) =>
        new(source, DataMetadataMethod.NativeSchema, DateTimeOffset.UtcNow, 1);

    private static DataField NewField(
        Guid tenantId,
        Guid assetId,
        DataSourceReference source,
        DataClassification classification) =>
        new(
            tenantId,
            assetId,
            Guid.NewGuid(),
            $"field-{Guid.NewGuid():N}",
            "nvarchar",
            classification,
            NewProvenance(source),
            description: "Field description");

    private static DataAsset NewAsset(
        Guid tenantId,
        Guid assetId,
        DataSourceReference source,
        IEnumerable<IDataField> fields) =>
        new(
            tenantId,
            assetId,
            source,
            "Customer records",
            DataClassification.Internal,
            DataDiscoveryStatus.Complete,
            NewProvenance(source),
            fields,
            description: "Untrusted source description",
            semanticDescription: "Customer information",
            businessMeaning: "Business customer profile",
            owner: "Data Stewardship");

    private sealed class TestAuthoriser(
        Func<DataAuthorisationRequest, DataAuthorisationDecision> decide) : IDataAccessAuthoriser
    {
        public ValueTask<DataAuthorisationDecision> AuthoriseAsync(
            DataAuthorisationRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(decide(request));
        }
    }

    private sealed class TestConnector(
        string connectorId,
        IReadOnlyCollection<DataSourceKind> supportedSourceKinds,
        Func<DataConnectorDiscoveryRequest, DataConnectorDiscoveryBatch> discover) : IDataConnector
    {
        public string ConnectorId => connectorId;
        public IReadOnlyCollection<DataSourceKind> SupportedSourceKinds => supportedSourceKinds;
        public DataConnectorDiscoveryRequest? LastRequest { get; private set; }

        public ValueTask<DataConnectorDiscoveryBatch> DiscoverAsync(
            DataConnectorDiscoveryRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastRequest = request;
            return ValueTask.FromResult(discover(request));
        }
    }
}
