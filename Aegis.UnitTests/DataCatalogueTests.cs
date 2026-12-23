using Aegis.Audit;
using Aegis.DataContext;
using Aegis.DataDiscovery;
using Aegis.ExecutionGraph;
using Aegis.Governance;

namespace Aegis.UnitTests;

public sealed class DataCatalogueTests
{
    private const string SubjectId = "user-a";

    [Fact]
    public async Task GovernedCatalogueBindsTrustedAttributionAndRequiresAnAuditedSourceDecision()
    {
        var tenantId = Guid.NewGuid();
        var allowed = new DataSourceReference("sqlserver", "sales", DataSourceKind.SqlServer);
        var denied = new DataSourceReference("sqlserver", "payroll", DataSourceKind.SqlServer);
        var (catalogue, store, scope, dataAudit) = await GovernedCatalogueAsync(tenantId, allowed);
        var accessScope = new DataAccessScope(tenantId, SubjectId);

        var written = await catalogue.UpsertAsync(accessScope, Asset(tenantId, allowed), expectedVersion: null);

        Assert.Equal(DataCatalogueWriteOutcome.Created, written.Outcome);
        var context = Assert.Single(store.Contexts);
        Assert.Equal(tenantId, context.TenantId);
        Assert.Equal(scope.ExecutionId, context.ExecutionId);
        Assert.Equal(scope.ActorId, context.ActorId);
        Assert.NotEqual(Guid.Empty, context.OperationId);

        var deniedWrite = await Assert.ThrowsAsync<DataCatalogueAccessDeniedException>(async () =>
            await catalogue.UpsertAsync(accessScope, Asset(tenantId, denied)));
        Assert.Equal("AuthorisationDenied", deniedWrite.ReasonCode);
        var deniedList = await Assert.ThrowsAsync<DataCatalogueAccessDeniedException>(async () =>
            await catalogue.ListSourceAssetsAsync(accessScope, denied));
        Assert.Equal("AuthorisationDenied", deniedList.ReasonCode);
        var impersonation = await Assert.ThrowsAsync<DataCatalogueAccessDeniedException>(async () =>
            await catalogue.UpsertAsync(new DataAccessScope(tenantId, "user-b"), Asset(tenantId, allowed)));
        Assert.Equal("TrustedScopeRequired", impersonation.ReasonCode);
        Assert.Single(store.Contexts);

        var decisions = await dataAudit.GetExecutionEventsAsync(tenantId, scope.ExecutionId);
        Assert.All(decisions, decision => Assert.Equal(AuditEventKind.DataAccess, decision.Kind));
        Assert.Contains(decisions, decision => decision.Attributes["allowed"] == "True");
        Assert.Equal(2, decisions.Count(decision => decision.Attributes["allowed"] == "False"));
    }

    [Fact]
    public async Task DiscoveryWritePathRejectsAnIdentifierOwnedByAnotherSource()
    {
        var tenantId = Guid.NewGuid();
        var source = new DataSourceReference("sqlserver", "sales", DataSourceKind.SqlServer);
        var (catalogue, store, _, _) = await GovernedCatalogueAsync(tenantId, source);
        store.NextOutcome = DataCatalogueWriteOutcome.IdentityConflict;

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await catalogue.UpsertAsync(new DataAccessScope(tenantId, SubjectId), Asset(tenantId, source)));
    }

    [Theory]
    [InlineData("Server=db;Password=secret")]
    [InlineData("https://db.example.test/sales")]
    [InlineData("user@db")]
    [InlineData("../sales")]
    [InlineData(".sales")]
    public void CatalogueRejectsSourceIdentifiersThatAreNotPlainAliases(string sourceId)
    {
        Assert.Throws<ArgumentException>(() => DataCatalogueContent.ValidateSource(
            new DataSourceReference("sqlserver", sourceId, DataSourceKind.SqlServer)));
        Assert.Throws<ArgumentException>(() => DataCatalogueContent.ValidateSource(
            new DataSourceReference(sourceId, "sales", DataSourceKind.SqlServer)));
    }

    [Fact]
    public void CatalogueRejectsUnboundedOrImpreciseMetadata()
    {
        var tenantId = Guid.NewGuid();
        var source = new DataSourceReference("sqlserver", "sales", DataSourceKind.SqlServer);

        Assert.Throws<ArgumentException>(() => DataCatalogueContent.ValidateForStorage(
            Asset(tenantId, source, name: "orders\u0007")));
        Assert.Throws<ArgumentException>(() => DataCatalogueContent.ValidateForStorage(
            Asset(tenantId, source, name: new string('n', DataCatalogueLimits.MaximumNameLength + 1))));
        Assert.Throws<ArgumentException>(() => DataCatalogueContent.ValidateForStorage(
            Asset(tenantId, source, confidence: 0.12345m)));
        Assert.Throws<ArgumentException>(() => DataCatalogueContent.ValidateForStorage(
            Asset(tenantId, source, fieldCount: DataCatalogueLimits.MaximumFieldsPerAsset + 1)));
        DataCatalogueContent.ValidateForStorage(Asset(tenantId, source, description: "Line one\r\n\tLine two"));
    }

    [Fact]
    public void ContentDigestIsCanonicalAndSensitiveToMetadataChanges()
    {
        var tenantId = Guid.NewGuid();
        var assetId = Guid.NewGuid();
        var source = new DataSourceReference("sqlserver", "sales", DataSourceKind.SqlServer);
        var observedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(1));

        var first = DataCatalogueContent.ComputeSha256(Asset(tenantId, source, assetId, observedAt: observedAt));
        var same = DataCatalogueContent.ComputeSha256(
            Asset(tenantId, source, assetId, observedAt: observedAt.ToUniversalTime()));
        var changed = DataCatalogueContent.ComputeSha256(
            Asset(tenantId, source, assetId, observedAt: observedAt, description: "Changed"));

        Assert.True(DataCatalogueContent.IsSha256(first));
        Assert.Equal(first, same);
        Assert.NotEqual(first, changed);
    }

    [Fact]
    public async Task SqlServerConnectorFailsClosedWithoutExposingConnectionMaterial()
    {
        var tenantId = Guid.NewGuid();
        var registered = new DataSourceReference("sqlserver", "sales", DataSourceKind.SqlServer);
        var unresolved = new DataSourceReference("sqlserver", "finance", DataSourceKind.SqlServer);
        var malformed = new DataSourceReference("sqlserver", "legacy", DataSourceKind.SqlServer);
        const string secretMarker = "do-not-echo";
        var connector = new SqlServerMetadataConnector(
            SqlServerMetadataConnector.DefaultConnectorId,
            [
                new SqlServerMetadataSource(tenantId, "sales", "Sources:Sales"),
                new SqlServerMetadataSource(tenantId, "finance", "Sources:Finance"),
                new SqlServerMetadataSource(tenantId, "legacy", "Sources:Legacy")
            ],
            reference => reference switch
            {
                "Sources:Legacy" => $"Server;Password={secretMarker}",
                _ => null
            });

        var otherTenant = await connector.DiscoverAsync(new DataConnectorDiscoveryRequest(
            new DataAccessScope(Guid.NewGuid(), SubjectId),
            [registered]));
        var batch = await connector.DiscoverAsync(new DataConnectorDiscoveryRequest(
            new DataAccessScope(tenantId, SubjectId),
            [unresolved, malformed]));

        var isolated = Assert.Single(otherTenant.Results);
        Assert.Equal(DataDiscoveryStatus.Unsupported, isolated.Status);
        Assert.Equal("SourceNotRegistered", Assert.Single(isolated.Issues).Code);
        Assert.Equal(
            ["ConnectionReferenceUnresolved", "ConnectionReferenceInvalid"],
            batch.Results.Select(result => Assert.Single(result.Issues).Code));
        Assert.All(batch.Results, result =>
        {
            Assert.Equal(DataDiscoveryStatus.Failed, result.Status);
            Assert.Empty(result.Assets);
            Assert.DoesNotContain(secretMarker, result.ToString(), StringComparison.Ordinal);
        });
        Assert.Throws<ArgumentException>(() => new SqlServerMetadataSource(
            tenantId,
            "sales",
            "Server=db;User ID=sa;Password=secret"));
    }

    private static async ValueTask<(GovernedDataCatalogue Catalogue, RecordingDurableCatalogue Store, ExecutionScope Scope, InMemoryAuditEventStore DataAudit)>
        GovernedCatalogueAsync(Guid tenantId, DataSourceReference allowedSource)
    {
        var identity = new ExecutionIdentity(tenantId, SubjectId, GovernanceActorKind.Human, SubjectId);
        var permission = new GovernancePermission(GovernanceActions.DiscoverData, GovernanceResourceKind.DataSource);
        var grant = new ExecutionScopeGrant(
            identity,
            permissions: [permission],
            resourceBoundaries:
            [
                new GovernanceResourceBoundary(
                    GovernanceResourceKind.DataSource,
                    DataCatalogueContent.SourceResourceId(allowedSource))
            ]);
        var scope = await new ScopeManager(new FixedIdentityAccessor(identity), new FixedGrantResolver(grant))
            .ResolveAsync(tenantId, SubjectId);
        var scopes = new FixedExecutionScopeAccessor(scope);
        var dataAudit = new InMemoryAuditEventStore();
        var authoriser = new GovernanceDataAuthorisation(
            scopes,
            new AuthorisationService(
                new StaticPolicyEngine(
                    [],
                    [],
                    [new GovernancePolicy("discover", [new GovernancePolicyRule("discover", permission, PolicyEffect.Allow, "Allowed")])]),
                new ExecutionGraphAuthorisationAuditSink(new InMemoryExecutionGraph(), new InMemoryAuditEventStore())),
            dataAudit);
        var store = new RecordingDurableCatalogue();
        return (new GovernedDataCatalogue(store, scopes, authoriser), store, scope, dataAudit);
    }

    private static DataAsset Asset(
        Guid tenantId,
        DataSourceReference source,
        Guid? assetId = null,
        string name = "dbo.Orders",
        decimal confidence = 0.95m,
        int fieldCount = 2,
        DateTimeOffset? observedAt = null,
        string? description = null)
    {
        var id = assetId ?? Guid.NewGuid();
        var provenance = new DataMetadataProvenance(
            source,
            DataMetadataMethod.NativeSchema,
            observedAt ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            confidence);
        var fields = Enumerable.Range(0, fieldCount)
            .Select(index => (IDataField)new DataField(
                tenantId,
                id,
                new Guid(index + 1, 0, 0, new byte[8]),
                $"Column{index}",
                "int",
                DataClassification.Internal,
                provenance));
        return new DataAsset(
            tenantId,
            id,
            source,
            name,
            DataClassification.Internal,
            DataDiscoveryStatus.Complete,
            provenance,
            fields,
            description: description);
    }

    private sealed class RecordingDurableCatalogue : IDurableDataCatalogue
    {
        public List<DataCatalogueWriteContext> Contexts { get; } = [];

        public DataCatalogueWriteOutcome NextOutcome { get; set; } = DataCatalogueWriteOutcome.Created;

        public ValueTask<DataCatalogueWriteResult> UpsertAssetAsync(
            DataCatalogueWriteContext context,
            IDataAsset asset,
            long? expectedVersion,
            CancellationToken cancellationToken = default)
        {
            Contexts.Add(context);
            return ValueTask.FromResult(new DataCatalogueWriteResult(
                asset.Id,
                NextOutcome,
                1,
                DataCatalogueContent.ComputeSha256(asset)));
        }

        public ValueTask<IReadOnlyList<IDataAsset>> GetAssetsAsync(
            Guid tenantId,
            IReadOnlyCollection<Guid> assetIds,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<IDataAsset>>([]);

        public ValueTask<DataCataloguePage> ListAssetsAsync(
            Guid tenantId,
            DataSourceReference source,
            Guid? after,
            int pageSize,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new DataCataloguePage([], null));
    }

    private sealed class FixedGrantResolver(ExecutionScopeGrant grant) : IExecutionScopeGrantResolver
    {
        public ValueTask<ExecutionScopeGrant?> ResolveAsync(
            ExecutionIdentity identity,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ExecutionScopeGrant?>(grant.Identity == identity ? grant : null);
    }

    private sealed class FixedIdentityAccessor(ExecutionIdentity identity) : ITrustedExecutionIdentityAccessor
    {
        public ValueTask<ExecutionIdentity?> GetCurrentIdentityAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ExecutionIdentity?>(identity);
    }

    private sealed class FixedExecutionScopeAccessor(ExecutionScope scope) : ICurrentExecutionScopeAccessor
    {
        public ValueTask<ExecutionScope?> GetCurrentScopeAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ExecutionScope?>(scope);
    }
}
