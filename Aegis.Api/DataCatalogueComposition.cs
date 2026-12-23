using Aegis.Audit;
using Aegis.DataContext;
using Aegis.DataDiscovery;
using Aegis.Governance;
using Aegis.Persistence;

namespace Aegis.Api;

/// <summary>
/// Opt-in composition of the durable Data Context catalogue. Nothing is registered unless
/// <c>Aegis:DataCatalogue:Enabled</c> is true; connectors are registered only for sources an operator
/// configures, and their connection strings are resolved from referenced configuration keys. No HTTP
/// routes are mapped: catalogue access stays behind governed discovery and context generation.
/// </summary>
public static class DataCatalogueComposition
{
    public const string EnabledKey = "Aegis:DataCatalogue:Enabled";
    public const string SqlServerSourcesPath = "Aegis:DataConnectors:SqlServer:Sources";

    public static IServiceCollection AddAegisDataCatalogue(
        this IServiceCollection services,
        IConfiguration configuration,
        string? connectionString)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var sourcesSection = configuration.GetSection(SqlServerSourcesPath);
        if (!configuration.GetValue<bool>(EnabledKey))
        {
            if (sourcesSection.Exists())
            {
                throw new InvalidOperationException(
                    $"Set {EnabledKey}=true before configuring {SqlServerSourcesPath}.");
            }

            return services;
        }

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "Set ConnectionStrings:ExecutionGraph and apply migration 016 before enabling the durable data catalogue.");
        }

        var sources = ReadSqlServerSources(configuration, sourcesSection);
        services.AddSingleton(_ => new SqlServerDataCatalogue(connectionString));
        services.AddSingleton<IDurableDataCatalogue>(provider => provider.GetRequiredService<SqlServerDataCatalogue>());
        services.AddSingleton(provider => new GovernanceDataAuthorisation(
            provider.GetRequiredService<ICurrentExecutionScopeAccessor>(),
            provider.GetRequiredService<IAuthorisationService>(),
            provider.GetRequiredService<IAuditEventStore>()));
        services.AddSingleton<IExecutionScopedDataAccessAuthoriser>(provider =>
            provider.GetRequiredService<GovernanceDataAuthorisation>());
        services.AddSingleton<IDataAccessAuthoriser>(provider =>
            provider.GetRequiredService<GovernanceDataAuthorisation>());
        services.AddSingleton(provider => new GovernedDataCatalogue(
            provider.GetRequiredService<IDurableDataCatalogue>(),
            provider.GetRequiredService<ICurrentExecutionScopeAccessor>(),
            provider.GetRequiredService<IExecutionScopedDataAccessAuthoriser>()));
        services.AddSingleton<IDataCatalogue>(provider => provider.GetRequiredService<GovernedDataCatalogue>());
        services.AddSingleton<IDataDiscoveryService>(provider => new DataDiscoveryService(
            provider.GetServices<IDataConnector>(),
            provider.GetRequiredService<IDataCatalogue>(),
            provider.GetRequiredService<IDataAccessAuthoriser>()));
        services.AddSingleton<IGovernedDataDiscovery>(provider => new GovernedDataDiscovery(
            provider.GetServices<IDataConnector>(),
            provider.GetRequiredService<SqlServerDataCatalogue>(),
            provider.GetRequiredService<ICurrentExecutionScopeAccessor>(),
            provider.GetRequiredService<IExecutionScopedDataAccessAuthoriser>(),
            provider.GetRequiredService<IAuthorisationService>()));
        services.AddSingleton<IDataContextProvider>(provider => new MetadataDataContextProvider(
            provider.GetRequiredService<IDataCatalogue>(),
            provider.GetRequiredService<GovernanceDataAuthorisation>()));
        if (sources.Count > 0)
        {
            var connectorId = configuration["Aegis:DataConnectors:SqlServer:ConnectorId"]
                ?? SqlServerMetadataConnector.DefaultConnectorId;
            services.AddSingleton<IDataConnector>(new SqlServerMetadataConnector(
                connectorId,
                sources,
                reference => configuration[reference]));
        }

        return services;
    }

    private static List<SqlServerMetadataSource> ReadSqlServerSources(
        IConfiguration configuration,
        IConfigurationSection sourcesSection)
    {
        var sources = new List<SqlServerMetadataSource>();
        foreach (var section in sourcesSection.GetChildren())
        {
            if (section.GetSection("ConnectionString").Exists())
            {
                throw new InvalidOperationException(
                    "Inline SQL Server source connection strings are not accepted; set ConnectionStringReference to a configuration or secret-store key.");
            }

            if (!Guid.TryParse(section["TenantId"], out var tenantId))
            {
                throw new InvalidOperationException("Each SQL Server metadata source requires a tenant GUID.");
            }

            var reference = section["ConnectionStringReference"] ?? string.Empty;
            var source = new SqlServerMetadataSource(
                tenantId,
                section["SourceId"] ?? string.Empty,
                reference,
                section.GetSection("Schemas").GetChildren().Select(schema => schema.Value ?? string.Empty),
                section.GetValue("MaximumAssets", SqlServerMetadataSource.DefaultMaximumAssets),
                ParseClassification(section["DefaultClassification"]));
            if (string.IsNullOrWhiteSpace(configuration[reference]))
            {
                throw new InvalidOperationException(
                    $"SQL Server metadata source '{source.SourceId}' references a connection string key that does not resolve.");
            }

            sources.Add(source);
        }

        return sources;
    }

    private static DataClassification ParseClassification(string? value) =>
        value is null
            ? DataClassification.Unknown
            : Enum.TryParse<DataClassification>(value, ignoreCase: false, out var parsed) &&
              StringComparer.Ordinal.Equals(parsed.ToString(), value)
                ? parsed
                : throw new InvalidOperationException("DefaultClassification must be a data classification name.");
}
