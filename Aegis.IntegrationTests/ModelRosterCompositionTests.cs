using System.Net;
using System.Net.Sockets;
using System.Text;
using Aegis.Agents;
using Aegis.Audit;
using Aegis.DataContext;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Aegis.Orleans;
using Aegis.Providers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aegis.IntegrationTests;

public sealed class ModelRosterCompositionTests
{
    private const string AgentId = "roster-agent";
    private static readonly string[] Routes = ["laptop/llama-local", "foundry/gpt-cloud"];

    [Fact]
    public async Task ApiRegistersRosterProvidersAndFallsBackOnlyAfterUndeliveredFailure()
    {
        var tenantId = Guid.NewGuid();
        var laptop = new TransportHandler(new HttpRequestException(
            HttpRequestError.ConnectionError, "refused", new SocketException((int)SocketError.ConnectionRefused)));
        var foundry = new TransportHandler();
        var audit = new InMemoryAuditEventStore();
        var history = new CapturingHistory();
        await using var host = new RosterHost(RosterSettings(), services =>
        {
            services.AddHttpClient(ModelRosterServiceCollectionExtensions.HttpClientName("laptop"))
                .ConfigurePrimaryHttpMessageHandler(() => laptop);
            services.AddHttpClient(ModelRosterServiceCollectionExtensions.HttpClientName("foundry"))
                .ConfigurePrimaryHttpMessageHandler(() => foundry);
            services.AddSingleton<IAuditEventStore>(audit);
            services.AddSingleton<IConversationHistoryStore>(history);
            services.AddSingleton<IExecutionGraph>(new InMemoryExecutionGraph());
            services.AddSingleton<IPolicyEngine>(new StaticPolicyEngine([], [],
            [
                new GovernancePolicy("roster-composition", Routes
                    .Select(route => new GovernancePermission(GovernanceActions.SelectModel, GovernanceResourceKind.Model, route))
                    .Append(new GovernancePermission(GovernanceActions.InvokeAgent, GovernanceResourceKind.Agent, AgentId))
                    .Select((permission, index) => new GovernancePolicyRule($"allow-{index}", permission, PolicyEffect.Allow, "Allowed"))
                    .ToArray())
            ]));
            services.AddSingleton<ICurrentExecutionScopeAccessor>(new FixedScopeAccessor(CreateScope(tenantId)));
        });

        var registry = host.Services.GetRequiredService<ProviderRegistry>();
        Assert.Equal(["foundry", "laptop"], registry.Discover().Select(capabilities => capabilities.ProviderId));
        var scope = (await host.Services.GetRequiredService<ICurrentExecutionScopeAccessor>().GetCurrentScopeAsync())!;
        var invocation = new AgentInvocationRequest(scope.TenantId, scope.ExecutionId, Guid.NewGuid(), "Plan the work");

        var result = await host.Services.GetRequiredService<RoleRoutedModelExecutor>().ExecuteAsync(
            new ModelRoleRoutingRequest("planning", DataClassification.Internal),
            AgentId, AegisAgentRole.Planner, "Instructions", invocation);

        Assert.Equal("composed answer", result.Response.Output);
        Assert.Equal(invocation.OperationId, Assert.Single(history.Exchanges).OperationId);
        Assert.Equal("foundry", result.Route.ProviderId);
        Assert.Equal(1, laptop.Calls);
        Assert.Null(laptop.ApiKey);
        Assert.Equal(1, foundry.Calls);
        Assert.Equal("composition-fixture-credential", foundry.ApiKey);
        Assert.Equal("?api-version=2024-10-21", foundry.Query);
        var events = await audit.GetExecutionEventsAsync(scope.TenantId, scope.ExecutionId);
        Assert.Single(events, auditEvent => auditEvent.Name == "ModelRoleRoutingSelection");
        Assert.Equal("FallbackToNextRoute", Assert.Single(events, auditEvent => auditEvent.Name == "ModelRouteFallback")
            .Attributes["decision"]);
    }

    [Fact]
    public void ApiRejectsCombiningRosterWithLegacyModelProvider()
    {
        var settings = RosterSettings();
        settings["Aegis:ModelProvider:Endpoint"] = "https://legacy.example.test/chat";
        settings["Aegis:ModelProvider:ApiKey"] = "legacy-fixture-only";
        settings["Aegis:ModelProvider:ModelIds:0"] = "legacy-model";
        using var host = new RosterHost(settings, _ => { });

        var exception = Assert.ThrowsAny<Exception>(() => host.Services);
        Assert.Contains("Aegis:ModelRoster", Flatten(exception));
    }

    [Fact]
    public void ApiKeepsLegacySingleProviderRegistrationWithoutRoster()
    {
        using var host = new RosterHost(new Dictionary<string, string?>
        {
            ["Aegis:ModelProvider:ProviderId"] = "legacy",
            ["Aegis:ModelProvider:Endpoint"] = "https://legacy.example.test/chat",
            ["Aegis:ModelProvider:ApiKey"] = "legacy-fixture-only",
            ["Aegis:ModelProvider:ModelIds:0"] = "legacy-model"
        }, _ => { });

        Assert.Equal(["legacy"], host.Services.GetRequiredService<ProviderRegistry>().Discover()
            .Select(capabilities => capabilities.ProviderId));
        Assert.Null(host.Services.GetService<ModelRoster>());
        Assert.Null(host.Services.GetService<RoleModelRouter>());
    }

    private static string Flatten(Exception exception) =>
        exception.InnerException is null ? exception.Message : exception.Message + " " + Flatten(exception.InnerException);

    private static Dictionary<string, string?> RosterSettings() => new()
    {
        ["Aegis:ModelRoster:Roles:0:Name"] = "planning",
        ["Aegis:ModelRoster:Roles:0:Priority:0"] = Routes[0],
        ["Aegis:ModelRoster:Roles:0:Priority:1"] = Routes[1],
        ["Aegis:ModelRoster:Providers:0:Id"] = "laptop",
        ["Aegis:ModelRoster:Providers:0:Kind"] = "Local",
        ["Aegis:ModelRoster:Providers:0:Endpoint"] = "http://127.0.0.1:11434/v1/chat/completions",
        ["Aegis:ModelRoster:Providers:0:AuthMode"] = "None",
        ["Aegis:ModelRoster:Providers:0:Models:0:Id"] = "llama-local",
        ["Aegis:ModelRoster:Providers:0:Models:0:Roles:0"] = "planning",
        ["Aegis:ModelRoster:Providers:0:Models:0:MaximumDataClassification"] = "Confidential",
        ["Aegis:ModelRoster:Providers:1:Id"] = "foundry",
        ["Aegis:ModelRoster:Providers:1:Kind"] = "Foundry",
        ["Aegis:ModelRoster:Providers:1:Endpoint"] = "https://foundry.example.test/openai/deployments/gpt-cloud/chat/completions",
        ["Aegis:ModelRoster:Providers:1:AuthMode"] = "ApiKeyHeader",
        ["Aegis:ModelRoster:Providers:1:CredentialReference"] = "Aegis:ModelSecrets:Foundry",
        ["Aegis:ModelRoster:Providers:1:ApiVersion"] = "2024-10-21",
        ["Aegis:ModelRoster:Providers:1:Models:0:Id"] = "gpt-cloud",
        ["Aegis:ModelRoster:Providers:1:Models:0:Roles:0"] = "planning",
        ["Aegis:ModelRoster:Providers:1:Models:0:MaximumDataClassification"] = "Internal",
        ["Aegis:ModelSecrets:Foundry"] = "composition-fixture-credential"
    };

    private static ExecutionScope CreateScope(Guid tenantId)
    {
        var identity = new ExecutionIdentity(tenantId, "roster-subject", GovernanceActorKind.Human, "roster-composition");
        var permissions = Routes
            .Select(route => new GovernancePermission(GovernanceActions.SelectModel, GovernanceResourceKind.Model, route))
            .Append(new GovernancePermission(GovernanceActions.InvokeAgent, GovernanceResourceKind.Agent, AgentId));
        var boundaries = Routes
            .Select(route => new GovernanceResourceBoundary(GovernanceResourceKind.Model, route))
            .Append(new GovernanceResourceBoundary(GovernanceResourceKind.Agent, AgentId));
        var grant = new ExecutionScopeGrant(
            identity, permissions: permissions, resourceBoundaries: boundaries, maximumAgentDelegationDepth: 1,
            maximumDataClassification: DataClassification.Internal);
        return new ScopeManager(new FixedIdentityAccessor(identity), new FixedGrantResolver(grant))
            .ResolveAsync(tenantId, identity.SubjectId).AsTask().GetAwaiter().GetResult();
    }

    private sealed class RosterHost(Dictionary<string, string?> settings, Action<IServiceCollection> configure)
        : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(settings));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // Development enables build-time service validation, which requires an Orleans silo (SQL) for unrelated services.
            builder.UseEnvironment(Environments.Production);
            builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
            builder.ConfigureServices(configure);
        }
    }

    private sealed class CapturingHistory : IConversationHistoryStore
    {
        public List<ConversationExchange> Exchanges { get; } = [];

        public Task<ConversationHistoryTurn[]> ReadAsync(Guid tenantId, Guid conversationId, Guid executionId) =>
            Task.FromResult(Exchanges.SelectMany(exchange => new[]
            {
                new ConversationHistoryTurn(exchange.OperationId, exchange.ProviderId, exchange.ModelId,
                    exchange.Classification, ConversationTurnRole.User, exchange.UserText, exchange.RequestedAt),
                new ConversationHistoryTurn(exchange.OperationId, exchange.ProviderId, exchange.ModelId,
                    exchange.Classification, ConversationTurnRole.Assistant, exchange.AssistantText, exchange.CompletedAt)
            }).ToArray());

        public Task AppendAsync(
            Guid tenantId, Guid conversationId, Guid executionId, int expectedVersion, ConversationExchange exchange)
        {
            Assert.Equal(Exchanges.Count * 2, expectedVersion);
            Exchanges.Add(exchange);
            return Task.CompletedTask;
        }
    }

    private sealed class TransportHandler(Exception? failure = null) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => _calls;
        public string? ApiKey { get; private set; }
        public string? Query { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            ApiKey = request.Headers.TryGetValues("api-key", out var values) ? values.Single() : null;
            Query = request.RequestUri?.Query;
            return failure is not null
                ? Task.FromException<HttpResponseMessage>(failure)
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"choices":[{"message":{"content":"composed answer"}}]}""", Encoding.UTF8, "application/json")
                });
        }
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
        public ValueTask<ExecutionScopeGrant?> ResolveAsync(ExecutionIdentity identity, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ExecutionScopeGrant?>(identity == grant.Identity ? grant : null);
    }
}
