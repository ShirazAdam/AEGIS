using System.Net;
using System.Net.Sockets;
using System.Text;
using Aegis.Agents;
using Aegis.Audit;
using Aegis.DataContext;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Aegis.Models;
using Aegis.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Aegis.UnitTests;

public sealed class ModelRosterTests
{
    private const string AgentId = "roster-agent";
    private const string Laptop = "laptop/llama-local";
    private const string FoundryLarge = "foundry/gpt-cloud";
    private const string FoundryMini = "foundry/gpt-mini";
    private const string SecretInput = "private request text";

    [Fact]
    public void ValidRosterKeepsOperatorPriorityAndFailsClosedOnMissingClassification()
    {
        var roster = ModelRoster.Create(RosterOptions());

        Assert.True(roster.TryGetRole("planning", out var planning));
        Assert.Equal([Laptop, FoundryLarge, FoundryMini], planning!.Priority.Select(model => model.RouteId));
        Assert.True(roster.TryGetRole("code", out var code));
        Assert.Equal([FoundryLarge, Laptop], code!.Priority.Select(model => model.RouteId));
        Assert.Equal(DataClassification.Public, roster.Models.Single(model => model.RouteId == FoundryMini).MaximumDataClassification);
        var foundry = roster.Providers.Single(provider => provider.Id == "foundry");
        Assert.Equal("Aegis:Secrets:Foundry", foundry.CredentialReference);
        Assert.Null(roster.Models.Single(model => model.RouteId == Laptop).Capability.Cost);
    }

    public static TheoryData<string> InvalidRosters() =>
    [
        "duplicate-provider", "duplicate-model", "unknown-role", "invalid-role-name", "duplicate-role",
        "invalid-classification", "unknown-classification", "numeric-classification", "unprioritised-model",
        "priority-without-role", "unknown-priority-route", "local-remote-endpoint", "foundry-http",
        "foundry-unauthenticated", "compatible-http", "compatible-unauthenticated",
        "missing-credential-reference", "secret-like-credential-reference",
        "endpoint-query", "partial-cost", "no-roles",
        "entra-credential-reference", "entra-non-foundry", "entra-non-azure-host", "entra-unknown-path",
        "entra-unsupported-scope", "entra-invalid-client-id", "token-scope-without-entra"
    ];

    [Theory]
    [MemberData(nameof(InvalidRosters))]
    public void InvalidRostersAreRejected(string variant)
    {
        var options = RosterOptions();
        var laptop = options.Providers[0];
        var foundry = options.Providers[1];
        switch (variant)
        {
            case "duplicate-provider": foundry.Id = "laptop"; break;
            case "duplicate-model": foundry.Models[1].Id = "gpt-cloud"; break;
            case "unknown-role": laptop.Models[0].Roles.Add("translation"); break;
            case "invalid-role-name": options.Roles[0].Name = "Planning"; break;
            case "duplicate-role": options.Roles.Add(new ModelRosterRoleOptions { Name = "code", Priority = [Laptop] }); break;
            case "invalid-classification": laptop.Models[0].MaximumDataClassification = "TopSecret"; break;
            case "unknown-classification": laptop.Models[0].MaximumDataClassification = "Unknown"; break;
            case "numeric-classification": laptop.Models[0].MaximumDataClassification = "2"; break;
            case "unprioritised-model": options.Roles[1].Priority.Remove(Laptop); break;
            case "priority-without-role": options.Roles[1].Priority.Add(FoundryMini); break;
            case "unknown-priority-route": options.Roles[0].Priority.Add("foundry/absent"); break;
            case "local-remote-endpoint": laptop.Endpoint = "http://192.0.2.10:11434/v1/chat/completions"; break;
            case "foundry-http": foundry.Endpoint = "http://127.0.0.1/openai/v1/chat/completions"; break;
            case "foundry-unauthenticated": foundry.AuthMode = "None"; foundry.CredentialReference = null; break;
            case "compatible-http": foundry.Kind = "OpenAiCompatible"; foundry.Endpoint = "http://localhost/v1/chat/completions"; break;
            case "compatible-unauthenticated": foundry.Kind = "OpenAiCompatible"; foundry.AuthMode = "None"; foundry.CredentialReference = null; break;
            case "missing-credential-reference": foundry.CredentialReference = null; break;
            case "secret-like-credential-reference": foundry.CredentialReference = "sk live/abc=="; break;
            case "endpoint-query": foundry.Endpoint += "?api-key=abc"; break;
            case "partial-cost": foundry.Models[0].Cost = new ModelRosterCostOptions { Amount = 1 }; break;
            case "no-roles": foundry.Models[1].Roles.Clear(); options.Roles[0].Priority.Remove(FoundryMini); break;
            case "entra-credential-reference": UseEntra(foundry); foundry.CredentialReference = "Aegis:Secrets:Foundry"; break;
            case "entra-non-foundry": UseEntra(foundry); foundry.Kind = "OpenAiCompatible"; break;
            case "entra-non-azure-host": UseEntra(foundry); foundry.Endpoint = "https://models.example.test/openai/v1/chat/completions"; break;
            case "entra-unknown-path": UseEntra(foundry); foundry.Endpoint = "https://contoso.openai.azure.com/custom/chat"; break;
            case "entra-unsupported-scope": UseEntra(foundry); foundry.TokenScope = "https://management.azure.com/.default"; break;
            case "entra-invalid-client-id": UseEntra(foundry); foundry.ManagedIdentityClientId = "not-a-guid"; break;
            case "token-scope-without-entra": foundry.TokenScope = AzureAiTokenScopes.Foundry; break;
            default: throw new ArgumentOutOfRangeException(nameof(variant));
        }

        Assert.Throws<ModelRosterValidationException>(() => ModelRoster.Create(options));
    }

    private static void UseEntra(ModelRosterProviderOptions provider)
    {
        provider.AuthMode = "EntraId";
        provider.CredentialReference = null;
        provider.Endpoint = "https://contoso.services.ai.azure.com/openai/v1/chat/completions";
    }

    [Fact]
    public async Task EntraIdFoundryProviderUsesTheInjectedTokenCredentialWithoutACredentialReference()
    {
        const string clientId = "00000000-0000-0000-0000-0000000000a1";
        var values = RosterConfiguration();
        values.Remove("Aegis:ModelRoster:Providers:1:CredentialReference");
        values.Remove("Aegis:Secrets:Foundry");
        values["Aegis:ModelRoster:Providers:1:AuthMode"] = "EntraId";
        values["Aegis:ModelRoster:Providers:1:Endpoint"] =
            "https://contoso.openai.azure.com/openai/deployments/gpt-cloud/chat/completions";
        values["Aegis:ModelRoster:Providers:1:ApiVersion"] = "2024-10-21";
        values["Aegis:ModelRoster:Providers:1:ManagedIdentityClientId"] = clientId;
        var factory = new FakeCredentialFactory();
        var services = new ServiceCollection();
        services.AddSingleton<IAzureTokenCredentialFactory>(factory);
        var roster = services.AddAegisModelRoster(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        var handler = new RecordingHandler(HttpStatusCode.OK);
        services.AddHttpClient(ModelRosterServiceCollectionExtensions.HttpClientName("foundry"))
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        using var provider = services.BuildServiceProvider();
        var adapter = provider.GetServices<IExecutionProvider>().Single(item => item.ProviderId == "foundry");

        var response = await adapter.ExecuteAsync(new ProviderExecutionRequest(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "foundry", "gpt-cloud", AgentId,
            AegisAgentRole.Planner, "Use example data.", "Example question."));

        var entra = roster.Providers.Single(item => item.Id == "foundry");
        Assert.Equal((ModelProviderAuthMode.EntraId, null, AzureAiTokenScopes.CognitiveServices, clientId),
            (entra.AuthMode, entra.CredentialReference, entra.TokenScope, entra.ManagedIdentityClientId));
        Assert.Equal(ProviderExecutionOutcome.Completed, response.Outcome);
        Assert.Equal(("foundry", clientId), (factory.ProviderId, factory.ClientId));
        Assert.Equal(("Bearer", "fixture-entra-token"), (handler.Scheme, handler.Credential));
        Assert.Null(handler.ApiKey);
    }

    private sealed class FakeCredentialFactory : IAzureTokenCredentialFactory
    {
        public string? ProviderId { get; private set; }
        public string? ClientId { get; private set; }

        public Azure.Core.TokenCredential Create(string providerId, string? managedIdentityClientId)
        {
            (ProviderId, ClientId) = (providerId, managedIdentityClientId);
            return new StaticCredential();
        }

        private sealed class StaticCredential : Azure.Core.TokenCredential
        {
            public override Azure.Core.AccessToken GetToken(Azure.Core.TokenRequestContext context, CancellationToken token) =>
                new("fixture-entra-token", DateTimeOffset.UtcNow.AddHours(1));

            public override ValueTask<Azure.Core.AccessToken> GetTokenAsync(
                Azure.Core.TokenRequestContext context, CancellationToken token) =>
                ValueTask.FromResult(GetToken(context, token));
        }
    }

    [Theory]
    [InlineData("ApiKey")]
    [InlineData("secret")]
    [InlineData("Token")]
    public void InlineSecretsInRosterConfigurationAreRejected(string key)
    {
        var values = RosterConfiguration();
        values[$"Aegis:ModelRoster:Providers:1:{key}"] = "inline-value";

        var exception = Assert.Throws<ModelRosterValidationException>(() =>
            ModelRoster.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build()));
        Assert.DoesNotContain("inline-value", exception.Message);
    }

    [Fact]
    public void RosterConfigurationRegistersOneAdapterPerProviderAndRequiresResolvedCredentials()
    {
        var values = RosterConfiguration();
        var services = new ServiceCollection();
        services.AddAegisModelRoster(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        using var serviceProvider = services.BuildServiceProvider();

        var providers = serviceProvider.GetServices<IExecutionProvider>().ToArray();
        Assert.Equal(["foundry", "laptop"], providers.Select(provider => provider.ProviderId).Order(StringComparer.Ordinal));
        Assert.Equal(
            ["gpt-cloud", "gpt-mini"],
            providers.Single(provider => provider.ProviderId == "foundry").Capabilities.ModelIds.Order(StringComparer.Ordinal));
        Assert.Equal(3, serviceProvider.GetRequiredService<ModelCapabilityCatalogue>().Capabilities.Count);

        values.Remove("Aegis:Secrets:Foundry");
        var exception = Assert.Throws<ModelRosterValidationException>(() =>
            new ServiceCollection().AddAegisModelRoster(new ConfigurationBuilder().AddInMemoryCollection(values).Build()));
        Assert.Contains("Aegis:Secrets:Foundry", exception.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, ProviderExecutionOutcome.Completed)]
    [InlineData(HttpStatusCode.Unauthorized, ProviderExecutionOutcome.Rejected)]
    [InlineData(HttpStatusCode.InternalServerError, ProviderExecutionOutcome.Uncertain)]
    public async Task CompatibleHttpsProviderUsesReferencedCredentialsAndPreservesDeliverySemantics(
        HttpStatusCode status, ProviderExecutionOutcome expected)
    {
        const string endpoint = "https://models.example.test/v1/chat/completions";
        const string credential = "fixture-secret";
        var values = RosterConfiguration();
        values["Aegis:ModelRoster:Providers:1:Kind"] = "OpenAiCompatible";
        values["Aegis:ModelRoster:Providers:1:Endpoint"] = endpoint;
        values["Aegis:ModelRoster:Providers:1:AuthMode"] = "Bearer";
        values["Aegis:Secrets:Foundry"] = credential;
        var services = new ServiceCollection();
        services.AddAegisModelRoster(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        var handler = new RecordingHandler(status);
        services.AddHttpClient(ModelRosterServiceCollectionExtensions.HttpClientName("foundry"))
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        using var provider = services.BuildServiceProvider();
        var adapter = provider.GetServices<IExecutionProvider>().Single(item => item.ProviderId == "foundry");
        var response = await adapter.ExecuteAsync(new ProviderExecutionRequest(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "foundry", "gpt-cloud", AgentId,
            AegisAgentRole.Planner, "Use example data.", "Example question."));

        Assert.Equal(expected, response.Outcome);
        Assert.Equal((new Uri(endpoint), "Bearer", credential), (handler.Endpoint, handler.Scheme, handler.Credential));
        Assert.DoesNotContain(credential, handler.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RoleRoutingUsesOperatorPriorityRatherThanCapabilityRanking()
    {
        var fixture = await CreateFixture();

        var planning = await fixture.Router.SelectAsync(new ModelRoleRoutingRequest("planning", DataClassification.Public));
        var code = await fixture.Router.SelectAsync(new ModelRoleRoutingRequest("code", DataClassification.Public));

        Assert.Equal(ModelSelectionStatus.Selected, planning.Status);
        Assert.Equal(("laptop", "llama-local", 1), (planning.SelectedRoute!.ProviderId, planning.SelectedRoute.ModelId, planning.SelectedRoute.PriorityPosition));
        Assert.Equal([1, 2], planning.EligibleRoutes.Select(route => route.PriorityPosition));
        Assert.Equal(ModelRouteCandidateOutcome.CostCapExceeded, planning.Candidates[2].Outcome);
        Assert.Equal("foundry", code.SelectedRoute!.ProviderId);
    }

    [Fact]
    public async Task ClassificationCeilingsAreEnforcedAndUnknownIsTreatedAsRestricted()
    {
        var fixture = await CreateFixture();

        var confidential = await fixture.Router.SelectAsync(new ModelRoleRoutingRequest("planning", DataClassification.Confidential));
        var restricted = await fixture.Router.SelectAsync(new ModelRoleRoutingRequest("planning", DataClassification.Restricted));
        var unknown = await fixture.Router.SelectAsync(new ModelRoleRoutingRequest("planning", DataClassification.Unknown));

        Assert.Equal([Laptop], confidential.EligibleRoutes.Select(route => $"{route.ProviderId}/{route.ModelId}"));
        Assert.Equal(
            [ModelRouteCandidateOutcome.Eligible, ModelRouteCandidateOutcome.ClassificationExceeded, ModelRouteCandidateOutcome.ClassificationExceeded],
            confidential.Candidates.Select(candidate => candidate.Outcome));
        Assert.Equal(ModelSelectionStatus.NoEligibleRoute, restricted.Status);
        Assert.Equal(DataClassification.Restricted, unknown.DataClassification);
        Assert.Equal(ModelSelectionStatus.NoEligibleRoute, unknown.Status);
        Assert.All(unknown.Candidates, candidate => Assert.Equal(ModelRouteCandidateOutcome.ClassificationExceeded, candidate.Outcome));
    }

    [Fact]
    public async Task RoleRoutingSkipsUnauthorisedUnregisteredAndPolicyRejectedRoutesAndAuditsReasons()
    {
        var fixture = await CreateFixture(allowedRoutes: [Laptop], registerLaptop: false);
        var policy = new RoutingPolicy(
            "tools-required",
            Enum.GetValues<RoutingCriterion>(),
            requireToolSupport: true,
            costPreference: new ModelCostPreference("USD", "per-million-input-tokens"));

        var selection = await fixture.Router.SelectAsync(new ModelRoleRoutingRequest("planning", DataClassification.Public, policy));
        var unknownRole = await fixture.Router.SelectAsync(new ModelRoleRoutingRequest("translation", DataClassification.Public));

        Assert.Equal(
            [ModelRouteCandidateOutcome.ProviderNotRegistered, ModelRouteCandidateOutcome.Unauthorised, ModelRouteCandidateOutcome.CostCapExceeded],
            selection.Candidates.Select(candidate => candidate.Outcome));
        Assert.Equal("UnknownRole", unknownRole.ReasonCode);

        var events = (await fixture.Audit.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId))
            .Where(auditEvent => auditEvent.Name == "ModelRoleRoutingSelection")
            .ToArray();
        Assert.Equal(2, events.Length);
        var routing = events[0].Attributes;
        Assert.Equal("planning", routing["role"]);
        Assert.Equal("Public", routing["dataClassification"]);
        Assert.Equal("tools-required", routing["policyId"]);
        Assert.Equal("NoEligibleRoute", routing["outcome"]);
        Assert.Equal(
            "1:laptop/llama-local:ProviderNotRegistered;2:foundry/gpt-cloud:Unauthorised;3:foundry/gpt-mini:CostCapExceeded",
            routing["candidates"]);
        Assert.False(routing.ContainsKey("providerId"));
        Assert.Equal("UnknownRole", events[1].Attributes["reasonCode"]);
    }

    [Fact]
    public async Task PolicyConstraintsApplyToRoleRoutes()
    {
        var fixture = await CreateFixture();
        var policy = new RoutingPolicy(
            "tools-required",
            Enum.GetValues<RoutingCriterion>(),
            requireToolSupport: true,
            costPreference: new ModelCostPreference("USD", "per-million-input-tokens"));

        var selection = await fixture.Router.SelectAsync(new ModelRoleRoutingRequest("planning", DataClassification.Public, policy));

        Assert.Equal(ModelRouteCandidateOutcome.PolicyRejected, selection.Candidates[0].Outcome);
        Assert.Equal(FoundryLarge, $"{selection.SelectedRoute!.ProviderId}/{selection.SelectedRoute.ModelId}");
    }

    [Theory]
    [InlineData("refused", OpenAiCompatibleProvider.ProviderUnreachableErrorCode)]
    [InlineData("unauthorised", OpenAiCompatibleProvider.ProviderAuthenticationRejectedErrorCode)]
    public async Task DefinitelyUndeliveredFailureFallsBackToNextPriorityRoute(string failure, string errorCode)
    {
        var fixture = await CreateFixture(laptopHandler: FailingHandler(failure));
        var invocation = Invocation(fixture.Scope);

        var result = await fixture.Executor.ExecuteAsync(
            new ModelRoleRoutingRequest("planning", DataClassification.Internal),
            AgentId, AegisAgentRole.Planner, "Instructions", invocation);

        Assert.Equal(ProviderExecutionOutcome.Completed, result.Response.Outcome);
        Assert.Equal(("foundry", 2), (result.Route.ProviderId, result.Route.PriorityPosition));
        Assert.Equal(RoleRoutedModelExecutor.AttemptOperationId(invocation.OperationId, 1), result.AttemptOperationId);
        Assert.NotEqual(invocation.OperationId, result.AttemptOperationId);
        Assert.Equal(1, fixture.FoundryHandler.Calls);
        Assert.Equal("foundry-fixture-credential", fixture.FoundryHandler.ApiKey);

        var events = await fixture.Audit.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId);
        var fallback = Assert.Single(events, auditEvent => auditEvent.Name == "ModelRouteFallback");
        Assert.Equal(invocation.OperationId, fallback.OperationId);
        Assert.Equal("FallbackToNextRoute", fallback.Attributes["decision"]);
        Assert.Equal("NotDelivered", fallback.Attributes["failureClass"]);
        Assert.Equal(errorCode, fallback.Attributes["errorCode"]);
        Assert.Equal("1", fallback.Attributes["priorityPosition"]);
        Assert.Equal("2", fallback.Attributes["nextPriorityPosition"]);
        Assert.Equal(result.Selection.SelectionId.ToString("D"), fallback.Attributes["selectionId"]);
        Assert.All(events, auditEvent => Assert.DoesNotContain(
            auditEvent.Attributes.Values,
            value => value.Contains(SecretInput, StringComparison.Ordinal) ||
                     value.Contains("foundry-fixture-credential", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("server-error")]
    [InlineData("timeout")]
    [InlineData("reset")]
    [InlineData("response-ended")]
    public async Task UncertainFailureNeverFallsBack(string failure)
    {
        var fixture = await CreateFixture(laptopHandler: FailingHandler(failure));

        var exception = await Assert.ThrowsAsync<ProviderExecutionException>(() => fixture.Executor.ExecuteAsync(
            new ModelRoleRoutingRequest("planning", DataClassification.Internal),
            AgentId, AegisAgentRole.Planner, "Instructions", Invocation(fixture.Scope)).AsTask());

        Assert.Equal(ProviderExecutionOutcome.Uncertain, exception.Outcome);
        Assert.Equal(0, fixture.FoundryHandler.Calls);
        var fallback = Assert.Single(
            await fixture.Audit.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId),
            auditEvent => auditEvent.Name == "ModelRouteFallback");
        Assert.Equal("FallbackRefused", fallback.Attributes["decision"]);
        Assert.Equal("Uncertain", fallback.Attributes["failureClass"]);
        Assert.False(fallback.Attributes.ContainsKey("nextPriorityPosition"));
    }

    [Fact]
    public void OnlyExplicitlyClassifiedRejectionsCountAsNotDelivered()
    {
        var operation = Guid.NewGuid();
        Assert.Equal(ProviderFailureClass.NotDelivered, ProviderFailureClassifier.Classify(new ProviderExecutionException(
            operation, "laptop", ProviderExecutionOutcome.Rejected, OpenAiCompatibleProvider.ProviderUnreachableErrorCode, "x")));
        Assert.Equal(ProviderFailureClass.Uncertain, ProviderFailureClassifier.Classify(new ProviderExecutionException(
            operation, "laptop", ProviderExecutionOutcome.Rejected, "DuplicateOperation", "x")));
        Assert.Equal(ProviderFailureClass.Uncertain, ProviderFailureClassifier.Classify(new ProviderExecutionException(
            operation, "laptop", ProviderExecutionOutcome.Failed, OpenAiCompatibleProvider.ProviderUnreachableErrorCode, "x")));
        Assert.Equal(ProviderFailureClass.Uncertain, ProviderFailureClassifier.Classify(new HttpRequestException("x")));
        Assert.Equal(ProviderFailureClass.Uncertain, ProviderFailureClassifier.Classify(new AggregateException()));
    }

    [Fact]
    public async Task ExhaustedUndeliveredRoutesAreAuditedAndRethrown()
    {
        var fixture = await CreateFixture(laptopHandler: FailingHandler("refused"));

        var exception = await Assert.ThrowsAsync<ProviderExecutionException>(() => fixture.Executor.ExecuteAsync(
            new ModelRoleRoutingRequest("planning", DataClassification.Confidential),
            AgentId, AegisAgentRole.Planner, "Instructions", Invocation(fixture.Scope)).AsTask());

        Assert.Equal(ProviderExecutionOutcome.Rejected, exception.Outcome);
        Assert.Equal(0, fixture.FoundryHandler.Calls);
        var fallback = Assert.Single(
            await fixture.Audit.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId),
            auditEvent => auditEvent.Name == "ModelRouteFallback");
        Assert.Equal("NoFurtherRoute", fallback.Attributes["decision"]);
    }

    [Fact]
    public async Task ProjectedContextRaisesRequestClassificationToTheScopeCeiling()
    {
        var fixture = await CreateFixture(scopeCeiling: DataClassification.Confidential);
        var invocation = Invocation(fixture.Scope, withContext: true);

        var result = await fixture.Executor.ExecuteAsync(
            new ModelRoleRoutingRequest("code", DataClassification.Public),
            AgentId, AegisAgentRole.Domain, "Instructions", invocation);

        Assert.Equal(DataClassification.Confidential, result.Selection.DataClassification);
        Assert.Equal(ModelRouteCandidateOutcome.ClassificationExceeded, result.Selection.Candidates[0].Outcome);
        Assert.Equal(("laptop", 2), (result.Route.ProviderId, result.Route.PriorityPosition));
        Assert.Equal(0, fixture.FoundryHandler.Calls);
    }

    [Fact]
    public async Task NoEligibleRouteThrowsWithoutCallingAnyProvider()
    {
        var fixture = await CreateFixture();

        var exception = await Assert.ThrowsAsync<ModelRouteUnavailableException>(() => fixture.Executor.ExecuteAsync(
            new ModelRoleRoutingRequest("planning", DataClassification.Restricted),
            AgentId, AegisAgentRole.Planner, "Instructions", Invocation(fixture.Scope)).AsTask());

        Assert.Equal(ModelSelectionStatus.NoEligibleRoute, exception.Selection.Status);
        Assert.Equal(0, fixture.FoundryHandler.Calls);
    }

    private static ModelRosterOptions RosterOptions() => new()
    {
        Roles =
        [
            new ModelRosterRoleOptions { Name = "planning", Priority = [Laptop, FoundryLarge, FoundryMini] },
            new ModelRosterRoleOptions { Name = "code", Priority = [FoundryLarge, Laptop] }
        ],
        Providers =
        [
            new ModelRosterProviderOptions
            {
                Id = "laptop",
                Kind = "Local",
                Endpoint = "http://127.0.0.1:11434/v1/chat/completions",
                AuthMode = "None",
                Models =
                [
                    new ModelRosterModelOptions
                    {
                        Id = "llama-local",
                        Description = "Laptop model for sensitive work",
                        Roles = ["planning", "code"],
                        MaximumDataClassification = "Confidential",
                        ReasoningQuality = 40
                    }
                ]
            },
            new ModelRosterProviderOptions
            {
                Id = "foundry",
                Kind = "Foundry",
                Endpoint = "https://foundry.example.test/openai/v1/chat/completions",
                AuthMode = "ApiKeyHeader",
                CredentialReference = "Aegis:Secrets:Foundry",
                Models =
                [
                    new ModelRosterModelOptions
                    {
                        Id = "gpt-cloud",
                        Roles = ["planning", "code"],
                        MaximumDataClassification = "Internal",
                        ReasoningQuality = 95,
                        SupportsTools = true,
                        Cost = new ModelRosterCostOptions { Amount = 1m, Currency = "USD", Unit = "per-million-input-tokens" },
                        CostCap = new ModelRosterCostOptions { Amount = 2m, Currency = "USD", Unit = "per-million-input-tokens" }
                    },
                    new ModelRosterModelOptions
                    {
                        Id = "gpt-mini",
                        Roles = ["planning"],
                        CostCap = new ModelRosterCostOptions { Amount = 0.5m, Currency = "USD", Unit = "per-million-input-tokens" }
                    }
                ]
            }
        ]
    };

    private static Dictionary<string, string?> RosterConfiguration() => new()
    {
        ["Aegis:ModelRoster:Roles:0:Name"] = "planning",
        ["Aegis:ModelRoster:Roles:0:Priority:0"] = Laptop,
        ["Aegis:ModelRoster:Roles:0:Priority:1"] = FoundryLarge,
        ["Aegis:ModelRoster:Roles:0:Priority:2"] = FoundryMini,
        ["Aegis:ModelRoster:Providers:0:Id"] = "laptop",
        ["Aegis:ModelRoster:Providers:0:Kind"] = "Local",
        ["Aegis:ModelRoster:Providers:0:Endpoint"] = "http://127.0.0.1:11434/v1/chat/completions",
        ["Aegis:ModelRoster:Providers:0:AuthMode"] = "None",
        ["Aegis:ModelRoster:Providers:0:Models:0:Id"] = "llama-local",
        ["Aegis:ModelRoster:Providers:0:Models:0:Roles:0"] = "planning",
        ["Aegis:ModelRoster:Providers:0:Models:0:MaximumDataClassification"] = "Confidential",
        ["Aegis:ModelRoster:Providers:1:Id"] = "foundry",
        ["Aegis:ModelRoster:Providers:1:Kind"] = "Foundry",
        ["Aegis:ModelRoster:Providers:1:Endpoint"] = "https://foundry.example.test/openai/v1/chat/completions",
        ["Aegis:ModelRoster:Providers:1:AuthMode"] = "ApiKeyHeader",
        ["Aegis:ModelRoster:Providers:1:CredentialReference"] = "Aegis:Secrets:Foundry",
        ["Aegis:ModelRoster:Providers:1:Models:0:Id"] = "gpt-cloud",
        ["Aegis:ModelRoster:Providers:1:Models:0:Roles:0"] = "planning",
        ["Aegis:ModelRoster:Providers:1:Models:1:Id"] = "gpt-mini",
        ["Aegis:ModelRoster:Providers:1:Models:1:Roles:0"] = "planning",
        ["Aegis:Secrets:Foundry"] = "foundry-fixture-credential"
    };

    private static AgentInvocationRequest Invocation(ExecutionScope scope, bool withContext = false) =>
        new(
            scope.TenantId,
            scope.ExecutionId,
            Guid.NewGuid(),
            SecretInput,
            withContext ? new DataContextRequest(new DataAccessScope(scope.TenantId, scope.SubjectId), [Guid.NewGuid()]) : null);

    private static HttpMessageHandler FailingHandler(string failure) =>
        failure switch
        {
            "refused" => new ThrowingHandler(new HttpRequestException(
                HttpRequestError.ConnectionError, "refused", new SocketException((int)SocketError.ConnectionRefused))),
            "reset" => new ThrowingHandler(new HttpRequestException(
                HttpRequestError.ConnectionError, "reset", new SocketException((int)SocketError.ConnectionReset))),
            "response-ended" => new ThrowingHandler(new HttpRequestException(HttpRequestError.ResponseEnded, "ended")),
            "timeout" => new ThrowingHandler(new TaskCanceledException("timeout")),
            "unauthorised" => new RecordingHandler(HttpStatusCode.Unauthorized),
            "server-error" => new RecordingHandler(HttpStatusCode.InternalServerError),
            _ => throw new ArgumentOutOfRangeException(nameof(failure))
        };

    private static async Task<Fixture> CreateFixture(
        IEnumerable<string>? allowedRoutes = null,
        bool registerLaptop = true,
        HttpMessageHandler? laptopHandler = null,
        DataClassification scopeCeiling = DataClassification.Internal)
    {
        var roster = ModelRoster.Create(RosterOptions());
        var routes = (allowedRoutes ?? [Laptop, FoundryLarge, FoundryMini]).ToArray();
        var tenantId = Guid.NewGuid();
        var identity = new ExecutionIdentity(tenantId, "roster-subject", GovernanceActorKind.Human, "model-roster-test");
        var permissions = routes
            .Select(route => new GovernancePermission(GovernanceActions.SelectModel, GovernanceResourceKind.Model, route))
            .Append(new GovernancePermission(GovernanceActions.InvokeAgent, GovernanceResourceKind.Agent, AgentId))
            .ToArray();
        var boundaries = routes
            .Select(route => new GovernanceResourceBoundary(GovernanceResourceKind.Model, route))
            .Append(new GovernanceResourceBoundary(GovernanceResourceKind.Agent, AgentId))
            .ToArray();
        var grant = new ExecutionScopeGrant(
            identity, permissions: permissions, resourceBoundaries: boundaries, maximumDataClassification: scopeCeiling);
        var scope = await new ScopeManager(new FixedIdentityAccessor(identity), new FixedGrantResolver(grant))
            .ResolveAsync(tenantId, identity.SubjectId);
        var audit = new InMemoryAuditEventStore();
        var rules = permissions
            .Select((permission, index) => new GovernancePolicyRule($"allow-{index}", permission, PolicyEffect.Allow, "Allowed"))
            .ToArray();
        var authorisation = new AuthorisationService(
            new StaticPolicyEngine([], [], [new GovernancePolicy("roster-test-policy", rules)]),
            new ExecutionGraphAuthorisationAuditSink(new InMemoryExecutionGraph(), audit));
        var foundryHandler = new RecordingHandler(HttpStatusCode.OK);
        var providers = new List<IExecutionProvider>
        {
            Adapter(roster, "foundry", foundryHandler, "foundry-fixture-credential")
        };
        if (registerLaptop)
        {
            providers.Add(Adapter(roster, "laptop", laptopHandler ?? new RecordingHandler(HttpStatusCode.OK), null));
        }

        var registry = new ProviderRegistry(providers);
        var scopes = new FixedScopeAccessor(scope);
        var router = new RoleModelRouter(roster, registry, scopes, new OperationAuthorisation(authorisation), audit);
        var execution = new ProviderExecutionService(
            registry,
            scopes,
            new GovernedOperationExecutor(authorisation, audit),
            audit,
            new EmptyContextProvider());
        return new Fixture(scope, audit, router, new RoleRoutedModelExecutor(router, execution, scopes, audit), foundryHandler);
    }

    private static OpenAiCompatibleProvider Adapter(
        ModelRoster roster, string providerId, HttpMessageHandler handler, string? credential)
    {
        var provider = roster.Providers.Single(item => item.Id == providerId);
        return new OpenAiCompatibleProvider(new HttpClient(handler), Options.Create(new OpenAiCompatibleProviderOptions
        {
            ProviderId = provider.Id,
            Endpoint = provider.Endpoint!.AbsoluteUri,
            AuthMode = provider.AuthMode!.Value,
            ApiKey = credential ?? string.Empty,
            ModelIds = provider.ModelIds.ToArray()
        }));
    }

    private sealed record Fixture(
        ExecutionScope Scope,
        InMemoryAuditEventStore Audit,
        RoleModelRouter Router,
        RoleRoutedModelExecutor Executor,
        RecordingHandler FoundryHandler);

    private sealed class RecordingHandler(HttpStatusCode status) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => _calls;
        public string? ApiKey { get; private set; }
        public Uri? Endpoint { get; private set; }
        public string? Scheme { get; private set; }
        public string? Credential { get; private set; }
        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            ApiKey = request.Headers.TryGetValues("api-key", out var values) ? values.Single() : null;
            Endpoint = request.RequestUri;
            Scheme = request.Headers.Authorization?.Scheme;
            Credential = request.Headers.Authorization?.Parameter;
            Body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"routed answer"}}]}""", Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class ThrowingHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(exception);
    }

    private sealed class EmptyContextProvider : IDataContextProvider
    {
        public ValueTask<DataContextDocument> CreateContextAsync(DataContextRequest request, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new DataContextDocument([], 0, 0, [], DateTimeOffset.UtcNow, true));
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
