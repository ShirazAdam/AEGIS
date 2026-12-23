using Aegis.DataContext;
using Aegis.Governance;

namespace Aegis.DataDiscovery;

/// <summary>
/// Governs durable catalogue access. Writes and source listings require the trusted current
/// execution scope and an audited <c>data.discover</c> decision for the exact source; write
/// attribution (tenant, execution, actor and operation) comes from that scope, never from the asset.
/// Reads are tenant-filtered and must remain behind an authorised context provider.
/// </summary>
public sealed class GovernedDataCatalogue : IDataCatalogue
{
    private readonly IDurableDataCatalogue _store;
    private readonly ICurrentExecutionScopeAccessor _scopeAccessor;
    private readonly IExecutionScopedDataAccessAuthoriser _authoriser;

    public GovernedDataCatalogue(
        IDurableDataCatalogue store,
        ICurrentExecutionScopeAccessor scopeAccessor,
        IExecutionScopedDataAccessAuthoriser authoriser)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _scopeAccessor = scopeAccessor ?? throw new ArgumentNullException(nameof(scopeAccessor));
        _authoriser = authoriser ?? throw new ArgumentNullException(nameof(authoriser));
    }

    /// <summary>
    /// Discovery write path. Last-writer-wins for the same source, but an identifier that is already
    /// catalogued under a different source is rejected rather than silently ignored.
    /// </summary>
    public async ValueTask UpsertAsync(
        DataAccessScope scope,
        IDataAsset asset,
        CancellationToken cancellationToken = default)
    {
        var result = await UpsertAsync(scope, asset, expectedVersion: null, cancellationToken);
        if (result.Outcome == DataCatalogueWriteOutcome.IdentityConflict)
        {
            throw new InvalidOperationException("The asset identifier is already catalogued for a different source.");
        }
    }

    public async ValueTask<DataCatalogueWriteResult> UpsertAsync(
        DataAccessScope scope,
        IDataAsset asset,
        long? expectedVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(asset);
        cancellationToken.ThrowIfCancellationRequested();
        if (scope.TenantId != asset.TenantId)
        {
            throw new InvalidOperationException("An asset cannot be catalogued outside its tenant scope.");
        }

        DataCatalogueContent.ValidateForStorage(asset);
        var executionScope = await AuthoriseSourceAsync(scope, asset.Source, cancellationToken);
        return await _store.UpsertAssetAsync(
            new DataCatalogueWriteContext(
                executionScope.TenantId,
                executionScope.ExecutionId,
                executionScope.ActorId,
                Guid.NewGuid()),
            asset,
            expectedVersion,
            cancellationToken);
    }

    public ValueTask<IReadOnlyList<IDataAsset>> GetAssetsAsync(
        DataAccessScope scope,
        IReadOnlyCollection<Guid> assetIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(assetIds);
        cancellationToken.ThrowIfCancellationRequested();
        return _store.GetAssetsAsync(scope.TenantId, assetIds, cancellationToken);
    }

    public async ValueTask<DataCataloguePage> ListSourceAssetsAsync(
        DataAccessScope scope,
        DataSourceReference source,
        Guid? after = null,
        int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        DataCatalogueContent.ValidateSource(source);
        if (pageSize is < 1 or > DataCatalogueLimits.MaximumPageSize)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize));
        }

        cancellationToken.ThrowIfCancellationRequested();
        await AuthoriseSourceAsync(scope, source, cancellationToken);
        return await _store.ListAssetsAsync(scope.TenantId, source, after, pageSize, cancellationToken);
    }

    private async ValueTask<ExecutionScope> AuthoriseSourceAsync(
        DataAccessScope scope,
        DataSourceReference source,
        CancellationToken cancellationToken)
    {
        var executionScope = await _scopeAccessor.GetCurrentScopeAsync(cancellationToken);
        if (executionScope is null ||
            !executionScope.IsAuthenticated ||
            executionScope.TenantId != scope.TenantId ||
            !StringComparer.Ordinal.Equals(executionScope.SubjectId, scope.SubjectId))
        {
            throw new DataCatalogueAccessDeniedException("TrustedScopeRequired");
        }

        var decision = await _authoriser.AuthoriseAsync(
            new DataAuthorisationRequest(scope, DataAccessOperation.Discover, sources: [source]),
            executionScope,
            cancellationToken);
        DataDiscoveryService.EnsureMatchingDecision(decision, scope, DataAccessOperation.Discover);
        if (!decision.IsAllowed || !decision.AllowedSources.Contains(source))
        {
            throw new DataCatalogueAccessDeniedException("AuthorisationDenied");
        }

        return executionScope;
    }
}
