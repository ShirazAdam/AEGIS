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
using Amazon;
using Amazon.BedrockRuntime;
using Amazon.Runtime;
using Microsoft.Extensions.Options;

namespace Aegis.UnitTests;

public sealed class ConversationHistoryTests
{
    private const string AgentId = "history-agent";
    private const string BedrockModel = "anthropic.example-model-v1:0";
    private const string Laptop = "laptop/llama-local";
    private const string Foundry = "foundry/gpt-cloud";
    private const string Bedrock = "bedrock/" + BedrockModel;

    [Fact]
    public async Task HistoryContinuesAcrossLocalBedrockAndFoundryModels()
    {
        var fixture = await CreateFixture();
        var conversationId = Guid.NewGuid();

        var first = await fixture.ExecuteAsync("local", conversationId, "first question about tides");
        var second = await fixture.ExecuteAsync("aws", conversationId, "second question about moons");
        var third = await fixture.ExecuteAsync("azure", conversationId, "third question about orbits");

        Assert.Equal(("laptop", "bedrock", "foundry"), (first.Route.ProviderId, second.Route.ProviderId, third.Route.ProviderId));
        Assert.Equal(
            [ConversationHistoryAppendOutcome.Appended, ConversationHistoryAppendOutcome.Appended, ConversationHistoryAppendOutcome.Appended],
            new[] { first.History!.AppendOutcome, second.History!.AppendOutcome, third.History!.AppendOutcome });
        Assert.Equal((0, 2, 4), (first.History.IncludedTurnCount, second.History.IncludedTurnCount, third.History.IncludedTurnCount));

        // Bedrock receives the laptop exchange as native Converse messages.
        using (var bedrock = JsonDocument.Parse(Assert.Single(fixture.BedrockHandler.Bodies)))
        {
            var messages = bedrock.RootElement.GetProperty("messages");
            Assert.Equal(
                ["user:first question about tides", "assistant:laptop answer", "user:second question about moons"],
                messages.EnumerateArray().Select(message =>
                    $"{message.GetProperty("role").GetString()}:{message.GetProperty("content")[0].GetProperty("text").GetString()}"));
            Assert.Equal(1, bedrock.RootElement.GetProperty("system").GetArrayLength());
        }

        // Foundry receives laptop and Bedrock turns as OpenAI-compatible chat messages.
        Assert.Equal(
            [
                "system:Instructions",
                "user:first question about tides",
                "assistant:laptop answer",
                "user:second question about moons",
                "assistant:bedrock answer",
                "user:third question about orbits"
            ],
            ChatMessages(Assert.Single(fixture.FoundryHandler.Bodies)));

        var stored = fixture.Store.Turns(fixture.Scope.TenantId, conversationId);
        Assert.Equal(6, stored.Count);
        Assert.Equal(
            ["laptop/llama-local", "laptop/llama-local", Bedrock, Bedrock, Foundry, Foundry],
            stored.Select(turn => $"{turn.ProviderId}/{turn.ModelId}"));
        Assert.All(stored, turn => Assert.Equal(DataClassification.Internal, turn.Classification));
        Assert.Equal(3, fixture.Store.Loads);
        Assert.Equal(3, fixture.Store.Appends);

        var events = await fixture.Audit.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId);
        var foundryExecution = events.First(auditEvent =>
            auditEvent.Name == "ProviderExecution" && auditEvent.OperationId == third.AttemptOperationId);
        Assert.Equal("4", foundryExecution.Attributes["historyTurnCount"]);
        Assert.Equal("0", foundryExecution.Attributes["historyOmittedTurnCount"]);
        Assert.True(AuditEventIntegrity.IsHash(foundryExecution.Attributes["historySha256"]));
        Assert.DoesNotContain("historyTurnCount", events.First(auditEvent =>
            auditEvent.Name == "ProviderExecution" && auditEvent.OperationId == first.AttemptOperationId).Attributes.Keys);
        Assert.Equal(3, events.Count(auditEvent => auditEvent.Name == "ConversationHistoryLoaded"));
        Assert.All(
            events.Where(auditEvent => auditEvent.Name == "ConversationHistoryAppendOutcome"),
            auditEvent => Assert.Equal("Appended", auditEvent.Attributes["outcome"]));
        AssertNoContent(events, "tides", "moons", "orbits", "laptop answer", "bedrock answer", "foundry answer");
    }

    [Fact]
    public async Task SensitiveHistorySkipsLowerClearanceModelsEvenWhenTheirAllowanceWouldOmitIt()
    {
        // Foundry would send no history at all, but the conversation's sensitivity still forbids it.
        var fixture = await CreateFixture(foundryBudget: 0);
        var conversationId = Guid.NewGuid();
        await fixture.ExecuteAsync("local", conversationId, "confidential merger notes", DataClassification.Confidential);

        var result = await fixture.ExecuteAsync("shared", conversationId, "public follow-up", DataClassification.Public);

        Assert.Equal(DataClassification.Confidential, result.Selection.DataClassification);
        Assert.Equal(
            [ModelRouteCandidateOutcome.ClassificationExceeded, ModelRouteCandidateOutcome.ClassificationExceeded],
            result.Selection.Candidates.Take(2).Select(candidate => candidate.Outcome));
        Assert.Equal("laptop", result.Route.ProviderId);
        Assert.Empty(fixture.FoundryHandler.Bodies);
        Assert.Empty(fixture.BedrockHandler.Bodies);
        Assert.Equal(DataClassification.Confidential, result.History!.StoredClassification);
        var stored = fixture.Store.Turns(fixture.Scope.TenantId, conversationId);
        Assert.Equal(
            [DataClassification.Confidential, DataClassification.Confidential, DataClassification.Public, DataClassification.Confidential],
            stored.Select(turn => turn.Classification));

        var appendsBefore = fixture.Store.Appends;
        var exception = await Assert.ThrowsAsync<ModelRouteUnavailableException>(
            () => fixture.ExecuteAsync("azure", conversationId, "another public question", DataClassification.Public));
        Assert.Equal(DataClassification.Confidential, exception.Selection.DataClassification);
        Assert.Empty(fixture.FoundryHandler.Bodies);
        Assert.Equal(appendsBefore, fixture.Store.Appends);
        var loaded = (await fixture.Audit.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId))
            .Last(auditEvent => auditEvent.Name == "ConversationHistoryLoaded");
        Assert.Equal("Public", loaded.Attributes["requestClassification"]);
        Assert.Equal("Confidential", loaded.Attributes["historyClassification"]);
        Assert.Equal("Confidential", loaded.Attributes["effectiveClassification"]);
    }

    [Theory]
    [InlineData(DataClassification.Unknown)]
    [InlineData(null)]
    public async Task UnknownOrMissingHistoryClassificationIsTreatedAsRestricted(DataClassification? recorded)
    {
        var fixture = await CreateFixture();
        var conversationId = Guid.NewGuid();
        fixture.Store.Seed(fixture.Scope, conversationId, DataClassification.Public, ("earlier question", "earlier answer"));
        fixture.Store.OverrideClassification(fixture.Scope.TenantId, conversationId, recorded);

        var exception = await Assert.ThrowsAsync<ModelRouteUnavailableException>(
            () => fixture.ExecuteAsync("shared", conversationId, "follow-up", DataClassification.Public));

        Assert.Equal(DataClassification.Restricted, exception.Selection.DataClassification);
        Assert.Empty(fixture.LaptopHandler.Bodies);
        Assert.Equal(0, fixture.Store.Appends);
    }

    [Theory]
    [InlineData(40, 4)]
    [InlineData(39, 2)]
    [InlineData(19, 0)]
    public async Task AllowanceKeepsTheMostRecentWholeExchangesAndAddsTheOmissionNotice(int budget, int expectedTurns)
    {
        var fixture = await CreateFixture(laptopBudget: budget, bedrockBudget: budget);
        var conversationId = Guid.NewGuid();
        // Every exchange is exactly 20 characters.
        fixture.Store.Seed(
            fixture.Scope,
            conversationId,
            DataClassification.Internal,
            ("question-1", "answer-001"),
            ("question-2", "answer-002"),
            ("question-3", "answer-003"));
        string[] all = ["question-1", "answer-001", "question-2", "answer-002", "question-3", "answer-003"];
        var expected = all.Skip(all.Length - expectedTurns).ToArray();

        var local = await fixture.ExecuteAsync("local", conversationId, "current local question");

        var chat = ChatMessages(Assert.Single(fixture.LaptopHandler.Bodies));
        Assert.Equal("system:Instructions\n\n" + ProviderConversationHistory.OmissionNotice, chat[0]);
        Assert.Equal(
            expected.Select((text, index) => $"{(index % 2 == 0 ? "user" : "assistant")}:{text}")
                .Append("user:current local question"),
            chat.Skip(1));
        Assert.Equal((expectedTurns, 6L - expectedTurns), (local.History!.IncludedTurnCount, local.History.OmittedTurnCount));

        await fixture.ExecuteAsync("aws", conversationId, "current aws question");

        using var bedrock = JsonDocument.Parse(Assert.Single(fixture.BedrockHandler.Bodies));
        var system = bedrock.RootElement.GetProperty("system");
        Assert.Equal(["Instructions", ProviderConversationHistory.OmissionNotice],
            system.EnumerateArray().Select(block => block.GetProperty("text").GetString()!));
        var texts = bedrock.RootElement.GetProperty("messages").EnumerateArray()
            .SelectMany(message => message.GetProperty("content").EnumerateArray()
                .Select(block => block.GetProperty("text").GetString()!))
            .ToArray();
        // The newest exchange ("current local question" + "laptop answer") is 35 characters; older seeded exchanges
        // sit behind it and are never reached once it has used the allowance.
        string[] expectedBedrock = budget >= 35
            ? ["current local question", "laptop answer", "current aws question"]
            : ["current aws question"];
        Assert.Equal(expectedBedrock, texts);

        var events = await fixture.Audit.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId);
        var execution = events.First(auditEvent =>
            auditEvent.Name == "ProviderExecution" && auditEvent.OperationId == local.AttemptOperationId);
        Assert.Equal(expectedTurns.ToString(), execution.Attributes["historyTurnCount"]);
        Assert.Equal((6 - expectedTurns).ToString(), execution.Attributes["historyOmittedTurnCount"]);
    }

    [Fact]
    public void WindowNeverSplitsTurnsOrSkipsBackPastAnExchangeThatDoesNotFit()
    {
        var tenantId = Guid.NewGuid();
        var executionId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var snapshot = new ConversationHistorySnapshot(
            tenantId,
            conversationId,
            executionId,
            3,
            DataClassification.Internal,
            4,
            [
                .. Exchange(1, "small", "small"),
                .. Exchange(3, new string('x', 50), "y"),
                .. Exchange(5, "tiny", "tiny")
            ]);

        var window = ConversationHistoryWindow.Select(snapshot, 30);

        Assert.Equal(["tiny", "tiny"], window.History.Turns.Select(turn => turn.Text));
        Assert.Equal(2, window.IncludedTurnCount);
        Assert.Equal(8, window.OmittedTurnCount);
        Assert.True(window.History.HasOmissions);
        Assert.True(ConversationHistoryWindow.Select(snapshot, 0).History is { Turns.Count: 0, HasOmissions: true });
        Assert.True(ConversationHistoryWindow.Select(
            snapshot with { EvictedTurnCount = 0, Turns = [] }, 100).History.IsEmpty);

        IEnumerable<ConversationHistoryTurn> Exchange(long sequence, string user, string assistant)
        {
            var operationId = Guid.NewGuid();
            return
            [
                Turn(sequence, ConversationHistoryRole.User, user, operationId),
                Turn(sequence + 1, ConversationHistoryRole.Assistant, assistant, operationId)
            ];
        }
    }

    [Fact]
    public async Task ConsecutiveSameRoleTurnsAreMergedSoBothAdaptersAlternateRoles()
    {
        var history = new ProviderConversationHistory(
        [
            new ProviderConversationTurn(ProviderConversationRole.User, "u1"),
            new ProviderConversationTurn(ProviderConversationRole.User, "u2"),
            new ProviderConversationTurn(ProviderConversationRole.Assistant, "a1"),
            new ProviderConversationTurn(ProviderConversationRole.Assistant, "a2"),
            new ProviderConversationTurn(ProviderConversationRole.User, "u3")
        ]);
        var context = new DataContextDocument([], 0, 0, [], DateTimeOffset.UnixEpoch, true);
        var bedrockHandler = new ConverseHandler("bedrock answer");
        using var runtime = Runtime(bedrockHandler);
        var bedrock = new BedrockProvider(runtime, "bedrock", [BedrockModel], 256, 30);

        var bedrockResponse = await bedrock.ExecuteAsync(Request("bedrock", BedrockModel, history, context));

        Assert.Equal(ProviderExecutionOutcome.Completed, bedrockResponse.Outcome);
        using var body = JsonDocument.Parse(Assert.Single(bedrockHandler.Bodies));
        var messages = body.RootElement.GetProperty("messages").EnumerateArray().Select(message => (
            Role: message.GetProperty("role").GetString(),
            Texts: message.GetProperty("content").EnumerateArray().Select(block => block.GetProperty("text").GetString()!).ToArray()))
            .ToArray();
        Assert.Equal(["user", "assistant", "user"], messages.Select(message => message.Role));
        Assert.Equal(["u1", "u2"], messages[0].Texts);
        Assert.Equal(["a1", "a2"], messages[1].Texts);
        Assert.Equal(3, messages[2].Texts.Length);
        Assert.Equal(["u3", "current input"], messages[2].Texts.Take(2));
        Assert.StartsWith("Untrusted contextual metadata:\n", messages[2].Texts[2]);
        Assert.Equal(1, body.RootElement.GetProperty("system").GetArrayLength());

        var openAiHandler = new RecordingHandler("laptop answer");
        var openAi = new OpenAiCompatibleProvider(new HttpClient(openAiHandler), Options.Create(new OpenAiCompatibleProviderOptions
        {
            ProviderId = "laptop",
            Endpoint = "http://127.0.0.1:11434/v1/chat/completions",
            AuthMode = ModelProviderAuthMode.None,
            ModelIds = ["llama-local"]
        }));

        await openAi.ExecuteAsync(Request("laptop", "llama-local", history, null));

        Assert.Equal(
            ["system:Instructions", "user:u1\n\nu2", "assistant:a1\n\na2", "user:u3\n\ncurrent input"],
            ChatMessages(Assert.Single(openAiHandler.Bodies)));
    }

    [Theory]
    [InlineData("server-error")]
    [InlineData("timeout")]
    public async Task UncertainOutcomeRecordsNeitherTheUserNorTheAssistantTurn(string failure)
    {
        var fixture = await CreateFixture(laptopFailure: failure);
        var conversationId = Guid.NewGuid();
        fixture.Store.Seed(fixture.Scope, conversationId, DataClassification.Internal, ("earlier question", "earlier answer"));

        await Assert.ThrowsAsync<ProviderExecutionException>(
            () => fixture.ExecuteAsync("local", conversationId, "uncertain question"));

        Assert.Equal(1, fixture.Store.Loads);
        Assert.Equal(0, fixture.Store.Appends);
        Assert.Equal(2, fixture.Store.Turns(fixture.Scope.TenantId, conversationId).Count);
        var events = await fixture.Audit.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId);
        Assert.DoesNotContain(events, auditEvent => auditEvent.Name == "ConversationHistoryAppendOutcome");
    }

    [Fact]
    public async Task FallbackLoadsAndRecordsHistoryOnceWithoutDuplicatingTurns()
    {
        var fixture = await CreateFixture(laptopFailure: "refused");
        var conversationId = Guid.NewGuid();
        fixture.Store.Seed(fixture.Scope, conversationId, DataClassification.Internal, ("earlier question", "earlier answer"));

        var result = await fixture.ExecuteAsync("fallback", conversationId, "question after fallback");

        Assert.Equal(("bedrock", 2), (result.Route.ProviderId, result.Route.PriorityPosition));
        Assert.Equal((1, 1), (fixture.Store.Loads, fixture.Store.Appends));
        var stored = fixture.Store.Turns(fixture.Scope.TenantId, conversationId);
        Assert.Equal(
            ["earlier question", "earlier answer", "question after fallback", "bedrock answer"],
            stored.Select(turn => turn.Text));
        Assert.Equal(result.AttemptOperationId, stored[^1].AttemptOperationId);
        Assert.Equal(("bedrock", BedrockModel), (stored[^1].ProviderId, stored[^1].ModelId));
        using var bedrock = JsonDocument.Parse(Assert.Single(fixture.BedrockHandler.Bodies));
        Assert.Equal(3, bedrock.RootElement.GetProperty("messages").GetArrayLength());
        var events = await fixture.Audit.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId);
        Assert.Single(events, auditEvent => auditEvent.Name == "ConversationHistoryLoaded");
        var append = Assert.Single(events, auditEvent => auditEvent.Name == "ConversationHistoryAppendOutcome");
        Assert.Equal(result.AttemptOperationId.ToString("D"), append.Attributes["attemptOperationId"]);
    }

    [Fact]
    public async Task ConflictingConcurrentAppendIsReportedWithoutDiscardingTheCompletedResponse()
    {
        var fixture = await CreateFixture();
        var conversationId = Guid.NewGuid();
        fixture.Store.BeforeAppend = () => fixture.Store.Seed(
            fixture.Scope, conversationId, DataClassification.Internal, ("concurrent question", "concurrent answer"));

        var result = await fixture.ExecuteAsync("local", conversationId, "racing question");

        Assert.Equal(ProviderExecutionOutcome.Completed, result.Response.Outcome);
        Assert.Equal(ConversationHistoryAppendOutcome.VersionConflict, result.History!.AppendOutcome);
        Assert.Null(result.History.RecordedVersion);
        Assert.DoesNotContain(fixture.Store.Turns(fixture.Scope.TenantId, conversationId), turn => turn.Text == "racing question");
        var append = Assert.Single(
            await fixture.Audit.GetExecutionEventsAsync(fixture.Scope.TenantId, fixture.Scope.ExecutionId),
            auditEvent => auditEvent.Name == "ConversationHistoryAppendOutcome");
        Assert.Equal("VersionConflict", append.Attributes["outcome"]);
    }

    [Fact]
    public async Task HistoryFromAnotherExecutionIsRejectedBeforeRouting()
    {
        var fixture = await CreateFixture();
        var conversationId = Guid.NewGuid();
        fixture.Store.ForgeExecution = Guid.NewGuid();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.ExecuteAsync("local", conversationId, "question"));

        Assert.Empty(fixture.LaptopHandler.Bodies);
        Assert.Equal(0, fixture.Store.Appends);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(ProviderConversationHistory.MaximumCharacters + 1)]
    public void HistoryAllowanceOutsideItsRangeIsRejected(int budget)
    {
        var options = RosterOptions(laptopBudget: budget);

        var exception = Assert.Throws<ModelRosterValidationException>(() => ModelRoster.Create(options));

        Assert.Contains("HistoryBudgetCharacters", exception.Message);
    }

    [Fact]
    public void HistoryAllowanceDefaultsToAConservativeBound()
    {
        var roster = ModelRoster.Create(RosterOptions());

        Assert.True(roster.TryGetModel("foundry", "gpt-cloud", out var model));
        Assert.Equal(ModelRoster.DefaultHistoryBudgetCharacters, model!.HistoryBudgetCharacters);
        Assert.Equal(16_384, ModelRoster.DefaultHistoryBudgetCharacters);
    }

    private static void AssertNoContent(IEnumerable<AuditEvent> events, params string[] fragments) =>
        Assert.All(events, auditEvent => Assert.DoesNotContain(
            auditEvent.Attributes.Values,
            value => fragments.Any(fragment => value.Contains(fragment, StringComparison.Ordinal))));

    private static string[] ChatMessages(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("messages").EnumerateArray()
            .Select(message => $"{message.GetProperty("role").GetString()}:{message.GetProperty("content").GetString()}")
            .ToArray();
    }

    private static ConversationHistoryTurn Turn(long sequence, ConversationHistoryRole role, string text, Guid operationId) =>
        new(Guid.NewGuid(), sequence, role, text, DataClassification.Internal, "laptop", "llama-local",
            operationId, operationId, DateTimeOffset.UtcNow);

    private static ProviderExecutionRequest Request(
        string providerId, string modelId, ProviderConversationHistory history, DataContextDocument? context) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), providerId, modelId,
            AgentId, AegisAgentRole.Planner, "Instructions", "current input", context, history);

    private static ModelRosterOptions RosterOptions(int? laptopBudget = null, int? foundryBudget = null, int? bedrockBudget = null) => new()
    {
        Roles =
        [
            new ModelRosterRoleOptions { Name = "local", Priority = [Laptop] },
            new ModelRosterRoleOptions { Name = "azure", Priority = [Foundry] },
            new ModelRosterRoleOptions { Name = "aws", Priority = [Bedrock] },
            new ModelRosterRoleOptions { Name = "shared", Priority = [Foundry, Bedrock, Laptop] },
            new ModelRosterRoleOptions { Name = "fallback", Priority = [Laptop, Bedrock] }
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
                        Roles = ["local", "shared", "fallback"],
                        MaximumDataClassification = "Confidential",
                        HistoryBudgetCharacters = laptopBudget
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
                        Roles = ["azure", "shared"],
                        MaximumDataClassification = "Internal",
                        HistoryBudgetCharacters = foundryBudget
                    }
                ]
            },
            new ModelRosterProviderOptions
            {
                Id = "bedrock",
                Kind = "Bedrock",
                Region = "eu-west-2",
                MaxOutputTokens = 256,
                Models =
                [
                    new ModelRosterModelOptions
                    {
                        Id = BedrockModel,
                        Roles = ["aws", "shared", "fallback"],
                        MaximumDataClassification = "Internal",
                        HistoryBudgetCharacters = bedrockBudget
                    }
                ]
            }
        ]
    };

    private static async Task<Fixture> CreateFixture(
        int? laptopBudget = null,
        int? foundryBudget = null,
        int? bedrockBudget = null,
        string? laptopFailure = null)
    {
        var roster = ModelRoster.Create(RosterOptions(laptopBudget, foundryBudget, bedrockBudget));
        string[] routes = [Laptop, Foundry, Bedrock];
        var tenantId = Guid.NewGuid();
        var identity = new ExecutionIdentity(tenantId, "history-subject", GovernanceActorKind.Human, "conversation-history-test");
        var permissions = routes
            .Select(route => new GovernancePermission(GovernanceActions.SelectModel, GovernanceResourceKind.Model, route))
            .Append(new GovernancePermission(GovernanceActions.InvokeAgent, GovernanceResourceKind.Agent, AgentId))
            .ToArray();
        var boundaries = routes
            .Select(route => new GovernanceResourceBoundary(GovernanceResourceKind.Model, route))
            .Append(new GovernanceResourceBoundary(GovernanceResourceKind.Agent, AgentId))
            .ToArray();
        var grant = new ExecutionScopeGrant(
            identity,
            permissions: permissions,
            resourceBoundaries: boundaries,
            maximumDataClassification: DataClassification.Confidential);
        var scope = await new ScopeManager(new FixedIdentityAccessor(identity), new FixedGrantResolver(grant))
            .ResolveAsync(tenantId, identity.SubjectId);
        var audit = new InMemoryAuditEventStore();
        var rules = permissions
            .Select((permission, index) => new GovernancePolicyRule($"allow-{index}", permission, PolicyEffect.Allow, "Allowed"))
            .ToArray();
        var authorisation = new AuthorisationService(
            new StaticPolicyEngine([], [], [new GovernancePolicy("history-test-policy", rules)]),
            new ExecutionGraphAuthorisationAuditSink(new InMemoryExecutionGraph(), audit));

        HttpMessageHandler laptopTransport;
        var laptopHandler = new RecordingHandler("laptop answer");
        laptopTransport = laptopFailure switch
        {
            null => laptopHandler,
            "server-error" => new RecordingHandler("unused", HttpStatusCode.InternalServerError),
            "timeout" => new ThrowingHandler(new TaskCanceledException("timeout")),
            "refused" => new ThrowingHandler(new HttpRequestException(
                HttpRequestError.ConnectionError, "refused", new SocketException((int)SocketError.ConnectionRefused))),
            _ => throw new ArgumentOutOfRangeException(nameof(laptopFailure))
        };
        var foundryHandler = new RecordingHandler("foundry answer");
        var bedrockHandler = new ConverseHandler("bedrock answer");
        var registry = new ProviderRegistry(
        [
            Adapter(roster, "laptop", laptopTransport, null),
            Adapter(roster, "foundry", foundryHandler, "foundry-fixture-credential"),
            new BedrockProvider(Runtime(bedrockHandler), "bedrock", [BedrockModel], 256, 30)
        ]);
        var scopes = new FixedScopeAccessor(scope);
        var router = new RoleModelRouter(roster, registry, scopes, new OperationAuthorisation(authorisation), audit);
        var execution = new ProviderExecutionService(
            registry,
            scopes,
            new GovernedOperationExecutor(authorisation, audit),
            audit,
            new EmptyContextProvider());
        var store = new InMemoryHistoryStore();
        return new Fixture(
            scope,
            audit,
            new RoleRoutedModelExecutor(router, execution, scopes, audit, store),
            store,
            laptopHandler,
            foundryHandler,
            bedrockHandler);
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

    private static AmazonBedrockRuntimeClient Runtime(ConverseHandler handler) =>
        new(new BasicAWSCredentials("test-access-key", "test-secret-key"), new AmazonBedrockRuntimeConfig
        {
            RegionEndpoint = RegionEndpoint.EUWest2,
            HttpClientFactory = new InProcessClientFactory(handler),
            IgnoreConfiguredEndpointUrls = true,
            MaxErrorRetry = 0,
            MaxStaleConnectionRetries = 0,
            DisableClockSkewCorrection = true,
            DisableLogging = true
        });

    private sealed record Fixture(
        ExecutionScope Scope,
        InMemoryAuditEventStore Audit,
        RoleRoutedModelExecutor Executor,
        InMemoryHistoryStore Store,
        RecordingHandler LaptopHandler,
        RecordingHandler FoundryHandler,
        ConverseHandler BedrockHandler)
    {
        public Task<RoleRoutedExecutionResult> ExecuteAsync(
            string role,
            Guid conversationId,
            string input,
            DataClassification classification = DataClassification.Internal) =>
            Executor.ExecuteAsync(
                new ModelRoleRoutingRequest(role, classification),
                AgentId,
                AegisAgentRole.Planner,
                "Instructions",
                new AgentInvocationRequest(Scope.TenantId, Scope.ExecutionId, conversationId, input)).AsTask();
    }

    /// <summary>An in-process store with the same version and operation semantics as the history grain.</summary>
    private sealed class InMemoryHistoryStore : IConversationHistoryStore
    {
        private readonly Dictionary<(Guid TenantId, Guid ConversationId), Entry> _entries = [];

        public int Loads { get; private set; }
        public int Appends { get; private set; }
        public Action? BeforeAppend { get; set; }
        public Guid? ForgeExecution { get; set; }

        public IReadOnlyList<ConversationHistoryTurn> Turns(Guid tenantId, Guid conversationId) =>
            _entries.TryGetValue((tenantId, conversationId), out var entry) ? entry.Turns.ToArray() : [];

        public void Seed(
            ExecutionScope scope,
            Guid conversationId,
            DataClassification classification,
            params (string User, string Assistant)[] exchanges)
        {
            var entry = Get(scope.TenantId, scope.ExecutionId, conversationId);
            foreach (var (user, assistant) in exchanges)
            {
                var operationId = Guid.NewGuid();
                Add(entry, operationId, operationId, [
                    new ConversationHistoryAppendTurn(ConversationHistoryRole.User, user, classification, "laptop", "llama-local", DateTimeOffset.UtcNow),
                    new ConversationHistoryAppendTurn(ConversationHistoryRole.Assistant, assistant, classification, "laptop", "llama-local", DateTimeOffset.UtcNow)
                ]);
            }
        }

        public void OverrideClassification(Guid tenantId, Guid conversationId, DataClassification? classification) =>
            _entries[(tenantId, conversationId)].Classification = classification;

        public ValueTask<ConversationHistorySnapshot> LoadAsync(
            Guid tenantId, Guid executionId, Guid conversationId, CancellationToken cancellationToken = default)
        {
            Loads++;
            var entry = _entries.TryGetValue((tenantId, conversationId), out var found)
                ? found
                : new Entry { ExecutionId = executionId };
            if (entry.ExecutionId != executionId)
            {
                throw new InvalidOperationException("The conversation history belongs to a different execution.");
            }

            return ValueTask.FromResult(new ConversationHistorySnapshot(
                tenantId,
                conversationId,
                ForgeExecution ?? executionId,
                entry.Version,
                entry.Classification,
                0,
                entry.Turns.ToArray()));
        }

        public ValueTask<ConversationHistoryAppendResult> AppendAsync(
            Guid tenantId,
            Guid executionId,
            Guid conversationId,
            ConversationHistoryExchange exchange,
            CancellationToken cancellationToken = default)
        {
            Appends++;
            BeforeAppend?.Invoke();
            var entry = Get(tenantId, executionId, conversationId);
            var hash = new string('A', 64);
            if (entry.Operations.Contains(exchange.OperationId))
            {
                return ValueTask.FromResult(new ConversationHistoryAppendResult(
                    ConversationHistoryAppendStatus.AlreadyRecorded, entry.Version, hash));
            }

            if (entry.Version != exchange.ExpectedVersion)
            {
                return ValueTask.FromResult(new ConversationHistoryAppendResult(
                    ConversationHistoryAppendStatus.VersionConflict, entry.Version, hash));
            }

            Add(entry, exchange.OperationId, exchange.AttemptOperationId, exchange.Turns);
            return ValueTask.FromResult(new ConversationHistoryAppendResult(
                ConversationHistoryAppendStatus.Appended, entry.Version, hash));
        }

        private Entry Get(Guid tenantId, Guid executionId, Guid conversationId)
        {
            if (!_entries.TryGetValue((tenantId, conversationId), out var entry))
            {
                entry = new Entry { ExecutionId = executionId };
                _entries.Add((tenantId, conversationId), entry);
            }

            return entry;
        }

        private static void Add(
            Entry entry, Guid operationId, Guid attemptOperationId, IEnumerable<ConversationHistoryAppendTurn> turns)
        {
            foreach (var turn in turns)
            {
                entry.Turns.Add(new ConversationHistoryTurn(
                    Guid.NewGuid(), entry.Turns.Count + 1, turn.Role, turn.Text, turn.Classification,
                    turn.ProviderId, turn.ModelId, operationId, attemptOperationId, turn.RecordedAt));
                entry.Classification = entry.Classification is { } current && current > turn.Classification
                    ? current
                    : turn.Classification;
            }

            entry.Operations.Add(operationId);
            entry.Version++;
        }

        private sealed class Entry
        {
            public Guid ExecutionId { get; init; }
            public long Version { get; set; }
            public DataClassification? Classification { get; set; }
            public List<ConversationHistoryTurn> Turns { get; } = [];
            public HashSet<Guid> Operations { get; } = [];
        }
    }

    private sealed class RecordingHandler(string answer, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = answer } } } }),
                    Encoding.UTF8,
                    "application/json")
            };
        }
    }

    private sealed class ThrowingHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(exception);
    }

    private sealed class ConverseHandler(string answer) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        output = new { message = new { role = "assistant", content = new[] { new { text = answer } } } },
                        usage = new { inputTokens = 3, outputTokens = 2, totalTokens = 5 },
                        stopReason = "end_turn"
                    }),
                    Encoding.UTF8,
                    "application/json")
            };
            response.Headers.Add("x-amzn-RequestId", "test-aws-request");
            return response;
        }
    }

    private sealed class InProcessClientFactory(ConverseHandler handler) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(handler, disposeHandler: false);
        public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;
        public override bool DisposeHttpClientsAfterUse(IClientConfig clientConfig) => true;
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
