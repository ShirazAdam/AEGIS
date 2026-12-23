using Aegis.Api;
using Aegis.Audit;
using Aegis.DataContext;
using Aegis.DataDiscovery;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aegis.IntegrationTests;

public sealed class DataCatalogueCompositionTests
{
    // Never opened: composition only parses it, and the tests fail or stop before any connection.
    private const string UnusedConnectionString = "Server=tcp:127.0.0.1,1;Database=AegisUnused;Integrated Security=true";
    private const string SourcePrefix = DataCatalogueComposition.SqlServerSourcesPath + ":0:";
    private const string SecretMarker = "marker-7f3c";

    [Fact]
    public void CatalogueAndConnectorsAreNotRegisteredUnlessEnabled()
    {
        var services = new ServiceCollection();

        services.AddAegisDataCatalogue(Configuration([]), UnusedConnectionString);

        Assert.DoesNotContain(services, descriptor =>
            descriptor.ServiceType == typeof(IDurableDataCatalogue) ||
            descriptor.ServiceType == typeof(IDataCatalogue) ||
            descriptor.ServiceType == typeof(IGovernedDataDiscovery) ||
            descriptor.ServiceType == typeof(IDataContextProvider) ||
            descriptor.ServiceType == typeof(IDataConnector));
    }

    [Fact]
    public async Task EnabledCatalogueComposesGovernedServicesForReferencedSources()
    {
        var services = GovernanceServices();
        services.AddAegisDataCatalogue(Configuration(ValidSettings()), UnusedConnectionString);
        await using var provider = services.BuildServiceProvider();

        var catalogue = provider.GetRequiredService<IDataCatalogue>();
        Assert.IsType<GovernedDataCatalogue>(catalogue);
        Assert.IsType<MetadataDataContextProvider>(provider.GetRequiredService<IDataContextProvider>());
        Assert.IsType<DataDiscoveryService>(provider.GetRequiredService<IDataDiscoveryService>());
        Assert.IsType<GovernedDataDiscovery>(provider.GetRequiredService<IGovernedDataDiscovery>());
        var connector = Assert.IsType<SqlServerMetadataConnector>(Assert.Single(provider.GetServices<IDataConnector>()));
        Assert.Equal(SqlServerMetadataConnector.DefaultConnectorId, connector.ConnectorId);
        var source = new DataSourceReference(SqlServerMetadataConnector.DefaultConnectorId, "sales", DataSourceKind.SqlServer);
        var denied = await Assert.ThrowsAsync<DataCatalogueAccessDeniedException>(async () =>
            await ((GovernedDataCatalogue)catalogue).ListSourceAssetsAsync(new DataAccessScope(Guid.NewGuid(), "user-a"), source));
        Assert.Equal("TrustedScopeRequired", denied.ReasonCode);
    }

    public static TheoryData<string, string?, string> InvalidConfigurations() => new()
    {
        { "enabled-without-sql", null, "ConnectionStrings:ExecutionGraph" },
        { "inline-connection-string", UnusedConnectionString, "Inline SQL Server source connection strings" },
        { "unresolved-reference", UnusedConnectionString, "does not resolve" },
        { "connection-string-as-reference", UnusedConnectionString, "connection string reference" },
        { "numeric-classification", UnusedConnectionString, "DefaultClassification" },
        { "missing-tenant", UnusedConnectionString, "tenant GUID" }
    };

    [Theory]
    [MemberData(nameof(InvalidConfigurations))]
    public void InvalidCatalogueConfigurationFailsAtStartup(string scenario, string? connectionString, string expected)
    {
        var settings = ValidSettings();
        switch (scenario)
        {
            case "inline-connection-string":
                settings[SourcePrefix + "ConnectionString"] = "Server=db;Password=" + SecretMarker;
                break;
            case "unresolved-reference":
                settings.Remove("SourceSecrets:Sales");
                break;
            case "connection-string-as-reference":
                settings[SourcePrefix + "ConnectionStringReference"] = "Server=db;Password=" + SecretMarker;
                break;
            case "numeric-classification":
                settings[SourcePrefix + "DefaultClassification"] = "1";
                break;
            case "missing-tenant":
                settings.Remove(SourcePrefix + "TenantId");
                break;
        }

        var exception = Assert.ThrowsAny<Exception>(() =>
            new ServiceCollection().AddAegisDataCatalogue(Configuration(settings), connectionString));

        Assert.Contains(expected, Flatten(exception), StringComparison.Ordinal);
        Assert.DoesNotContain(SecretMarker, Flatten(exception), StringComparison.Ordinal);
    }

    [Fact]
    public void ApiHostRejectsConnectorSourcesWhenTheCatalogueIsDisabled()
    {
        var settings = ValidSettings();
        settings.Remove(DataCatalogueComposition.EnabledKey);
        using var host = new CatalogueHost(settings);

        var exception = Assert.ThrowsAny<Exception>(() => host.Services);

        Assert.Contains(DataCatalogueComposition.EnabledKey, Flatten(exception), StringComparison.Ordinal);
    }

    private static Dictionary<string, string?> ValidSettings() => new()
    {
        [DataCatalogueComposition.EnabledKey] = "true",
        [SourcePrefix + "TenantId"] = Guid.NewGuid().ToString("D"),
        [SourcePrefix + "SourceId"] = "sales",
        [SourcePrefix + "ConnectionStringReference"] = "SourceSecrets:Sales",
        [SourcePrefix + "Schemas:0"] = "dbo",
        [SourcePrefix + "MaximumAssets"] = "50",
        [SourcePrefix + "DefaultClassification"] = "Internal",
        ["SourceSecrets:Sales"] = UnusedConnectionString
    };

    private static IConfiguration Configuration(Dictionary<string, string?> settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

    private static ServiceCollection GovernanceServices()
    {
        var services = new ServiceCollection();
        var audit = new InMemoryAuditEventStore();
        services.AddSingleton<IAuditEventStore>(audit);
        services.AddSingleton<ICurrentExecutionScopeAccessor>(new NoScopeAccessor());
        services.AddSingleton<IAuthorisationService>(new AuthorisationService(
            new StaticPolicyEngine([], [], []),
            new ExecutionGraphAuthorisationAuditSink(new InMemoryExecutionGraph(), audit)));
        return services;
    }

    private static string Flatten(Exception exception) =>
        exception.InnerException is null ? exception.Message : exception.Message + " " + Flatten(exception.InnerException);

    private sealed class NoScopeAccessor : ICurrentExecutionScopeAccessor
    {
        public ValueTask<ExecutionScope?> GetCurrentScopeAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ExecutionScope?>(null);
    }

    private sealed class CatalogueHost(Dictionary<string, string?> settings) : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(settings));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(Environments.Production);
            builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
        }
    }
}
