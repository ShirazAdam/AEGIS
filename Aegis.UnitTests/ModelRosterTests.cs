using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Aegis.Agents;
using Aegis.Audit;
using Aegis.DataContext;
using Aegis.ExecutionGraph;
using Aegis.Governance;
using Aegis.Models;
using Aegis.Orleans;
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
        Assert.Equal(ModelRoster.DefaultHistoryBudgetCharacters,
            roster.Models.Single(model => model.RouteId == FoundryMini).HistoryBudgetCharacters);
        var foundry = roster.Providers.Single(provider => provider.Id == "foundry");
        Assert.Equal("Aegis:Secrets:Foundry", foundry.CredentialReference);
        Assert.Null(roster.Models.Single(model => model.RouteId == Laptop).Capability.Cost);
    }

    public static TheoryData<string> InvalidRosters() =>
    [
        "duplicate-provider", "duplicate-model", "unknown-role", "invalid-role-name", "duplicate-role",
        "invalid-classification", "unknown-classification", "numeric-classification", "unprioritised-model",
        "priority-without-role", "unknown-priority-route", "local-remote-endpoint", "foundry-http",
        "foundry-unauthenticated", "missing-credential-reference", "secret-like-credential-reference",
        "endpoint-query", "partial-cost", "no-roles", "negative-history", "oversized-history"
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
            case "negative-history": laptop.Models[0].HistoryBudgetCharacters = -1; break;
            case "oversized-history": laptop.Models[0].HistoryBudgetCharacters = 1_048_577; break;
            case "unprioritised-model": options.Roles[1].Priority.Remove(Laptop); break;
            case "priority-without-role": options.Roles[1].Priority.Add(FoundryMini); break;
            case "unknown-priority-route": options.Roles[0].Priority.Add("foundry/absent"); break;
            case "local-remote-endpoint": laptop.Endpoint = "http://192.0.2.10:11434/v1/chat/completions"; break;
            case "foundry-http": foundry.Endpoint = "http://127.0.0.1/openai/v1/chat/completions"; break;
            case "foundry-unauthenticated": foundry.AuthMode = "None"; foundry.CredentialReference = null; break;
            case "missing-credential-reference": foundry.CredentialReference = null; break;
            case "secret-like-credential-reference": foundry.CredentialReference = "sk live/abc=="; break;
            case "endpoint-query": foundry.Endpoint += "?api-key=abc"; break;
            case "partial-cost": foundry.Models[0].Cost = new ModelRosterCostOptions { Amount = 1 }; break;
            case "no-roles": foundry.Models[1].Roles.Clear(); options.Roles[0].Priority.Remove(FoundryMini); break;
            default: throw new ArgumentOutOfRangeException(nameof(variant));
        }

        Assert.Throws<ModelRosterValidationException>(() => ModelRoster.Create(options));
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
        var saved = Assert.Single(fixture.History.Exchanges);
        Assert.Equal(invocation.OperationId, saved.OperationId);
        Assert.Equal(("foundry", "gpt-cloud"), (saved.ProviderId, saved.ModelId));
        Assert.Equal(1, fixture.History.Reads);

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
        Assert.Empty(fixture.History.Exchanges);
        Assert.Equal(0, fixture.FoundryHandler.Calls);
        var fallback = Assert.Single(
            await fixture.Audit.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId),
            auditEvent => auditEvent.Name == "ModelRouteFallback");
        Assert.Equal("FallbackRefused", fallback.Attributes["decision"]);
        Assert.Equal("Uncertain", fallback.Attributes["failureClass"]);
        Assert.False(fallback.Attributes.ContainsKey("nextPriorityPosition"));
    }

    [Fact]
    public async Task HistoryFollowsRoleAcrossProvidersWithoutReplayingProjectedMetadata()
    {
        var fixture = await CreateFixture();
        var first = Invocation(fixture.Scope, withContext: true);
        await fixture.Executor.ExecuteAsync(new("planning", DataClassification.Public),
            AgentId, AegisAgentRole.Planner, "Instructions", first);
        var saved = Assert.Single(fixture.History.Exchanges);
        Assert.Equal(("laptop", "llama-local", DataClassification.Internal),
            (saved.ProviderId, saved.ModelId, saved.Classification));

        var next = new AgentInvocationRequest(first.TenantId, first.ExecutionId, first.ConversationId, "Follow up");
        var result = await fixture.Executor.ExecuteAsync(new("code", DataClassification.Public),
            AgentId, AegisAgentRole.Domain, "New instructions", next);
        Assert.Equal(DataClassification.Internal, result.Selection.DataClassification);
        using var body = JsonDocument.Parse(fixture.FoundryHandler.Body!);
        var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(["system", "user", "assistant", "user"], messages.Select(m => m.GetProperty("role").GetString()));
        Assert.Equal(["New instructions", SecretInput, "routed answer", "Follow up"],
            messages.Select(m => m.GetProperty("content").GetString()));
        var duplicate = await Assert.ThrowsAsync<ProviderExecutionException>(() => fixture.Executor.ExecuteAsync(
            new("code", DataClassification.Public), AgentId, AegisAgentRole.Domain, "New instructions", next).AsTask());
        Assert.Equal("DuplicateOperation", duplicate.ErrorCode);
        Assert.Equal(1, fixture.FoundryHandler.Calls);
        Assert.Equal(2, fixture.History.Exchanges.Count);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 0)]
    [InlineData(4, 1)]
    [InlineData(6, 1)]
    [InlineData(7, 2)]
    [InlineData(27, 3)]
    [InlineData(28, 4)]
    public async Task FallbackUsesItsOwnBudgetAndOnlyTheMostRecentWholeTurns(int budget, int count)
    {
        var laptop = new RecordingHandler(HttpStatusCode.Unauthorized);
        var fixture = await CreateFixture(laptopHandler: laptop, foundryBudget: budget);
        fixture.History.Exchanges.Add(Exchange("old question", "old reply", DataClassification.Public));
        fixture.History.Exchanges.Add(Exchange("new", "text", DataClassification.Public));
        await fixture.Executor.ExecuteAsync(new("planning", DataClassification.Public),
            AgentId, AegisAgentRole.Planner, "Instructions", Invocation(fixture.Scope));
        Assert.Contains("old question", laptop.Body);
        Assert.DoesNotContain("omitted", laptop.Body);
        using var body = JsonDocument.Parse(fixture.FoundryHandler.Body!);
        var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(SecretInput, messages[^1].GetProperty("content").GetString());
        Assert.Equal(new[] { "old question", "old reply", "new", "text" }.TakeLast(count),
            messages[1..^1].Select(m => m.GetProperty("content").GetString()));
        Assert.Equal(count < 4, messages[0].GetProperty("content").GetString()!
            .Contains("Older conversation turns were omitted", StringComparison.Ordinal));
        Assert.Equal(1, fixture.History.Reads);
        Assert.Equal(3, fixture.History.Exchanges.Count);
    }

    [Theory]
    [InlineData(DataClassification.Confidential, DataClassification.Confidential)]
    [InlineData(DataClassification.Unknown, DataClassification.Restricted)]
    public async Task OmittedHistoryStillRaisesClassificationAndAuditsSkippedModels(
        DataClassification prior, DataClassification expected)
    {
        var fixture = await CreateFixture(scopeCeiling: DataClassification.Restricted, foundryBudget: 0);
        fixture.History.Exchanges.Add(Exchange(SecretInput, "Private answer", prior));
        fixture.History.Exchanges.Add(Exchange("new", "answer", DataClassification.Public));
        var invoke = fixture.Executor.ExecuteAsync(new("code", DataClassification.Public),
            AgentId, AegisAgentRole.Domain, "Instructions", Invocation(fixture.Scope)).AsTask();
        var selection = prior == DataClassification.Unknown
            ? (await Assert.ThrowsAsync<ModelRouteUnavailableException>(() => invoke)).Selection
            : (await invoke).Selection;
        Assert.Equal(expected, selection.DataClassification);
        Assert.Equal(ModelRouteCandidateOutcome.ClassificationExceeded, selection.Candidates[0].Outcome);
        Assert.Equal(0, fixture.FoundryHandler.Calls);
        var events = await fixture.Audit.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId);
        var audit = Assert.Single(events, item => item.Name == "ModelRoleRoutingSelection");
        Assert.Contains(audit.Attributes.Values, value => value.Contains("foundry/gpt-cloud:ClassificationExceeded"));
        Assert.DoesNotContain("Private answer", JsonSerializer.Serialize(events));
    }

    [Fact]
    public async Task HistoryChangesProviderInputHashWithoutAppearingInAudit()
    {
        var fixture = await CreateFixture();
        var first = Invocation(fixture.Scope);
        foreach (var invocation in new[] { first, new AgentInvocationRequest(
                     first.TenantId, first.ExecutionId, first.ConversationId, first.Input) })
        {
            await fixture.Executor.ExecuteAsync(new("planning", DataClassification.Public),
                AgentId, AegisAgentRole.Planner, "Instructions", invocation);
        }

        var events = await fixture.Audit.GetExecutionEventsAsync(first.TenantId, first.ExecutionId);
        Assert.Equal(2, events.Where(item => item.Kind == AuditEventKind.Provider)
            .Select(item => item.Attributes["inputHash"]).Distinct().Count());
        Assert.DoesNotContain(SecretInput, JsonSerializer.Serialize(events));
        Assert.DoesNotContain("routed answer", JsonSerializer.Serialize(events));
    }

    [Fact]
    public async Task HistoryCommitFailureAfterCompletionCannotTriggerFallback()
    {
        var fixture = await CreateFixture();
        fixture.History.FailAppend = true;
        var failure = await Assert.ThrowsAsync<ProviderExecutionException>(() => fixture.Executor.ExecuteAsync(
            new("planning", DataClassification.Public), AgentId, AegisAgentRole.Planner, "Instructions",
            Invocation(fixture.Scope)).AsTask());
        Assert.Equal("HistoryCommitUnconfirmed", failure.ErrorCode);
        Assert.Equal(ProviderExecutionOutcome.Uncertain, failure.Outcome);
        Assert.Equal(0, fixture.FoundryHandler.Calls);
    }

    private static ConversationExchange Exchange(string input, string output, DataClassification classification) =>
        new(Guid.NewGuid(), "laptop", "llama-local", classification, input, DateTimeOffset.UnixEpoch,
            output, DateTimeOffset.UnixEpoch);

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
        DataClassification scopeCeiling = DataClassification.Internal,
        int? foundryBudget = null)
    {
        var options = RosterOptions();
        options.Providers[1].Models[0].HistoryBudgetCharacters = foundryBudget;
        var roster = ModelRoster.Create(options);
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
        var history = new TestHistory();
        return new Fixture(scope, audit, router,
            new RoleRoutedModelExecutor(router, execution, scopes, audit, history), foundryHandler, history);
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
        RecordingHandler FoundryHandler,
        TestHistory History);

    private sealed class TestHistory : IConversationHistoryStore
    {
        public List<ConversationExchange> Exchanges { get; } = [];
        public int Reads { get; private set; }
        public bool FailAppend { get; set; }

        public Task<ConversationHistoryTurn[]> ReadAsync(Guid tenantId, Guid conversationId, Guid executionId)
        {
            Reads++;
            return Task.FromResult(Exchanges.SelectMany(exchange => new[]
            {
                new ConversationHistoryTurn(exchange.OperationId, exchange.ProviderId, exchange.ModelId,
                    exchange.Classification, ConversationTurnRole.User, exchange.UserText, exchange.RequestedAt),
                new ConversationHistoryTurn(exchange.OperationId, exchange.ProviderId, exchange.ModelId,
                    exchange.Classification, ConversationTurnRole.Assistant, exchange.AssistantText, exchange.CompletedAt)
            }).ToArray());
        }

        public Task AppendAsync(
            Guid tenantId, Guid conversationId, Guid executionId, int expectedVersion, ConversationExchange exchange)
        {
            if (FailAppend || expectedVersion != Exchanges.Count * 2)
            {
                throw new InvalidOperationException("Concurrent append.");
            }

            Exchanges.Add(exchange);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingHandler(HttpStatusCode status) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => _calls;
        public string? ApiKey { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            ApiKey = request.Headers.TryGetValues("api-key", out var values) ? values.Single() : null;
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
