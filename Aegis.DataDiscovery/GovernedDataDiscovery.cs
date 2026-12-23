using Aegis.DataContext;
using Aegis.Governance;

namespace Aegis.DataDiscovery;

public sealed class GovernedDataDiscovery(
    IEnumerable<IDataConnector> connectors,
    IDataDiscoveryRunStore store,
    ICurrentExecutionScopeAccessor scopes,
    IExecutionScopedDataAccessAuthoriser dataAuthoriser,
    IAuthorisationService authorisation) : IGovernedDataDiscovery
{
    private readonly IReadOnlyDictionary<string, IDataConnector> _connectors = DataDiscoveryService.BuildConnectorMap(connectors);

    public async ValueTask<DataDiscoveryRun> StartAsync(DataAccessScope scope, DataSourceReference source, Guid runId,
        CancellationToken cancellationToken = default)
    {
        var context = await AuthoriseAsync(scope, source, runId, cancellationToken);
        return await store.StartDiscoveryAsync(context, source, cancellationToken);
    }

    public async ValueTask<DataDiscoveryRun> ExecuteAsync(DataAccessScope scope, DataSourceReference source, Guid runId,
        CancellationToken cancellationToken = default)
    {
        var context = await AuthoriseAsync(scope, source, runId, cancellationToken);
        var (run, claimed) = await store.ClaimDiscoveryAsync(context, source, cancellationToken);
        if (!claimed)
        {
            return run;
        }

        DataDiscoverySnapshot snapshot;
        try
        {
            snapshot = await EnumerateAsync(scope, source, cancellationToken);
            var current = await AuthoriseAsync(scope, source, runId, cancellationToken);
            if (current != context)
            {
                throw new DataCatalogueAccessDeniedException("DiscoveryExecutionChanged");
            }

            cancellationToken.ThrowIfCancellationRequested();
            return await store.FinishDiscoveryAsync(context, source, run.Attempt, snapshot, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Only this attempt can record cancellation; an already committed result is not overwritten.
            await store.FinishDiscoveryAsync(context, source, run.Attempt,
                new(DataDiscoveryRunStatus.Cancelled, [], null, "Cancelled"), CancellationToken.None);
            throw;
        }
    }

    public async ValueTask<DataDiscoveryRun> CancelAsync(DataAccessScope scope, DataSourceReference source, Guid runId,
        CancellationToken cancellationToken = default)
    {
        var context = await AuthoriseAsync(scope, source, runId, cancellationToken);
        return await store.CancelDiscoveryAsync(context, source, cancellationToken);
    }

    public async ValueTask<DataCataloguePage> ListStaleAsync(DataAccessScope scope, DataSourceReference source,
        Guid? after = null, int pageSize = 50, CancellationToken cancellationToken = default)
    {
        var context = await AuthoriseAsync(scope, source, Guid.NewGuid(), cancellationToken);
        return await store.ListStaleAssetsAsync(context.Write.TenantId, source, after, pageSize, cancellationToken);
    }

    private async ValueTask<DataDiscoveryRunContext> AuthoriseAsync(DataAccessScope scope, DataSourceReference source,
        Guid runId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentOutOfRangeException.ThrowIfEqual(runId, Guid.Empty);
        DataCatalogueContent.ValidateSource(source);
        var execution = await scopes.GetCurrentScopeAsync(cancellationToken);
        if (execution is null || !execution.IsAuthenticated ||
            execution.TenantId != scope.TenantId || execution.SubjectId != scope.SubjectId)
        {
            throw new DataCatalogueAccessDeniedException("TrustedScopeRequired");
        }

        var decision = await dataAuthoriser.AuthoriseAsync(
            new DataAuthorisationRequest(scope, DataAccessOperation.Discover, sources: [source]), execution, cancellationToken);
        DataDiscoveryService.EnsureMatchingDecision(decision, scope, DataAccessOperation.Discover);
        if (!decision.IsAllowed || !decision.AllowedSources.Contains(source))
        {
            throw new DataCatalogueAccessDeniedException("AuthorisationDenied");
        }

        var resource = new GovernanceResource(execution.TenantId, GovernanceResourceKind.DataSource,
            DataCatalogueContent.SourceResourceId(source));
        var request = new AuthorisationRequest(execution, GovernanceActions.ManageDataDiscovery, resource);
        var management = await authorisation.AuthoriseAsync(request, cancellationToken);
        if (management.Request != request || !management.IsAllowed)
        {
            throw new DataCatalogueAccessDeniedException("DiscoveryManagementDenied");
        }

        return new DataDiscoveryRunContext(
            new DataCatalogueWriteContext(execution.TenantId, execution.ExecutionId, execution.ActorId, runId),
            execution.SubjectId);
    }

    private async ValueTask<DataDiscoverySnapshot> EnumerateAsync(DataAccessScope scope, DataSourceReference source,
        CancellationToken cancellationToken)
    {
        if (!_connectors.TryGetValue(source.ConnectorId, out var connector) ||
            !connector.SupportedSourceKinds.Contains(source.Kind))
        {
            return new(DataDiscoveryRunStatus.Failed, [], null, "ConnectorUnavailable");
        }

        DataConnectorDiscoveryBatch batch;
        try
        {
            batch = await connector.DiscoverAsync(
                new DataConnectorDiscoveryRequest(scope, [source], DataDiscoverySnapshot.MaximumAssets), cancellationToken);
        }
        catch (DataConnectorException)
        {
            return new(DataDiscoveryRunStatus.Failed, [], null, "ConnectorFailed");
        }

        if (batch?.Results.Count != 1 || batch.Results[0] is not { } result || result.Source != source)
        {
            return new(DataDiscoveryRunStatus.Failed, [], null, "InvalidSourceResult");
        }

        if (result.Status is not (DataDiscoveryStatus.Complete or DataDiscoveryStatus.Partial))
        {
            return new(DataDiscoveryRunStatus.Failed, [], null, "ConnectorFailed");
        }

        if (result.Assets.Count > DataDiscoverySnapshot.MaximumAssets)
        {
            return new(DataDiscoveryRunStatus.Partial, [], null, "AssetLimitReached");
        }

        var ids = new HashSet<Guid>();
        try
        {
            foreach (var asset in result.Assets)
            {
                if (asset.TenantId != scope.TenantId || asset.Source != source ||
                    asset.Id == Guid.Empty || !ids.Add(asset.Id) || !Enum.IsDefined(asset.Classification) ||
                    !Enum.IsDefined(asset.DiscoveryStatus))
                {
                    return new(DataDiscoveryRunStatus.Failed, [], null, "InvalidAssetIdentity");
                }

                DataCatalogueContent.ValidateForStorage(asset);
            }
        }
        catch (ArgumentException)
        {
            return new(DataDiscoveryRunStatus.Failed, [], null, "InvalidAssetMetadata");
        }

        if (result.Status != DataDiscoveryStatus.Complete || result.Issues.Count != 0 ||
            result.Assets.Any(asset => asset.DiscoveryStatus != DataDiscoveryStatus.Complete))
        {
            return new(DataDiscoveryRunStatus.Partial, result.Assets, null, "EnumerationIncomplete");
        }

        return result.AuthorityId is { } authority
            ? new(DataDiscoveryRunStatus.Complete, result.Assets, authority, null)
            : new(DataDiscoveryRunStatus.Partial, result.Assets, null, "AuthorityNotEstablished");
    }
}
