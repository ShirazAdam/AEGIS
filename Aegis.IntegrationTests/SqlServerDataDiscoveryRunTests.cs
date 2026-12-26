using Aegis.Audit;
using Aegis.DataContext;
using Aegis.DataDiscovery;
using Aegis.Governance;
using Aegis.Persistence;
using Microsoft.Data.SqlClient;

namespace Aegis.IntegrationTests;

public sealed partial class SqlServerDataCatalogueTests
{
    [SqlServerFact]
    public async Task OnlyAuthoritativeCompletionStalesUnseenAssetsAndRediscoveryReactivatesThem()
    {
        var connectionString = await MigrateAsync();
        var tenant = Guid.NewGuid();
        var scope = new DataAccessScope(tenant, SubjectId);
        var source = new DataSourceReference("sqlserver", "main", DataSourceKind.SqlServer);
        var other = new DataSourceReference("sqlserver", "other", DataSourceKind.SqlServer);
        var store = new SqlServerDataCatalogue(connectionString);
        var audit = new SqlServerAuditEventStore(connectionString);
        var authority = Guid.NewGuid();
        var first = Asset(tenant, source, Guid.NewGuid(), "First", null);
        var second = Asset(tenant, source, Guid.NewGuid(), "Second", null);
        var isolated = Asset(tenant, other, Guid.NewGuid(), "Other source", null);
        var otherTenant = Guid.NewGuid();
        var foreign = Asset(otherTenant, source, first.Id, "Other tenant", null);
        DataConnectorDiscoveryResult result = new(source, DataDiscoveryStatus.Complete, [first, second], authorityId: authority);
        var connector = new RunConnector((_, _) => ValueTask.FromResult(new DataConnectorDiscoveryBatch([result])));
        var (service, execution) = await DiscoveryManagerAsync(tenant, [source, other], store, audit, connector);
        await store.UpsertAssetAsync(Context(tenant, execution), isolated, null);
        await store.UpsertAssetAsync(Context(otherTenant, Guid.NewGuid()), foreign, null);

        var initial = await ExecuteRunAsync(service, scope, source);
        Assert.Equal((DataDiscoveryRunStatus.Complete, 2, 0), (initial.Status, initial.SeenAssets, initial.StaledAssets));

        result = new(source, DataDiscoveryStatus.Partial);
        Assert.Equal(DataDiscoveryRunStatus.Partial, (await ExecuteRunAsync(service, scope, source)).Status);
        result = new(source, DataDiscoveryStatus.Failed);
        Assert.Equal(DataDiscoveryRunStatus.Failed, (await ExecuteRunAsync(service, scope, source)).Status);
        result = new(source, DataDiscoveryStatus.Complete, authorityId: Guid.NewGuid());
        Assert.Equal("AuthorityChanged", (await ExecuteRunAsync(service, scope, source)).ReasonCode);
        var cancelled = Guid.NewGuid();
        await service.StartAsync(scope, source, cancelled);
        Assert.Equal(DataDiscoveryRunStatus.Cancelled, (await service.CancelAsync(scope, source, cancelled)).Status);
        Assert.Equal(DataDiscoveryRunStatus.Cancelled, (await service.ExecuteAsync(scope, source, cancelled)).Status);
        Assert.Empty((await service.ListStaleAsync(scope, source)).Items);

        result = new(source, DataDiscoveryStatus.Complete, authorityId: authority);
        var removal = await ExecuteRunAsync(service, scope, source);
        Assert.Equal((DataDiscoveryRunStatus.Complete, 0, 2), (removal.Status, removal.SeenAssets, removal.StaledAssets));
        var page = await service.ListStaleAsync(scope, source, pageSize: 1);
        Assert.NotNull(page.NextAfter);
        var next = await service.ListStaleAsync(scope, source, after: page.NextAfter, pageSize: 1);
        Assert.Null(next.NextAfter);
        var staleItems = page.Items.Concat(next.Items).ToArray();
        Assert.True(new[] { first.Id, second.Id }.ToHashSet().SetEquals(staleItems.Select(item => item.AssetId)));
        Assert.All(staleItems, item =>
        {
            Assert.Equal(removal.RunId, item.StaleSinceRunId);
            Assert.Equal(initial.RunId, item.LastSeenRunId);
            Assert.NotNull(item.LastSeenAt);
            Assert.Equal(2, item.FieldCount);
        });
        Assert.Empty(await store.GetAssetsAsync(tenant, [first.Id, second.Id]));
        Assert.Equal(isolated.Id, Assert.Single(await store.GetAssetsAsync(tenant, [isolated.Id])).Id);
        Assert.Equal(foreign.Name, Assert.Single(await store.GetAssetsAsync(otherTenant, [first.Id])).Name);

        result = new(source, DataDiscoveryStatus.Complete, [first], authorityId: authority);
        var rediscovery = await ExecuteRunAsync(service, scope, source);
        Assert.Equal(first.Id, Assert.Single(await store.GetAssetsAsync(tenant, [first.Id, second.Id])).Id);
        Assert.Equal(second.Id, Assert.Single((await service.ListStaleAsync(scope, source)).Items).AssetId);
        var active = Assert.Single((await store.ListAssetsAsync(tenant, source, null, 10)).Items);
        Assert.Equal(rediscovery.RunId, active.LastSeenRunId);
        Assert.False(active.IsStale);
        var replay = await new ExecutionReplayService(audit).ReplayAsync(tenant, execution);
        Assert.True(replay.IntegrityVerified);
        Assert.Contains(replay.Events, entry => entry.Name == "DataDiscoveryRun" && entry.OperationId == removal.RunId
            && entry.Attributes["staledAssets"] == "2");
    }

    [SqlServerFact]
    public async Task AResumedAttemptFencesTheOriginalAndRepeatedOperationsDoNotRescan()
    {
        var connectionString = await MigrateAsync();
        var tenant = Guid.NewGuid();
        var scope = new DataAccessScope(tenant, SubjectId);
        var source = new DataSourceReference("sqlserver", "fenced", DataSourceKind.SqlServer);
        var asset = Asset(tenant, source, Guid.NewGuid(), "Seen by retry", null);
        var store = new SqlServerDataCatalogue(connectionString);
        var authority = Guid.NewGuid();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var connector = new RunConnector(async (_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.SetResult();
                await unblock.Task.WaitAsync(token);
                return new([new(source, DataDiscoveryStatus.Complete, authorityId: authority)]);
            }

            return new([new(source, DataDiscoveryStatus.Complete, [asset], authorityId: authority)]);
        });
        var (service, execution) = await DiscoveryManagerAsync(tenant, [source], store, new InMemoryAuditEventStore(), connector);
        var runId = Guid.NewGuid();
        var started = await service.StartAsync(scope, source, runId);
        Assert.Equal(started, await service.StartAsync(scope, source, runId));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var original = service.ExecuteAsync(scope, source, runId, deadline.Token).AsTask();
        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            var duplicate = await service.ExecuteAsync(scope, source, runId, deadline.Token);
            Assert.Equal((DataDiscoveryRunStatus.Running, 1, 1), (duplicate.Status, duplicate.Attempt, calls));
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await store.UpsertAssetAsync(Context(tenant, execution), asset, null, deadline.Token));
            await ExecuteAsync(connectionString, $"""
                UPDATE dbo.DataDiscoveryRuns SET LeaseUntil = DATEADD(second, -1, SYSUTCDATETIME())
                WHERE TenantId = '{tenant:D}' AND RunId = '{runId:D}';
                """);
            var resumed = await service.ExecuteAsync(scope, source, runId, deadline.Token);
            Assert.Equal((DataDiscoveryRunStatus.Complete, 2, 1), (resumed.Status, resumed.Attempt, resumed.SeenAssets));
            unblock.SetResult();
            Assert.Equal(resumed, await original);
            Assert.Equal(resumed, await service.ExecuteAsync(scope, source, runId));
            Assert.Equal(2, calls);
            Assert.Empty((await service.ListStaleAsync(scope, source)).Items);
        }
        finally
        {
            unblock.TrySetResult();
            await original;
        }

        var cancellationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellable = new RunConnector(async (_, token) =>
        {
            cancellationEntered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new([new(source, DataDiscoveryStatus.Complete, authorityId: authority)]);
        });
        var (cancellingService, _) = await DiscoveryManagerAsync(tenant, [source], store, new InMemoryAuditEventStore(), cancellable);
        var cancellationRun = await cancellingService.StartAsync(scope, source, Guid.NewGuid(), deadline.Token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var inFlight = cancellingService.ExecuteAsync(scope, source, cancellationRun.RunId, cancel.Token).AsTask();
        await cancellationEntered.Task.WaitAsync(deadline.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inFlight);
        var cancelled = await cancellingService.StartAsync(scope, source, cancellationRun.RunId, deadline.Token);
        Assert.Equal(DataDiscoveryRunStatus.Cancelled, cancelled.Status);
        Assert.Equal(asset.Id, Assert.Single(await store.GetAssetsAsync(tenant, [asset.Id], deadline.Token)).Id);
    }

    [SqlServerFact]
    public async Task DeniedScopeNeverCallsConnectorAndFailedCompletionAuditRollsBackStaleChanges()
    {
        var connectionString = await MigrateAsync();
        var tenant = Guid.NewGuid();
        var scope = new DataAccessScope(tenant, SubjectId);
        var source = new DataSourceReference("sqlserver", "audited", DataSourceKind.SqlServer);
        var other = new DataSourceReference("sqlserver", "other", DataSourceKind.SqlServer);
        var store = new SqlServerDataCatalogue(connectionString);
        var audit = new SqlServerAuditEventStore(connectionString);
        var calls = 0;
        var authority = Guid.NewGuid();
        var connector = new RunConnector((_, _) =>
        {
            calls++;
            return ValueTask.FromResult(new DataConnectorDiscoveryBatch(
                [new(source, DataDiscoveryStatus.Complete, authorityId: authority)]));
        });
        var (service, execution) = await DiscoveryManagerAsync(tenant, [source, other], store, audit, connector);
        var (legacyOnly, _) = await DiscoveryManagerAsync(tenant, [source], store, audit, connector, allowManage: false);
        await Assert.ThrowsAsync<DataCatalogueAccessDeniedException>(async () =>
            await legacyOnly.StartAsync(scope, source, Guid.NewGuid()));
        await Assert.ThrowsAsync<DataCatalogueAccessDeniedException>(async () =>
            await service.StartAsync(new DataAccessScope(Guid.NewGuid(), SubjectId), source, Guid.NewGuid()));
        var started = await service.StartAsync(scope, source, Guid.NewGuid());
        await Assert.ThrowsAsync<DataCatalogueAccessDeniedException>(async () =>
            await service.ExecuteAsync(scope, other, started.RunId));
        Assert.Equal(0, calls);

        var asset = Asset(tenant, source, Guid.NewGuid(), "Retained on rollback", null);
        await store.UpsertAssetAsync(Context(tenant, execution), asset, null);
        var trigger = $"TR_DiscoveryAudit_{Guid.NewGuid():N}";
        await ExecuteAsync(connectionString, $"""
            CREATE TRIGGER dbo.{trigger} ON dbo.ExecutionAuditEvents AFTER INSERT AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM inserted WHERE TenantId = '{tenant:D}' AND EventName = 'DataDiscoveryRun'
                    AND JSON_VALUE(AttributesJson, '$.transition') = 'Finished')
                    THROW 51020, 'Injected discovery completion audit failure.', 1;
            END;
            """);
        try
        {
            var failure = await Assert.ThrowsAsync<SqlException>(async () =>
                await service.ExecuteAsync(scope, source, started.RunId));
            Assert.Equal(51020, failure.Number);
            Assert.Equal(asset.Id, Assert.Single(await store.GetAssetsAsync(tenant, [asset.Id])).Id);
            Assert.Empty((await service.ListStaleAsync(scope, source)).Items);
            Assert.Equal(DataDiscoveryRunStatus.Running, (await service.StartAsync(scope, source, started.RunId)).Status);
            Assert.Equal(1, calls);
        }
        finally
        {
            await ExecuteAsync(connectionString, $"DROP TRIGGER dbo.{trigger};");
        }
    }

    internal static async Task<(GovernedDataDiscovery Service, Guid ExecutionId)> DiscoveryManagerAsync(
        Guid tenantId, DataSourceReference[] sources, SqlServerDataCatalogue store, IAuditEventStore audit,
        IDataConnector connector, bool allowManage = true)
    {
        var permissions = new List<GovernancePermission> { new(GovernanceActions.DiscoverData, GovernanceResourceKind.DataSource) };
        if (allowManage)
        {
            permissions.Add(new(GovernanceActions.ManageDataDiscovery, GovernanceResourceKind.DataSource));
        }

        var (scope, scopes, authorisation) = await GovernAsync(tenantId, permissions,
            sources.Select(source => new GovernanceResourceBoundary(
                GovernanceResourceKind.DataSource, DataCatalogueContent.SourceResourceId(source))));
        return (new GovernedDataDiscovery([connector], store, scopes,
            new GovernanceDataAuthorisation(scopes, authorisation, audit), authorisation), scope.ExecutionId);
    }

    internal static async Task<DataDiscoveryRun> ExecuteRunAsync(GovernedDataDiscovery service, DataAccessScope scope,
        DataSourceReference source)
    {
        var run = await service.StartAsync(scope, source, Guid.NewGuid());
        return await service.ExecuteAsync(scope, source, run.RunId);
    }

    internal sealed class RunConnector(Func<DataConnectorDiscoveryRequest, CancellationToken,
        ValueTask<DataConnectorDiscoveryBatch>> discover) : IDataConnector
    {
        public string ConnectorId => "sqlserver";
        public IReadOnlyCollection<DataSourceKind> SupportedSourceKinds { get; } = [DataSourceKind.SqlServer];

        public ValueTask<DataConnectorDiscoveryBatch> DiscoverAsync(DataConnectorDiscoveryRequest request,
            CancellationToken cancellationToken = default) => discover(request, cancellationToken);
    }
}
