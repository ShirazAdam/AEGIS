using System.Collections.Concurrent;
using Aegis.DataContext;

namespace Aegis.DataDiscovery;

public sealed class InMemoryDataCatalogue : IDataCatalogue
{
    private readonly ConcurrentDictionary<(Guid TenantId, Guid AssetId), IDataAsset> _assets = new();

    public ValueTask UpsertAsync(
        DataAccessScope scope,
        IDataAsset asset,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(asset);
        if (scope.TenantId != asset.TenantId)
        {
            throw new InvalidOperationException("An asset cannot be catalogued outside its tenant scope.");
        }

        _assets[(asset.TenantId, asset.Id)] = asset;
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<IDataAsset>> GetAssetsAsync(
        DataAccessScope scope,
        IReadOnlyCollection<Guid> assetIds,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(assetIds);

        IReadOnlyList<IDataAsset> assets = Array.AsReadOnly(assetIds
            .Distinct()
            .Select(id => _assets.TryGetValue((scope.TenantId, id), out var asset) ? asset : null)
            .Where(asset => asset is not null)
            .Cast<IDataAsset>()
            .ToArray());

        return ValueTask.FromResult(assets);
    }
}
