using Aegis.DataContext;

namespace Aegis.DataDiscovery;

public sealed class DataDiscoveryService : IDataDiscoveryService
{
    private readonly IReadOnlyDictionary<string, IDataConnector> _connectors;
    private readonly IDataCatalogue _catalogue;
    private readonly IDataAccessAuthoriser _authoriser;

    public DataDiscoveryService(
        IEnumerable<IDataConnector> connectors,
        IDataCatalogue catalogue,
        IDataAccessAuthoriser authoriser)
    {
        _catalogue = catalogue ?? throw new ArgumentNullException(nameof(catalogue));
        _authoriser = authoriser ?? throw new ArgumentNullException(nameof(authoriser));
        _connectors = BuildConnectorMap(connectors);
    }

    internal static IReadOnlyDictionary<string, IDataConnector> BuildConnectorMap(IEnumerable<IDataConnector> connectors)
    {
        ArgumentNullException.ThrowIfNull(connectors);
        var connectorMap = new Dictionary<string, IDataConnector>(StringComparer.Ordinal);
        foreach (var connector in connectors)
        {
            ArgumentNullException.ThrowIfNull(connector);
            if (string.IsNullOrWhiteSpace(connector.ConnectorId))
            {
                throw new ArgumentException("Connector identifiers must not be empty.", nameof(connectors));
            }

            if (!connectorMap.TryAdd(connector.ConnectorId, connector))
            {
                throw new ArgumentException($"Connector identifier '{connector.ConnectorId}' is registered more than once.", nameof(connectors));
            }
        }

        return connectorMap;
    }

    public async ValueTask<DataDiscoveryResult> DiscoverAsync(
        DataDiscoveryRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Sources.Count == 0)
        {
            return new DataDiscoveryResult(Array.Empty<DataSourceDiscoveryResult>(), DateTimeOffset.UtcNow);
        }

        var decision = await _authoriser.AuthoriseAsync(
            new DataAuthorisationRequest(
                request.Scope,
                DataAccessOperation.Discover,
                sources: request.Sources),
            cancellationToken);
        EnsureMatchingDecision(decision, request.Scope, DataAccessOperation.Discover);

        var results = new Dictionary<DataSourceReference, DataSourceDiscoveryResult>();
        var authorisedGroups = new Dictionary<IDataConnector, List<DataSourceReference>>();
        foreach (var source in request.Sources)
        {
            if (!decision.IsAllowed || !decision.AllowedSources.Contains(source))
            {
                results[source] = new DataSourceDiscoveryResult(
                    source,
                    DataDiscoveryStatus.NotAuthorised,
                    0,
                    [new DataDiscoveryIssue("AuthorisationDenied", retryable: false)]);
                continue;
            }

            if (!_connectors.TryGetValue(source.ConnectorId, out var connector) ||
                !connector.SupportedSourceKinds.Contains(source.Kind))
            {
                results[source] = new DataSourceDiscoveryResult(
                    source,
                    DataDiscoveryStatus.Unsupported,
                    0,
                    [new DataDiscoveryIssue("ConnectorUnavailable", retryable: false)]);
                continue;
            }

            if (!authorisedGroups.TryGetValue(connector, out var sources))
            {
                sources = [];
                authorisedGroups.Add(connector, sources);
            }

            sources.Add(source);
        }

        foreach (var (connector, sources) in authorisedGroups)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DataConnectorDiscoveryBatch batch;
            try
            {
                batch = await connector.DiscoverAsync(
                    new DataConnectorDiscoveryRequest(request.Scope, sources),
                    cancellationToken);
            }
            catch (DataConnectorException exception)
            {
                foreach (var source in sources)
                {
                    results[source] = new DataSourceDiscoveryResult(
                        source,
                        DataDiscoveryStatus.Failed,
                        0,
                        [new DataDiscoveryIssue(exception.IssueCode, exception.Retryable)]);
                }

                continue;
            }

            ArgumentNullException.ThrowIfNull(batch);
            var requestedSources = sources.ToHashSet();
            var returnedSources = new HashSet<DataSourceReference>();
            foreach (var sourceResult in batch.Results)
            {
                if (sourceResult is null)
                {
                    throw new InvalidOperationException("A connector returned a null source result.");
                }

                if (!requestedSources.Contains(sourceResult.Source) || !returnedSources.Add(sourceResult.Source))
                {
                    throw new InvalidOperationException("A connector returned an unrequested or duplicate source result.");
                }

                var assetIds = new HashSet<Guid>();
                foreach (var asset in sourceResult.Assets)
                {
                    if (asset is null ||
                        asset.TenantId != request.Scope.TenantId ||
                        asset.Source != sourceResult.Source ||
                        !Enum.IsDefined(asset.Classification) ||
                        !Enum.IsDefined(asset.DiscoveryStatus))
                    {
                        throw new InvalidOperationException("A connector returned an asset outside the authorised tenant or source.");
                    }

                    if (asset.Id == Guid.Empty || !assetIds.Add(asset.Id) ||
                        asset.Provenance.Source != sourceResult.Source ||
                        asset.Fields.Any(field =>
                            field is null ||
                            field.Id == Guid.Empty ||
                            field.TenantId != request.Scope.TenantId ||
                            field.AssetId != asset.Id ||
                            field.Provenance.Source != sourceResult.Source ||
                            !Enum.IsDefined(field.Classification)) ||
                        asset.Lineage.Any(edge =>
                            edge is null ||
                            edge.SourceAssetId == Guid.Empty ||
                            edge.TargetAssetId == Guid.Empty ||
                            edge.TenantId != request.Scope.TenantId ||
                            edge.TargetAssetId != asset.Id ||
                            edge.Provenance.Source != sourceResult.Source))
                    {
                        throw new InvalidOperationException("A connector returned inconsistent asset metadata or provenance.");
                    }

                    await _catalogue.UpsertAsync(request.Scope, asset, cancellationToken);
                }

                var status = sourceResult.Status;
                var issues = sourceResult.Issues.ToList();
                if (status == DataDiscoveryStatus.Complete &&
                    sourceResult.Assets.Any(asset => asset.DiscoveryStatus != DataDiscoveryStatus.Complete))
                {
                    status = DataDiscoveryStatus.Partial;
                    issues.Add(new DataDiscoveryIssue("AssetDiscoveryIncomplete", retryable: false));
                }

                results[sourceResult.Source] = new DataSourceDiscoveryResult(
                    sourceResult.Source,
                    status,
                    sourceResult.Assets.Count,
                    issues);
            }

            foreach (var source in sources.Where(source => !returnedSources.Contains(source)))
            {
                results[source] = new DataSourceDiscoveryResult(
                    source,
                    DataDiscoveryStatus.Partial,
                    0,
                    [new DataDiscoveryIssue("ConnectorOmittedSourceResult", retryable: false)]);
            }
        }

        return new DataDiscoveryResult(
            request.Sources.Select(source => results[source]),
            DateTimeOffset.UtcNow);
    }

    internal static void EnsureMatchingDecision(
        DataAuthorisationDecision decision,
        DataAccessScope scope,
        DataAccessOperation operation)
    {
        ArgumentNullException.ThrowIfNull(decision);
        if (decision.Scope != scope || decision.Operation != operation)
        {
            throw new InvalidOperationException("The authorisation decision does not match the requested tenant, subject and operation.");
        }
    }
}
