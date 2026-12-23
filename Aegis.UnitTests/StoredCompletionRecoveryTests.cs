using System.Net;
using System.Text;
using System.Text.Json;
using Aegis.Agents;
using Aegis.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Aegis.UnitTests;

public sealed class StoredCompletionRecoveryTests
{
    private const string Endpoint = "https://api.openai.example/v1/chat/completions";
    private const string Model = "test-model";

    [Fact]
    public async Task ExecutionStoresCompletionWithOperationMetadataOnlyWhenOptedIn()
    {
        var key = new ProviderOperationKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var optedIn = new ScriptedHandler(Completion("answer"));
        await Provider(optedIn, store: true).ExecuteAsync(Request(key));

        using var body = JsonDocument.Parse(optedIn.Bodies.Single()!);
        Assert.True(body.RootElement.GetProperty("store").GetBoolean());
        var metadata = body.RootElement.GetProperty("metadata");
        Assert.Equal(OpenAiCompatibleProvider.OperationTag(key), metadata.GetProperty("aegis_operation").GetString());
        Assert.Equal(Model, metadata.GetProperty("aegis_model").GetString());
        Assert.Equal(OpenAiCompatibleProvider.OperationTag(key), optedIn.IdempotencyKeys.Single());

        var standard = new ScriptedHandler(Completion("answer"));
        await Provider(standard, store: false).ExecuteAsync(Request(key));
        using var standardBody = JsonDocument.Parse(standard.Bodies.Single()!);
        Assert.False(standardBody.RootElement.TryGetProperty("store", out _));
        Assert.False(standardBody.RootElement.TryGetProperty("metadata", out _));
    }

    [Fact]
    public async Task LookupIsAFilteredReadOnlyListThatReturnsTheSingleMatchingStoredCompletion()
    {
        var key = new ProviderOperationKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var tag = OpenAiCompatibleProvider.OperationTag(key);
        var handler = new ScriptedHandler(List(false, Stored("stored answer", tag, Model, "chatcmpl-1")));
        var provider = new StoredCompletionRecoveryProvider(Provider(handler, store: true), "fixture-namespace");

        var result = await provider.RetrieveAsync(key, Model);

        Assert.NotNull(result);
        Assert.Equal((key, Model), (result!.Key, result.ModelId));
        Assert.Equal((ProviderExecutionOutcome.Completed, "stored answer", key.OperationId),
            (result.Response.Outcome, result.Response.Output, result.Response.OperationId));
        Assert.Equal((12L, 3L), (result.Response.Usage!.InputTokens!.Value, result.Response.Usage.OutputTokens!.Value));
        var request = handler.Requests.Single();
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Null(handler.Bodies.Single());
        var query = Uri.UnescapeDataString(request.RequestUri!.Query);
        Assert.Contains($"metadata[aegis_operation]={tag}", query);
        Assert.Contains($"metadata[aegis_model]={Model}", query);
        Assert.Equal(("Bearer", "test-secret"), (request.Headers.Authorization!.Scheme, request.Headers.Authorization.Parameter));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("other-operation")]
    [InlineData("other-model")]
    public async Task MissingOrUnrelatedStoredCompletionsReturnNothing(string variant)
    {
        var key = new ProviderOperationKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var items = variant switch
        {
            "none" => [],
            "other-operation" => new[] { Stored("unrelated", OpenAiCompatibleProvider.OperationTag(key with { OperationId = Guid.NewGuid() }), Model, "x") },
            _ => new[] { Stored("unrelated", OpenAiCompatibleProvider.OperationTag(key), "another-model", "x") }
        };
        var handler = new ScriptedHandler(List(false, items));

        Assert.Null(await new StoredCompletionRecoveryProvider(Provider(handler, store: true), "fixture").RetrieveAsync(key, Model));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("has-more")]
    [InlineData("unauthorised")]
    [InlineData("server-error")]
    [InlineData("malformed")]
    [InlineData("null-content")]
    public async Task AmbiguousRefusedOrMalformedLookupsFailRatherThanConfirm(string variant)
    {
        var key = new ProviderOperationKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var tag = OpenAiCompatibleProvider.OperationTag(key);
        var response = variant switch
        {
            "duplicate" => List(false, Stored("a", tag, Model, "1"), Stored("b", tag, Model, "2")),
            "has-more" => List(true, Stored("a", tag, Model, "1")),
            "unauthorised" => new HttpResponseMessage(HttpStatusCode.Unauthorized),
            "server-error" => new HttpResponseMessage(HttpStatusCode.InternalServerError),
            "malformed" => Json("""{"object":"list"}"""),
            _ => List(false, Stored(null, tag, Model, "1"))
        };
        var provider = new StoredCompletionRecoveryProvider(Provider(new ScriptedHandler(response), store: true), "fixture");

        await Assert.ThrowsAnyAsync<Exception>(() => provider.RetrieveAsync(key, Model).AsTask());
    }

    [Fact]
    public void LookupRequiresAnOpenAiV1EndpointWithoutApiVersion()
    {
        foreach (var (endpoint, version) in new[]
        {
            ("https://contoso.openai.azure.com/openai/deployments/d/chat/completions", (string?)"2024-10-21"),
            ("https://api.openai.example/v1/responses", null),
            (Endpoint, "2024-10-21")
        })
        {
            Assert.Throws<InvalidOperationException>(() => new OpenAiCompatibleProvider(new HttpClient(), Options.Create(
                new OpenAiCompatibleProviderOptions
                {
                    Endpoint = endpoint, ApiKey = "k", ApiVersion = version, ModelIds = [Model], StoreCompletionsForRecovery = true
                })));
        }
    }

    [Fact]
    public void RosterWrapsOnlyOptedInProvidersAndTheNamespaceFollowsTheAccountBinding()
    {
        var plain = Register(Configuration());
        Assert.IsNotType<StoredCompletionRecoveryProvider>(plain);
        Assert.False(plain is IProviderOperationReconciler);

        var values = Configuration();
        values["Aegis:ModelRoster:Providers:0:RecoveryLookup"] = "StoredCompletions";
        values["Aegis:ModelRoster:Providers:0:RecoveryNamespace"] = "openai-project-a";
        var reconciler = Assert.IsType<StoredCompletionRecoveryProvider>(Register(values));
        Assert.StartsWith("openai-stored-completions:v1:", reconciler.RecoveryNamespace);
        Assert.DoesNotContain("fixture-secret", reconciler.RecoveryNamespace);

        foreach (var (key, value) in new[]
        {
            ("RecoveryNamespace", "openai-project-b"),
            ("CredentialReference", "Aegis:Secrets:OtherProject"),
            ("Endpoint", "https://eu.api.openai.example/v1/chat/completions")
        })
        {
            var changed = new Dictionary<string, string?>(values) { [$"Aegis:ModelRoster:Providers:0:{key}"] = value };
            changed["Aegis:Secrets:OtherProject"] = "fixture-secret";
            Assert.NotEqual(reconciler.RecoveryNamespace,
                Assert.IsType<StoredCompletionRecoveryProvider>(Register(changed)).RecoveryNamespace);
        }

        var rotatedSecret = new Dictionary<string, string?>(values) { ["Aegis:Secrets:OpenAI"] = "rotated-secret" };
        Assert.Equal(reconciler.RecoveryNamespace,
            Assert.IsType<StoredCompletionRecoveryProvider>(Register(rotatedSecret)).RecoveryNamespace);
    }

    [Theory]
    [InlineData("missing-namespace")]
    [InlineData("namespace-without-lookup")]
    [InlineData("api-version")]
    [InlineData("deployment-endpoint")]
    [InlineData("local")]
    [InlineData("unknown-lookup")]
    public void InvalidRecoveryLookupConfigurationIsRejected(string variant)
    {
        var values = Configuration();
        values["Aegis:ModelRoster:Providers:0:RecoveryLookup"] = "StoredCompletions";
        values["Aegis:ModelRoster:Providers:0:RecoveryNamespace"] = "openai-project-a";
        switch (variant)
        {
            case "missing-namespace": values.Remove("Aegis:ModelRoster:Providers:0:RecoveryNamespace"); break;
            case "namespace-without-lookup": values.Remove("Aegis:ModelRoster:Providers:0:RecoveryLookup"); break;
            case "api-version": values["Aegis:ModelRoster:Providers:0:ApiVersion"] = "2024-10-21"; break;
            case "deployment-endpoint":
                values["Aegis:ModelRoster:Providers:0:Endpoint"] = "https://contoso.openai.azure.com/openai/deployments/d/chat/completions";
                break;
            case "local":
                values["Aegis:ModelRoster:Providers:0:Kind"] = "Local";
                values["Aegis:ModelRoster:Providers:0:Endpoint"] = "http://127.0.0.1:11434/v1/chat/completions";
                break;
            default: values["Aegis:ModelRoster:Providers:0:RecoveryLookup"] = "ResponsesApi"; break;
        }

        Assert.Throws<ModelRosterValidationException>(() =>
            ModelRoster.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build()));
    }

    private static IExecutionProvider Register(Dictionary<string, string?> values)
    {
        var services = new ServiceCollection();
        services.AddAegisModelRoster(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        using var provider = services.BuildServiceProvider();
        return provider.GetServices<IExecutionProvider>().Single();
    }

    private static Dictionary<string, string?> Configuration() => new()
    {
        ["Aegis:ModelRoster:Roles:0:Name"] = "planner",
        ["Aegis:ModelRoster:Roles:0:Priority:0"] = $"openai/{Model}",
        ["Aegis:ModelRoster:Providers:0:Id"] = "openai",
        ["Aegis:ModelRoster:Providers:0:Kind"] = "OpenAiCompatible",
        ["Aegis:ModelRoster:Providers:0:AuthMode"] = "Bearer",
        ["Aegis:ModelRoster:Providers:0:Endpoint"] = Endpoint,
        ["Aegis:ModelRoster:Providers:0:CredentialReference"] = "Aegis:Secrets:OpenAI",
        ["Aegis:ModelRoster:Providers:0:Models:0:Id"] = Model,
        ["Aegis:ModelRoster:Providers:0:Models:0:Roles:0"] = "planner",
        ["Aegis:Secrets:OpenAI"] = "fixture-secret"
    };

    private static OpenAiCompatibleProvider Provider(HttpMessageHandler handler, bool store) =>
        new(new HttpClient(handler), Options.Create(new OpenAiCompatibleProviderOptions
        {
            ProviderId = "openai",
            Endpoint = Endpoint,
            ApiKey = "test-secret",
            ModelIds = [Model],
            StoreCompletionsForRecovery = store
        }));

    private static ProviderExecutionRequest Request(ProviderOperationKey key) =>
        new(key.TenantId, key.ExecutionId, key.OperationId, "openai", Model, "agent", AegisAgentRole.Planner,
            "Instructions", "Goal");

    private static HttpResponseMessage Completion(string content) =>
        Json(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } }));

    private static object Stored(string? content, string tag, string model, string id) => new
    {
        id,
        @object = "chat.completion",
        model = "resolved-snapshot",
        metadata = new Dictionary<string, string> { ["aegis_operation"] = tag, ["aegis_model"] = model },
        choices = new[] { new { index = 0, message = new { role = "assistant", content }, finish_reason = "stop" } },
        usage = new { prompt_tokens = 12, completion_tokens = 3 }
    };

    private static HttpResponseMessage List(bool hasMore, params object[] items) =>
        Json(JsonSerializer.Serialize(new { @object = "list", data = items, has_more = hasMore }));

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class ScriptedHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string?> Bodies { get; } = [];
        public List<string> IdempotencyKeys { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
            if (request.Headers.TryGetValues("Idempotency-Key", out var keys))
            {
                IdempotencyKeys.AddRange(keys);
            }

            return response;
        }
    }
}
