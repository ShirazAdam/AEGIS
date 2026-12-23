namespace Aegis.DataContext;

public enum DataDiscoveryRunStatus
{
    Pending,
    Running,
    Complete,
    Partial,
    Failed,
    Cancelled
}

public sealed record DataDiscoveryRun(
    Guid RunId,
    DataSourceReference Source,
    DataDiscoveryRunStatus Status,
    int Attempt,
    DateTimeOffset StartedAt,
    DateTimeOffset? LeaseUntil,
    DateTimeOffset? FinishedAt,
    int SeenAssets,
    int StaledAssets,
    string? ReasonCode);

public interface IGovernedDataDiscovery
{
    ValueTask<DataDiscoveryRun> StartAsync(DataAccessScope scope, DataSourceReference source, Guid runId,
        CancellationToken cancellationToken = default);

    ValueTask<DataDiscoveryRun> ExecuteAsync(DataAccessScope scope, DataSourceReference source, Guid runId,
        CancellationToken cancellationToken = default);

    ValueTask<DataDiscoveryRun> CancelAsync(DataAccessScope scope, DataSourceReference source, Guid runId,
        CancellationToken cancellationToken = default);

    ValueTask<DataCataloguePage> ListStaleAsync(DataAccessScope scope, DataSourceReference source,
        Guid? after = null, int pageSize = 50, CancellationToken cancellationToken = default);
}

public sealed record DataDiscoveryRunContext(DataCatalogueWriteContext Write, string SubjectId);

public sealed record DataDiscoverySnapshot(
    DataDiscoveryRunStatus Status,
    IReadOnlyList<IDataAsset> Assets,
    Guid? AuthorityId,
    string? ReasonCode)
{
    public const int MaximumAssets = 100;
    public const int MaximumStaleChanges = 1_000;
}

// Trusted persistence boundary. Only the governed host service should call it.
public interface IDataDiscoveryRunStore
{
    ValueTask<DataDiscoveryRun> StartDiscoveryAsync(DataDiscoveryRunContext context, DataSourceReference source,
        CancellationToken cancellationToken);

    ValueTask<(DataDiscoveryRun Run, bool Claimed)> ClaimDiscoveryAsync(DataDiscoveryRunContext context,
        DataSourceReference source, CancellationToken cancellationToken);

    ValueTask<DataDiscoveryRun> FinishDiscoveryAsync(DataDiscoveryRunContext context, DataSourceReference source,
        int attempt, DataDiscoverySnapshot snapshot, CancellationToken cancellationToken);

    ValueTask<DataDiscoveryRun> CancelDiscoveryAsync(DataDiscoveryRunContext context, DataSourceReference source,
        CancellationToken cancellationToken);

    ValueTask<DataCataloguePage> ListStaleAssetsAsync(Guid tenantId, DataSourceReference source,
        Guid? after, int pageSize, CancellationToken cancellationToken);
}
