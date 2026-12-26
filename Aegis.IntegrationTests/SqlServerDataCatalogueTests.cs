using System.Text;
using Aegis.Audit;
using Aegis.DataContext;
using Aegis.DataDiscovery;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Aegis.Persistence;
using Microsoft.Data.SqlClient;

namespace Aegis.IntegrationTests;

[Collection(SqlServerExecutionGraphCollection.Name)]
public sealed partial class SqlServerDataCatalogueTests
{
    private const string ConnectionStringVariable = "AEGIS_SQLSERVER_CONNECTION_STRING";
    internal const string SubjectId = "catalogue-user";

    [SqlServerFact]
    public async Task CatalogueWritesAreVersionedIdempotentTenantIsolatedAndAudited()
    {
        var connectionString = await MigrateAsync();
        var store = new SqlServerDataCatalogue(connectionString);
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        var source = new DataSourceReference("sqlserver", "sales", DataSourceKind.SqlServer);
        var assetId = Guid.NewGuid();
        var upstreamId = Guid.NewGuid();
        var original = Asset(tenantA, source, assetId, "Orders", upstreamId);
        var revised = Asset(tenantA, source, assetId, "Orders revised", upstreamId);

        var created = await store.UpsertAssetAsync(Context(tenantA, executionId), original, expectedVersion: 0);
        var replayed = await store.UpsertAssetAsync(Context(tenantA, executionId), original, expectedVersion: 0);
        var stale = await store.UpsertAssetAsync(Context(tenantA, executionId), revised, expectedVersion: 0);
        var updated = await store.UpsertAssetAsync(Context(tenantA, executionId), revised, expectedVersion: 1);
        var movedSource = await store.UpsertAssetAsync(
            Context(tenantA, executionId),
            Asset(tenantA, new DataSourceReference("sqlserver", "finance", DataSourceKind.SqlServer), assetId, "Orders", null),
            expectedVersion: null);
        var changedKind = await store.UpsertAssetAsync(
            Context(tenantA, executionId),
            Asset(tenantA, new DataSourceReference("sqlserver", "sales", DataSourceKind.PostgreSql), Guid.NewGuid(), "Orders", null),
            expectedVersion: null);
        var otherTenant = await store.UpsertAssetAsync(
            Context(tenantB, Guid.NewGuid()),
            Asset(tenantB, source, assetId, "Tenant B orders", null),
            expectedVersion: null);

        Assert.Equal((DataCatalogueWriteOutcome.Created, 1L), (created.Outcome, created.Version));
        Assert.Equal((DataCatalogueWriteOutcome.Unchanged, 1L), (replayed.Outcome, replayed.Version));
        Assert.Equal((DataCatalogueWriteOutcome.VersionConflict, 1L), (stale.Outcome, stale.Version));
        Assert.Equal((DataCatalogueWriteOutcome.Updated, 2L), (updated.Outcome, updated.Version));
        Assert.Equal(DataCatalogueWriteOutcome.IdentityConflict, movedSource.Outcome);
        Assert.Equal(DataCatalogueWriteOutcome.IdentityConflict, changedKind.Outcome);
        Assert.Equal((DataCatalogueWriteOutcome.Created, 1L), (otherTenant.Outcome, otherTenant.Version));

        var readBack = Assert.Single(await store.GetAssetsAsync(tenantA, [assetId, Guid.NewGuid()]));
        Assert.Equal("Orders revised", readBack.Name);
        Assert.Equal(updated.ContentSha256, DataCatalogueContent.ComputeSha256(readBack));
        Assert.Equal(["Id", "Total"], readBack.Fields.Select(field => field.Name));
        Assert.Equal(upstreamId, Assert.Single(readBack.Lineage).SourceAssetId);
        Assert.Equal("Tenant B orders", Assert.Single(await store.GetAssetsAsync(tenantB, [assetId])).Name);

        foreach (var name in new[] { "Customers", "Invoices", "Products" })
        {
            await store.UpsertAssetAsync(Context(tenantA, executionId), Asset(tenantA, source, Guid.NewGuid(), name, null), null);
        }

        var first = await store.ListAssetsAsync(tenantA, source, after: null, pageSize: 3);
        var second = await store.ListAssetsAsync(tenantA, source, first.NextAfter, pageSize: 3);
        Assert.Equal(3, first.Items.Count);
        Assert.NotNull(first.NextAfter);
        Assert.Single(second.Items);
        Assert.Null(second.NextAfter);
        Assert.Equal(4, first.Items.Concat(second.Items).Select(item => item.AssetId).Distinct().Count());
        Assert.Single((await store.ListAssetsAsync(tenantB, source, null, 10)).Items);

        var auditStore = new SqlServerAuditEventStore(connectionString);
        var writes = await auditStore.GetExecutionEventsAsync(tenantA, executionId);
        Assert.All(writes, write =>
        {
            Assert.Equal("DataCatalogueWrite", write.Name);
            Assert.Equal(AuditEventKind.DataAccess, write.Kind);
            Assert.DoesNotContain(write.Attributes.Values, value => value.Contains("Orders", StringComparison.Ordinal));
        });
        Assert.Equal(
            ["Created", "Unchanged", "VersionConflict", "Updated", "IdentityConflict", "IdentityConflict", "Created", "Created", "Created"],
            writes.Select(write => write.Attributes["outcome"]));
        Assert.True((await new ExecutionReplayService(auditStore).ReplayAsync(tenantA, executionId)).IntegrityVerified);
        Assert.Empty(await auditStore.GetExecutionEventsAsync(tenantB, executionId));
    }

    [SqlServerFact]
    public async Task GovernedSqlServerDiscoveryCataloguesSchemaMetadataWithoutRowValues()
    {
        var connectionString = await MigrateAsync();
        var probeSchema = $"aegis_probe_{Guid.NewGuid():N}";
        var sentinel = $"row-value-{Guid.NewGuid():N}";
        await ExecuteAsync(connectionString, $"CREATE SCHEMA [{probeSchema}];");
        try
        {
            await ExecuteAsync(
                connectionString,
                $"""
                CREATE TABLE [{probeSchema}].[Orders] (Id int NOT NULL PRIMARY KEY, Reference nvarchar(64) NOT NULL);
                EXEC sys.sp_addextendedproperty
                    @name = N'MS_Description', @value = N'Customer orders',
                    @level0type = N'SCHEMA', @level0name = N'{probeSchema}',
                    @level1type = N'TABLE', @level1name = N'Orders';
                INSERT [{probeSchema}].[Orders] (Id, Reference) VALUES (1, N'{sentinel}');
                """);
            await ExecuteAsync(
                connectionString,
                $"CREATE VIEW [{probeSchema}].[OrderReferences] AS SELECT Id, Reference FROM [{probeSchema}].[Orders];");

            var tenantId = Guid.NewGuid();
            var source = new DataSourceReference(SqlServerMetadataConnector.DefaultConnectorId, "probe", DataSourceKind.SqlServer);
            var store = new SqlServerDataCatalogue(connectionString);
            var auditStore = new SqlServerAuditEventStore(connectionString);
            var discoverer = await DiscovererAsync(tenantId, source, store, auditStore);
            var observedAt = new DateTimeOffset(2026, 3, 1, 9, 30, 0, TimeSpan.Zero);
            var connector = new SqlServerMetadataConnector(
                SqlServerMetadataConnector.DefaultConnectorId,
                [new SqlServerMetadataSource(tenantId, "probe", "Probe:Database", [probeSchema])],
                reference => reference == "Probe:Database" ? connectionString : null,
                new FixedTimeProvider(observedAt));
            var service = new DataDiscoveryService([connector], discoverer.Catalogue, discoverer.Authoriser);
            var request = new DataDiscoveryRequest(new DataAccessScope(tenantId, SubjectId), [source]);

            var first = await service.DiscoverAsync(request);
            var second = await service.DiscoverAsync(request);

            Assert.Equal(DataDiscoveryStatus.Complete, Assert.Single(first.Sources).Status);
            Assert.Equal(2, first.Sources[0].AssetCount);
            Assert.True(second.IsComplete);
            var page = await store.ListAssetsAsync(tenantId, source, null, 10);
            Assert.All(page.Items, item => Assert.Equal(1L, item.Version));
            var assets = await store.GetAssetsAsync(tenantId, page.Items.Select(item => item.AssetId).ToArray());
            var table = Assert.Single(assets, asset => asset.Name == $"{probeSchema}.Orders");
            var view = Assert.Single(assets, asset => asset.Name == $"{probeSchema}.OrderReferences");
            Assert.Equal("Customer orders", table.Description);
            Assert.Equal(["int", "nvarchar(64)"], table.Fields.Select(field => field.DataType));
            Assert.All(assets, asset => Assert.Equal(DataClassification.Unknown, asset.Classification));
            var lineage = Assert.Single(view.Lineage);
            Assert.Equal((table.Id, DataLineageKind.DerivedFrom), (lineage.SourceAssetId, lineage.Kind));

            var stored = await ReadTenantCatalogueTextAsync(connectionString, tenantId);
            Assert.Contains($"{probeSchema}.Orders", stored, StringComparison.Ordinal);
            Assert.DoesNotContain(sentinel, stored, StringComparison.Ordinal);
            Assert.DoesNotContain(
                new SqlConnectionStringBuilder(connectionString).DataSource,
                stored,
                StringComparison.OrdinalIgnoreCase);
            var replay = await new ExecutionReplayService(auditStore).ReplayAsync(tenantId, discoverer.ExecutionId);
            Assert.True(replay.IntegrityVerified);
            Assert.DoesNotContain(
                replay.Events.SelectMany(auditEvent => auditEvent.Attributes.Values),
                value => value.Contains(sentinel, StringComparison.Ordinal));

            var contextProvider = await ContextProviderAsync(tenantId, view, store);
            var contextRequest = new DataContextRequest(new DataAccessScope(tenantId, SubjectId), [view.Id]);
            var withheld = await contextProvider.CreateContextAsync(contextRequest);
            Assert.Empty(withheld.Assets);
            Assert.Contains(withheld.Issues, issue => issue.Code == "AssetsOmitted");

            var classifiedConnector = new SqlServerMetadataConnector(
                SqlServerMetadataConnector.DefaultConnectorId,
                [new SqlServerMetadataSource(tenantId, "probe", "Probe:Database", [probeSchema],
                    defaultClassification: DataClassification.Internal)],
                reference => reference == "Probe:Database" ? connectionString : null,
                new FixedTimeProvider(observedAt));
            Assert.True((await new DataDiscoveryService([classifiedConnector], discoverer.Catalogue, discoverer.Authoriser)
                .DiscoverAsync(request)).IsComplete);
            var released = await contextProvider.CreateContextAsync(contextRequest);
            var contextAsset = Assert.Single(released.Assets);
            Assert.Equal(view.Id, contextAsset.Id);
            Assert.Equal(["Id", "Reference"], contextAsset.Fields.Select(field => field.Name));
            Assert.All((await store.ListAssetsAsync(tenantId, source, null, 10)).Items, item => Assert.Equal(2L, item.Version));
            Assert.Equal(
                ["Created", "Created", "Unchanged", "Unchanged", "Updated", "Updated"],
                (await auditStore.GetExecutionEventsAsync(tenantId, discoverer.ExecutionId))
                    .Where(auditEvent => auditEvent.Name == "DataCatalogueWrite")
                    .Select(auditEvent => auditEvent.Attributes["outcome"]));

            var (lifecycle, lifecycleExecution) = await DiscoveryManagerAsync(tenantId, [source], store, auditStore, connector);
            var seeded = Asset(tenantId, source, Guid.NewGuid(), "Previously catalogued", null);
            await store.UpsertAssetAsync(Context(tenantId, lifecycleExecution), seeded, null);
            var run = await ExecuteRunAsync(lifecycle, request.Scope, source);
            Assert.Equal((DataDiscoveryRunStatus.Partial, "AuthorityNotEstablished", 2, 0),
                (run.Status, run.ReasonCode, run.SeenAssets, run.StaledAssets));
            Assert.Empty((await lifecycle.ListStaleAsync(request.Scope, source)).Items);
            Assert.DoesNotContain(sentinel, await ReadTenantCatalogueTextAsync(connectionString, tenantId), StringComparison.Ordinal);
            Assert.DoesNotContain("Probe:Database", await ReadTenantCatalogueTextAsync(connectionString, tenantId), StringComparison.Ordinal);
            Assert.DoesNotContain((await auditStore.GetExecutionEventsAsync(tenantId, lifecycleExecution))
                .SelectMany(auditEvent => auditEvent.Attributes.Values),
                value => value.Contains(sentinel, StringComparison.Ordinal) || value.Contains("Probe:Database", StringComparison.Ordinal));
        }
        finally
        {
            await ExecuteAsync(
                connectionString,
                $"""
                DROP VIEW IF EXISTS [{probeSchema}].[OrderReferences];
                DROP TABLE IF EXISTS [{probeSchema}].[Orders];
                DROP SCHEMA IF EXISTS [{probeSchema}];
                """);
        }
    }

    private static async Task<string> MigrateAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException($"{nameof(SqlServerDataCatalogueTests)} requires {ConnectionStringVariable}.");
        }

        await new SqlServerExecutionGraph(connectionString).MigrateAsync();
        return connectionString;
    }

    internal static DataCatalogueWriteContext Context(Guid tenantId, Guid executionId) =>
        new(tenantId, executionId, SubjectId, Guid.NewGuid());

    internal static DataAsset Asset(Guid tenantId, DataSourceReference source, Guid assetId, string name, Guid? upstreamId)
    {
        // Sub-second ticks and an offset prove the stored timestamp round-trips into the same digest.
        var provenance = new DataMetadataProvenance(
            source,
            DataMetadataMethod.NativeSchema,
            new DateTimeOffset(2026, 2, 1, 12, 0, 0, TimeSpan.FromHours(2)).AddTicks(1_234_567),
            0.9m);
        return new DataAsset(
            tenantId,
            assetId,
            source,
            name,
            DataClassification.Internal,
            DataDiscoveryStatus.Complete,
            provenance,
            [
                new DataField(tenantId, assetId, Guid.NewGuid(), "Id", "int", DataClassification.Internal, provenance),
                new DataField(tenantId, assetId, Guid.NewGuid(), "Total", "decimal(18,2)", DataClassification.Confidential,
                    provenance, description: "Order total\r\nincluding tax")
            ],
            upstreamId is { } upstream
                ? [new DataLineage(tenantId, upstream, null, assetId, null, DataLineageKind.DerivedFrom, provenance)]
                : null,
            owner: "sales-team");
    }

    private static async Task<(GovernedDataCatalogue Catalogue, GovernanceDataAuthorisation Authoriser, Guid ExecutionId)>
        DiscovererAsync(Guid tenantId, DataSourceReference source, SqlServerDataCatalogue store, IAuditEventStore auditStore)
    {
        var permission = new GovernancePermission(GovernanceActions.DiscoverData, GovernanceResourceKind.DataSource);
        var (scope, scopes, authorisation) = await GovernAsync(
            tenantId,
            [permission],
            [new GovernanceResourceBoundary(GovernanceResourceKind.DataSource, DataCatalogueContent.SourceResourceId(source))]);
        var authoriser = new GovernanceDataAuthorisation(scopes, authorisation, auditStore);
        return (new GovernedDataCatalogue(store, scopes, authoriser), authoriser, scope.ExecutionId);
    }

    private static async Task<MetadataDataContextProvider> ContextProviderAsync(
        Guid tenantId,
        IDataAsset asset,
        SqlServerDataCatalogue store)
    {
        var (_, scopes, authorisation) = await GovernAsync(
            tenantId,
            [
                new GovernancePermission(GovernanceActions.GenerateDataContext, GovernanceResourceKind.DataAsset),
                new GovernancePermission(GovernanceActions.ReadDataField, GovernanceResourceKind.DataField)
            ],
            asset.Fields
                .Select(field => new GovernanceResourceBoundary(GovernanceResourceKind.DataField, $"{asset.Id:D}/{field.Id:D}"))
                .Append(new GovernanceResourceBoundary(GovernanceResourceKind.DataAsset, asset.Id.ToString("D"))));
        var authoriser = new GovernanceDataAuthorisation(scopes, authorisation, new InMemoryAuditEventStore());
        return new MetadataDataContextProvider(new GovernedDataCatalogue(store, scopes, authoriser), authoriser);
    }

    private static async Task<(ExecutionScope Scope, FixedScopeAccessor Scopes, AuthorisationService Authorisation)> GovernAsync(
        Guid tenantId,
        IReadOnlyList<GovernancePermission> permissions,
        IEnumerable<GovernanceResourceBoundary> boundaries,
        DataClassification maximumClassification = DataClassification.Internal)
    {
        var identity = new ExecutionIdentity(tenantId, SubjectId, GovernanceActorKind.Human, SubjectId);
        var grant = new ExecutionScopeGrant(
            identity,
            permissions: permissions,
            resourceBoundaries: boundaries,
            maximumDataClassification: maximumClassification);
        var scope = await new ScopeManager(new FixedIdentityAccessor(identity), new FixedGrantResolver(grant))
            .ResolveAsync(tenantId, SubjectId);
        var rules = permissions.Select((permission, index) => new GovernancePolicyRule(
            $"rule-{index}",
            permission,
            PolicyEffect.Allow,
            "Allowed",
            maximumDataClassification: maximumClassification));
        var authorisation = new AuthorisationService(
            new StaticPolicyEngine([], [], [new GovernancePolicy("catalogue", rules)]),
            new ExecutionGraphAuthorisationAuditSink(new InMemoryExecutionGraph(), new InMemoryAuditEventStore()));
        return (scope, new FixedScopeAccessor(scope), authorisation);
    }

    private static async Task<string> ReadTenantCatalogueTextAsync(string connectionString, Guid tenantId)
    {
        var text = new StringBuilder();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        foreach (var table in new[] { "DataCatalogueSources", "DataCatalogueAssets", "DataCatalogueFields", "DataCatalogueLineage", "DataDiscoveryRuns" })
        {
            await using var command = new SqlCommand($"SELECT * FROM dbo.{table} WHERE TenantId = @TenantId;", connection);
            command.Parameters.AddWithValue("@TenantId", tenantId);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
                {
                    text.Append(reader.GetValue(ordinal)).Append('|');
                }

                text.AppendLine();
            }
        }

        return text.ToString();
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FixedScopeAccessor(ExecutionScope scope) : ICurrentExecutionScopeAccessor
    {
        public ValueTask<ExecutionScope?> GetCurrentScopeAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ExecutionScope?>(scope);
    }

    private sealed class FixedIdentityAccessor(ExecutionIdentity identity) : ITrustedExecutionIdentityAccessor
    {
        public ValueTask<ExecutionIdentity?> GetCurrentIdentityAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ExecutionIdentity?>(identity);
    }

    private sealed class FixedGrantResolver(ExecutionScopeGrant grant) : IExecutionScopeGrantResolver
    {
        public ValueTask<ExecutionScopeGrant?> ResolveAsync(
            ExecutionIdentity identity,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ExecutionScopeGrant?>(grant.Identity == identity ? grant : null);
    }
}
