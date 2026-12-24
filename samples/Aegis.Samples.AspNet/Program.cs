using System.Net;
using Aegis.Agents;
using Aegis.Audit;
using Aegis.DataContext;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Aegis.Providers;
using Aegis.Providers.WindowsMl;
using Aegis.Samples.AspNet;
using Aegis.Samples.Contracts;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddUserSecrets<SampleHost>(optional: true).AddEnvironmentVariables().AddCommandLine(args);
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 16_384;
    options.Listen(IPAddress.Loopback, builder.Configuration.GetValue("Sample:Port", 5180));
});

var offline = !builder.Configuration.GetSection("Aegis:ModelRoster").Exists();
if (offline)
{
    builder.Configuration.AddInMemoryCollection(SampleHost.OfflineRoster);
}

var roster = builder.Services.AddAegisModelRoster(builder.Configuration, provider => _ =>
    WindowsMlProvider.FromConfiguration(provider, builder.Configuration,
        builder.Configuration[$"Sample:WindowsMl:{provider.Id}:ModelDirectory"]));
builder.Services.AddAegisLocalDeviceChecks();
if (offline)
{
    builder.Services.AddHttpClient(ModelRosterServiceCollectionExtensions.HttpClientName("echo"))
        .ConfigurePrimaryHttpMessageHandler(() => new EchoChatHandler());
}

var principal = new SamplePrincipal(roster);
builder.Services.AddSingleton(principal);
builder.Services.AddSingleton<ITrustedExecutionIdentityAccessor>(principal);
builder.Services.AddSingleton<IExecutionScopeGrantResolver>(principal);
builder.Services.AddSingleton<ScopeManager>();
builder.Services.AddSingleton<ExecutionScopeContext>();
builder.Services.AddSingleton<ICurrentExecutionScopeAccessor>(services => services.GetRequiredService<ExecutionScopeContext>());
builder.Services.AddSingleton<IExecutionGraph, InMemoryExecutionGraph>();
builder.Services.AddSingleton<IAuditEventStore, InMemoryAuditEventStore>();
builder.Services.AddSingleton<IAuthorisationAuditSink, ExecutionGraphAuthorisationAuditSink>();
builder.Services.AddSingleton<IPolicyEngine>(principal.CreatePolicy());
builder.Services.AddSingleton<IAuthorisationService, AuthorisationService>();
builder.Services.AddSingleton<IGovernedOperationExecutor, GovernedOperationExecutor>();
builder.Services.AddSingleton<IConversationHistoryStore, SampleHistoryStore>();

var app = builder.Build();
app.Use(async (context, next) =>
{
    if (context.Request.Host.Host is not ("127.0.0.1" or "localhost") ||
        (context.Connection.RemoteIpAddress is { } remote && !IPAddress.IsLoopback(remote)))
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    context.Response.Headers.CacheControl = "no-store";
    await next(context);
});
app.MapGet("/models", () => roster.Roles.OrderBy(role => role.Name, StringComparer.Ordinal).Select(role =>
    new RoleRoutes(role.Name, role.Priority.Select(route =>
        new ModelRoute(route.ProviderId, route.ModelId, route.MaximumDataClassification.ToString())).ToArray())));

app.MapGet("/local-models", (LocalDeviceChecks checks) => DeviceMatrix(checks.Snapshot));
app.MapPost("/local-models/check", async (LocalDeviceChecks checks, CancellationToken token) =>
    DeviceMatrix(await checks.RefreshAsync(true, token)));

app.MapGet("/history", async (SamplePrincipal user, IConversationHistoryStore history, CancellationToken token) =>
{
    var snapshot = await history.LoadAsync(user.TenantId, user.ExecutionId, user.ConversationId, token);
    return snapshot.Turns.Select(turn => new HistoryTurn(turn.Role.ToString(), turn.Text, turn.ProviderId, turn.ModelId));
});

app.MapPost("/prompt", async Task<IResult> (PromptRequest request, SamplePrincipal user, ScopeManager manager,
    ExecutionScopeContext ambient, RoleRoutedModelExecutor executor, CancellationToken token) =>
{
    if (string.IsNullOrEmpty(request.Role) || !roster.TryGetRole(request.Role, out _) ||
        string.IsNullOrWhiteSpace(request.Prompt) || request.Prompt.Length > 2_000 ||
        !Enum.TryParse<DataClassification>(request.Classification, out var classification) ||
        classification is DataClassification.Unknown || classification.ToString() != request.Classification)
    {
        return Results.BadRequest("Choose a configured role and classification and enter a prompt of up to 2,000 characters.");
    }

    LocalComputeDevice? preferredDevice = null;
    if (request.PreferredDevice is { } requested)
    {
        if (!Enum.TryParse<LocalComputeDevice>(requested, out var parsed) || parsed.ToString() != requested)
        {
            return Results.BadRequest("Choose CPU, GPU, NPU or the configured order.");
        }

        preferredDevice = parsed;
    }

    using var scope = ambient.Enter(await manager.ResolveForExecutionAsync(user.TenantId, SamplePrincipal.Subject, user.ExecutionId, token));
    try
    {
        var result = await executor.ExecuteAsync(new ModelRoleRoutingRequest(request.Role, classification),
            SamplePrincipal.Agent, AegisAgentRole.Conversation, "Give a concise answer for this sample.",
            new AgentInvocationRequest(user.TenantId, user.ExecutionId, user.ConversationId, request.Prompt)
                { PreferredDevice = preferredDevice },
            token);
        if (result.Response.Outcome != ProviderExecutionOutcome.Completed)
        {
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "The model did not return a completed reply.");
        }

        return Results.Ok(new PromptReply(result.Response.Output!, result.Route.ProviderId, result.Route.ModelId!,
            result.History?.AppendOutcome is ConversationHistoryAppendOutcome.Appended or ConversationHistoryAppendOutcome.AlreadyRecorded,
            result.Response.LocalDevice?.Device.ToString(), result.Response.LocalDevice?.ExecutionProvider));
    }
    catch (ModelRouteUnavailableException)
    {
        return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "No eligible model for this role and conversation classification.");
    }
    catch (ProviderExecutionException)
    {
        return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Model execution failed or its outcome is uncertain.");
    }
});

app.Run();

LocalModelCapabilities[] DeviceMatrix(IReadOnlyList<LocalModelDeviceReport> reports) =>
    offline ? [] : reports
        .Select(report => new LocalModelCapabilities(report.ProviderId, report.ModelId,
            report.Devices.Select(device => new DeviceCapability(device.Device.ToString(), device.Status.ToString(),
                device.ExecutionProvider, device.LatencyMilliseconds, device.Reason)).ToArray())).ToArray();
