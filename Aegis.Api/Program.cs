using Aegis.Audit;
using Aegis.Agents;
using Aegis.Api;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Aegis.Mcp;
using Aegis.Observability;
using Aegis.Orleans;
using Aegis.Orchestration;
using Aegis.Persistence;
using Aegis.Providers;
using Aegis.Providers.WindowsMl;
using Aegis.Tools;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Orleans.Configuration;
using Orleans.Hosting;
using Orleans.Storage;

var builder = WebApplication.CreateBuilder(args);
DeploymentHosting.AddOptionalKeyVault(builder.Configuration);
var siloEndpoints = DeploymentHosting.ResolveSiloEndpoints(builder.Configuration, Environment.GetEnvironmentVariable);
builder.Services.AddAegisAgentFramework();
builder.Services.AddAegisProviderFramework();
builder.Services.AddAegisMcp();
builder.Services.AddAegisRemoteMcp(builder.Configuration);
var connectionString = builder.Configuration.GetConnectionString("ExecutionGraph");
var goalSubmissionEnabled = builder.Configuration.GetValue<bool>("Aegis:GoalSubmission:Enabled");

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

builder.AddOperationalMonitoring(connectionString);

var authority = builder.Configuration["Aegis:Authentication:Authority"];
var audience = builder.Configuration["Aegis:Authentication:Audience"];
var oidcConfigured = !string.IsNullOrWhiteSpace(authority) && !string.IsNullOrWhiteSpace(audience);
builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.MapInboundClaims = false;
        if (!oidcConfigured)
        {
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    if (context.Request.Headers.Authorization.Count > 0)
                    {
                        context.Fail("OIDC authority and audience are not configured.");
                    }

                    return Task.CompletedTask;
                }
            };
            return;
        }

        options.Authority = authority;
        options.Audience = audience;
        options.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateIssuerSigningKey = true,
            NameClaimType = "sub"
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<ExecutionIdentityAccessor>();
builder.Services.AddSingleton<ITrustedExecutionIdentityAccessor>(services =>
    services.GetRequiredService<ExecutionIdentityAccessor>());
builder.Services.AddSingleton<ConfiguredExecutionGrants>();
builder.Services.AddSingleton<IExecutionScopeGrantResolver>(services =>
    services.GetRequiredService<ConfiguredExecutionGrants>());
builder.Services.AddSingleton<IPolicyEngine>(services =>
    services.GetRequiredService<ConfiguredExecutionGrants>());
builder.Services.AddSingleton<IScopeManager, ScopeManager>();
builder.Services.AddSingleton<ProviderAgentDelegation>();
builder.Services.AddSingleton<ExecutionScopeContext>();
builder.Services.AddSingleton<ExecutionScopeTicketService>();
builder.Services.AddSingleton<ICurrentExecutionScopeAccessor, RequestCurrentExecutionScopeAccessor>();
builder.Services.AddSingleton<IGoalResponseProtector, GoalResponseProtector>();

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
    builder.Services.AddSingleton<IGoalWorkStore>(_ => new SqlServerGoalWorkStore(connectionString));
    builder.Services.AddSingleton<IProviderExecutionLedger>(_ => new SqlServerProviderExecutionLedger(connectionString));
    builder.Services.AddSingleton(_ => new SqlServerProviderOperations(connectionString));
    builder.Services.AddSingleton<OperatorAuthorisation>();
    builder.Services.AddSingleton<IGraphOutboxStore>(_ => new SqlServerGraphOutboxStore(connectionString,
        builder.Configuration.GetValue("Aegis:GraphOutbox:MaximumAttempts", 5),
        builder.Configuration.GetValue("Aegis:GraphOutbox:RetryCapSeconds", 3600),
        builder.Configuration.GetValue("Aegis:GraphOutbox:RetryDelaySeconds", 30)));
    builder.Services.AddSingleton(_ => new SqlServerGraphOutboxOperations(connectionString));
    builder.Services.AddSingleton<GoalSubmissionService>();
    builder.Services.AddSingleton<GoalResponseService>();
}

builder.Services.AddAegisDataCatalogue(builder.Configuration, connectionString);

if (builder.Configuration.GetValue<bool>("Aegis:GraphOutbox:Enabled"))
{
    if (string.IsNullOrWhiteSpace(connectionString))
    {
        throw new InvalidOperationException(
            "Set ConnectionStrings:ExecutionGraph before enabling graph outbox delivery.");
    }

    if (!builder.Services.Any(descriptor => descriptor.ServiceType == typeof(IGraphOutboxSink)))
    {
        throw new InvalidOperationException(
            "Register an IGraphOutboxSink implementation before enabling graph outbox delivery.");
    }

    builder.Services.AddTransient<GraphOutboxPublisher>();
    builder.Services.AddHostedService<GraphOutboxBackgroundService>();
}

var modelProviderSection = builder.Configuration.GetSection("Aegis:ModelProvider");
var modelRosterConfigured = builder.Configuration.GetSection(ModelRoster.ConfigurationSectionPath).Exists();
if (modelRosterConfigured && modelProviderSection.Exists())
{
    throw new InvalidOperationException(
        "Configure either Aegis:ModelRoster or the legacy Aegis:ModelProvider section, not both. " +
        "To migrate, move the legacy provider into the roster as a provider entry with a CredentialReference.");
}

if (modelRosterConfigured)
{
    builder.Services.AddAegisModelRoster(builder.Configuration, provider => _ =>
        WindowsMlProvider.FromConfiguration(provider, builder.Configuration));
    builder.Services.AddAegisLocalDeviceChecks();
}
else if (modelProviderSection.Exists())
{
    builder.Services.Configure<OpenAiCompatibleProviderOptions>(modelProviderSection);
    builder.Services.AddHttpClient<OpenAiCompatibleProvider>()
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    builder.Services.AddSingleton<IExecutionProvider>(services =>
        services.GetRequiredService<OpenAiCompatibleProvider>());
}

var goalWorkerEnabled = builder.Configuration.GetValue<bool>("Aegis:GoalWorker:Enabled");
if (goalWorkerEnabled)
{
    throw new InvalidOperationException(
        "Goal dispatch remains disabled until its SQL Server recovery and end-to-end execution path are verified.");
}

if (goalSubmissionEnabled)
{
    if (string.IsNullOrWhiteSpace(connectionString))
    {
        throw new InvalidOperationException(
            "Set ConnectionStrings:ExecutionGraph before enabling goal submission.");
    }

    if (string.IsNullOrWhiteSpace(builder.Configuration["Aegis:GoalResponses:KeyId"]))
    {
        throw new InvalidOperationException(
            "Configure Aegis:GoalResponses:KeyId before enabling goal submission and response retrieval.");
    }
}

if (!string.IsNullOrWhiteSpace(connectionString))
{
    builder.Services.AddHostedService(services => new KeyRuntimeFence(connectionString, builder.Configuration));
    // Provider-neutral conversation history is enabled only with Orleans storage and its own encryption key.
    var conversationHistoryEnabled = builder.Configuration
        .GetSection(ConversationHistoryProtector.ConfigurationSectionPath)
        .Exists();
    if (conversationHistoryEnabled)
    {
        // Validate keys at startup rather than on first use.
        var conversationHistoryProtector = new ConversationHistoryProtector(builder.Configuration);
        builder.Services.AddSingleton<IConversationHistoryProtector>(conversationHistoryProtector);
        builder.Services.AddSingleton<IConversationHistoryStore, GrainConversationHistoryStore>();
    }

    builder.Host.UseOrleans(siloBuilder =>
    {
        siloBuilder.ConfigureServices(services =>
            services.AddSingleton<IAgentSessionStateProtector>(_ =>
                new AgentSessionStateProtector(builder.Configuration)));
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
        DeploymentHosting.ConfigureSiloEndpoints(siloBuilder, siloEndpoints);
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

if (builder.Configuration["key-maintenance"] is { } maintenance)
{
    if (string.IsNullOrWhiteSpace(connectionString) ||
        !builder.Configuration.GetValue<bool>("Aegis:KeyMaintenance:Enabled"))
    {
        Console.Error.WriteLine("Key maintenance requires explicit enablement and the SQL connection.");
        Environment.ExitCode = 1;
        return;
    }

    try
    {
        var options = app.Configuration.GetSection("Aegis:KeyMaintenance");
        var export = app.Configuration.GetValue<bool>("Aegis:Telemetry:ConsoleExporterEnabled");
        using var traces = export ? Sdk.CreateTracerProviderBuilder()
            .AddSource(AegisTelemetry.InstrumentationName).AddConsoleExporter().Build() : null;
        using var metrics = export ? Sdk.CreateMeterProviderBuilder()
            .AddMeter(AegisTelemetry.InstrumentationName).AddConsoleExporter().Build() : null;
        var result = await new SqlServerKeyMaintenance(connectionString, app.Configuration,
                app.Services.GetRequiredService<IGrainStorageSerializer>())
            .RunAsync(maintenance, options["Store"] ?? "", options["KeyId"],
                options.GetValue<long>("After"), options.GetValue("BatchSize", 8));
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(result));
    }
    catch (Exception exception)
    {
        // A serializer exception can contain stored content. Never print it or its inner exceptions.
        Console.Error.WriteLine($"Key maintenance refused or failed ({exception.GetType().Name}). " +
            "Check the offline lock, key usage, configuration, SQL permissions and stored state.");
        Environment.ExitCode = 1;
    }
    finally
    {
        await app.DisposeAsync();
    }
    return;
}

app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/", () => "Hello World!");
app.MapOperationalMonitoring();
if (!string.IsNullOrWhiteSpace(connectionString) &&
    app.Configuration.GetValue<bool>("Aegis:ProviderOperations:Enabled"))
{
    app.MapProviderOperations();
}
if (app.Configuration.GetValue<bool>("Aegis:GraphOutbox:OperatorEnabled"))
{
    if (string.IsNullOrWhiteSpace(connectionString))
    {
        throw new InvalidOperationException("Set ConnectionStrings:ExecutionGraph before enabling graph outbox operators.");
    }
    app.MapGraphOutboxOperators();
}
if (goalSubmissionEnabled)
{
    _ = app.Services.GetRequiredService<IGoalResponseProtector>();
    _ = app.Services.GetRequiredService<ExecutionScopeTicketService>();
    app.MapGoalSubmission();
}
await app.RunAsync();

public partial class Program
{
}
