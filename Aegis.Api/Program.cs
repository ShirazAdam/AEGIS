using Aegis.Audit;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Aegis.Mcp;
using Aegis.Observability;
using Aegis.Orleans;
using Aegis.Persistence;
using Aegis.Providers;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orleans.Configuration;
using Orleans.Hosting;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAegisAgentFramework();
builder.Services.AddAegisProviderFramework();
builder.Services.AddAegisMcp();
var connectionString = builder.Configuration.GetConnectionString("ExecutionGraph");

if (args.Contains("--migrate-execution-graph", StringComparer.OrdinalIgnoreCase))
{
    if (string.IsNullOrWhiteSpace(connectionString))
    {
        throw new InvalidOperationException(
            "Set ConnectionStrings:ExecutionGraph before running the graph migration command.");
    }

    await new SqlServerExecutionGraphMigrator(connectionString).MigrateAsync();
    return;
}

builder.Services.AddSingleton<IExecutionGraph>(_ =>
    new SqlServerExecutionGraph(connectionString
        ?? throw new InvalidOperationException("Set ConnectionStrings:ExecutionGraph to enable graph storage.")));
builder.Services.AddSingleton<IAuditEventStore>(_ =>
    new InstrumentedAuditEventStore(new SqlServerAuditEventStore(connectionString
        ?? throw new InvalidOperationException("Set ConnectionStrings:ExecutionGraph to enable audit storage."))));
builder.Services.AddSingleton<IExecutionReplayService>(services =>
    new ExecutionReplayService(services.GetRequiredService<IAuditEventStore>()));
builder.Services.AddSingleton<IAuthorisationAuditSink>(services =>
    new ExecutionGraphAuthorisationAuditSink(
        services.GetRequiredService<IExecutionGraph>(),
        services.GetRequiredService<IAuditEventStore>()));
builder.Services.TryAddSingleton<ICurrentExecutionScopeAccessor, MissingExecutionScopeAccessor>();
builder.Services.TryAddSingleton<IPolicyEngine>(_ =>
    new StaticPolicyEngine(
        Array.Empty<CapabilityDefinition>(),
        Array.Empty<GovernanceRole>(),
        Array.Empty<GovernancePolicy>()));
builder.Services.TryAddSingleton<IAuthorisationService>(services =>
    new AuthorisationService(
        services.GetRequiredService<IPolicyEngine>(),
        services.GetRequiredService<IAuthorisationAuditSink>()));
builder.Services.TryAddSingleton<IGovernedOperationExecutor>(services =>
    new GovernedOperationExecutor(
        services.GetRequiredService<IAuthorisationService>(),
        services.GetRequiredService<IAuditEventStore>()));
builder.Services.TryAddSingleton<IRuntimeOperationAuthorizer, GovernedRuntimeOperationAuthorizer>();

if (!string.IsNullOrWhiteSpace(connectionString))
{
    builder.Host.UseOrleans(siloBuilder =>
    {
        siloBuilder.Configure<ClusterOptions>(options =>
        {
            options.ClusterId = builder.Configuration["Orleans:ClusterId"] ?? "aegis-local";
            options.ServiceId = builder.Configuration["Orleans:ServiceId"] ?? "Aegis";
        });
        siloBuilder.UseAdoNetClustering(options =>
        {
            options.Invariant = "Microsoft.Data.SqlClient";
            options.ConnectionString = connectionString;
        });
        siloBuilder.AddAdoNetGrainStorage("AegisRuntime", options =>
        {
            options.Invariant = "Microsoft.Data.SqlClient";
            options.ConnectionString = connectionString;
        });
        siloBuilder.UseAdoNetReminderService(options =>
        {
            options.Invariant = "Microsoft.Data.SqlClient";
            options.ConnectionString = connectionString;
        });
    });
}

var app = builder.Build();

app.MapGet("/", () => "Hello World!");

app.Run();
