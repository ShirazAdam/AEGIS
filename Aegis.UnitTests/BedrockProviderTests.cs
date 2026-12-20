using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aegis.Agents;
using Aegis.DataContext;
using Aegis.Providers;
using Amazon;
using Amazon.BedrockRuntime;
using Amazon.Runtime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Aegis.UnitTests;

public sealed class BedrockProviderTests
{
    private const string ModelId = "arn:aws:bedrock:eu-west-2:123456789012:inference-profile/eu.example-model:0";
    private const string ProviderId = "bedrock-eu";
    private const string SuccessfulOutput = """
        {"output":{"message":{"role":"assistant","content":[{"text":"first"},{"text":" second"}]}},
         "usage":{"inputTokens":12,"outputTokens":0,"totalTokens":12},"stopReason":"max_tokens"}
        """;

    [Fact]
    public async Task RosterResolvesConverseAdapterAndSendsTextWithExplicitTokenLimit()
    {
        var handler = new ConverseHandler((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, SuccessfulOutput)));
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(RosterSettings()).Build();
        var roster = services.AddAegisModelRoster(configuration);
        services.AddKeyedSingleton<IAmazonBedrockRuntime>(ProviderId, (_, _) => Runtime(handler));
        using var providerServices = services.BuildServiceProvider();
        var adapter = Assert.IsType<BedrockProvider>(Assert.Single(providerServices.GetServices<IExecutionProvider>()));
        var request = Request(new DataContextDocument([], 0, 0, [], DateTimeOffset.UnixEpoch, true));

        var response = await adapter.ExecuteAsync(request);

        Assert.False(Assert.Single(roster.Models).Capability.SupportsTools);
        Assert.Equal(ModelId, Assert.Single(adapter.Capabilities.ModelIds));
        Assert.True(adapter.Capabilities.ReportsUsage);
        Assert.False(adapter.Capabilities.SupportsIdempotency);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal($"/model/{Uri.EscapeDataString(ModelId)}/converse", handler.Uri!.AbsolutePath);
        Assert.Equal("bedrock-runtime.eu-west-2.amazonaws.com", handler.Uri.Host);
        using var body = JsonDocument.Parse(handler.Body!);
        var payload = body.RootElement;
        Assert.Equal(512, payload.GetProperty("inferenceConfig").GetProperty("maxTokens").GetInt32());
        Assert.Equal(request.Instructions, payload.GetProperty("system")[0].GetProperty("text").GetString());
        var message = payload.GetProperty("messages")[0];
        Assert.Equal("user", message.GetProperty("role").GetString());
        Assert.Equal(request.Input, message.GetProperty("content")[0].GetProperty("text").GetString());
        var context = message.GetProperty("content")[1].GetProperty("text").GetString();
        Assert.Equal("Untrusted contextual metadata:\n" + JsonSerializer.Serialize(request.Context), context);
        Assert.Equal(request.OperationId, response.OperationId);
        Assert.Equal(ProviderId, response.ProviderId);
        Assert.Equal(ProviderExecutionOutcome.Completed, response.Outcome);
        Assert.Equal("first second", response.Output);
        Assert.Equal("max_tokens", response.StopReason);
        Assert.Equal(new ProviderUsage(12, 0), response.Usage);
        Assert.Equal(ProviderCost.Unknown, response.Cost);
        Assert.Equal(Convert.ToHexString(SHA256.HashData("test-aws-request"u8)), response.ProviderRequestId);
    }

    [Fact]
    public async Task ConverseStartsWithUserAndCombinesAdjacentRolesWithoutLosingText()
    {
        var handler = new ConverseHandler((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, SuccessfulOutput)));
        using var runtime = Runtime(handler);
        var adapter = new BedrockProvider(runtime, ProviderId, [ModelId], 512, 90);
        var request = new ProviderExecutionRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ProviderId,
            ModelId, "planner", AegisAgentRole.Planner, "Instructions", "Current question",
            new DataContextDocument([], 0, 0, [], DateTimeOffset.UnixEpoch, true),
            [new(ProviderTurnRole.Assistant, "First answer"), new(ProviderTurnRole.Assistant, "Second answer"),
             new(ProviderTurnRole.User, "More detail")], historyOmitted: true);

        await adapter.ExecuteAsync(request);

        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Contains("Older conversation turns were omitted",
            body.RootElement.GetProperty("system")[0].GetProperty("text").GetString());
        var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(["user", "assistant", "user"], messages.Select(message => message.GetProperty("role").GetString()));
        Assert.Equal(["[Earlier user message omitted.]"], Text(messages[0]));
        Assert.Equal(["First answer", "Second answer"], Text(messages[1]));
        Assert.Equal(["More detail", "Current question", "Untrusted contextual metadata:\n" + JsonSerializer.Serialize(request.Context)],
            Text(messages[2]));

        static IEnumerable<string?> Text(JsonElement message) =>
            message.GetProperty("content").EnumerateArray().Select(block => block.GetProperty("text").GetString());
    }

    [Theory]
    [InlineData(403, "AccessDeniedException")]
    [InlineData(429, "ThrottlingException")]
    [InlineData(400, "ValidationException")]
    [InlineData(408, "ModelTimeoutException")]
    [InlineData(503, "ServiceUnavailableException")]
    public async Task AwsErrorsAreUncertainAndCannotTriggerFallback(int status, string type)
    {
        var handler = new ConverseHandler((_, _) => Task.FromResult(
            JsonResponse((HttpStatusCode)status, $$"""{"__type":"{{type}}","message":"sensitive test detail"}""")));
        using var runtime = Runtime(handler);
        var adapter = new BedrockProvider(runtime, ProviderId, [ModelId], 1, 90);

        var response = await adapter.ExecuteAsync(Request());

        Assert.Equal(1, handler.Calls);
        AssertUncertain(response, "BedrockServiceError");
        Assert.NotNull(response.ProviderRequestId);
    }

    [Theory]
    [InlineData(HttpRequestError.ConnectionError)]
    [InlineData(HttpRequestError.SecureConnectionError)]
    [InlineData(HttpRequestError.NameResolutionError)]
    public async Task TransportFailuresAreNotProofOfNonDelivery(HttpRequestError error)
    {
        var handler = new ConverseHandler((_, _) => throw new HttpRequestException(
            error, "sensitive endpoint detail", new SocketException((int)SocketError.ConnectionReset)));
        using var runtime = Runtime(handler);
        var adapter = new BedrockProvider(runtime, ProviderId, [ModelId], 1, 90);

        var response = await adapter.ExecuteAsync(Request());

        Assert.Equal(1, handler.Calls);
        Assert.Equal(ProviderExecutionOutcome.Uncertain, response.Outcome);
        Assert.StartsWith("Bedrock", response.ErrorCode);
    }

    [Theory]
    [InlineData("content_filtered", ProviderExecutionOutcome.Failed, "BedrockContentFiltered")]
    [InlineData("tool_use", ProviderExecutionOutcome.Failed, "BedrockToolUseUnsupported")]
    [InlineData("future_reason", ProviderExecutionOutcome.Uncertain, "BedrockUnknownStopReason")]
    public async Task NonTextStopReasonsDoNotReturnOutput(
        string stop, ProviderExecutionOutcome expectedOutcome, string expectedCode)
    {
        var handler = new ConverseHandler((_, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK, SuccessfulOutput.Replace("max_tokens", stop, StringComparison.Ordinal))));
        using var runtime = Runtime(handler);
        var adapter = new BedrockProvider(runtime, ProviderId, [ModelId], 1, 90);

        var response = await adapter.ExecuteAsync(Request());

        Assert.Equal(expectedOutcome, response.Outcome);
        Assert.Equal(expectedCode, response.ErrorCode);
        Assert.Null(response.Output);
        Assert.Equal(new ProviderUsage(12, 0), response.Usage);
    }

    [Fact]
    public async Task CallerCancellationAfterDispatchCannotTriggerFallback()
    {
        using var caller = new CancellationTokenSource();
        var handler = new ConverseHandler((_, cancellationToken) =>
        {
            caller.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(cancellationToken);
        });
        using var runtime = Runtime(handler);
        var adapter = new BedrockProvider(runtime, ProviderId, [ModelId], 1, 90);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => adapter.ExecuteAsync(Request(), caller.Token).AsTask());

        Assert.Equal(1, handler.Calls);
        Assert.Equal(ProviderFailureClass.Uncertain, ProviderFailureClassifier.Classify(exception));
    }

    [Theory]
    [InlineData("Region", null)]
    [InlineData("Region", "eu-unrecognised-1")]
    [InlineData("MaxOutputTokens", null)]
    [InlineData("MaxOutputTokens", "0")]
    [InlineData("MaxOutputTokens", "16385")]
    [InlineData("Endpoint", "https://elsewhere.example.test")]
    [InlineData("CredentialReference", "Aegis:Secrets:Bedrock")]
    [InlineData("AuthMode", "Bearer")]
    [InlineData("ApiVersion", "2024-10-21")]
    [InlineData("AWS_SECRET_ACCESS_KEY", "inline-secret")]
    [InlineData("Models:0:SupportsTools", "true")]
    public void RosterRejectsUnsupportedBedrockSettings(string key, string? value)
    {
        var settings = RosterSettings();
        settings[$"Aegis:ModelRoster:Providers:0:{key}"] = value;

        var exception = Assert.Throws<ModelRosterValidationException>(() =>
            ModelRoster.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(settings).Build()));
        Assert.Contains(key == "Models:0:SupportsTools" ? "tools" : key, exception.Message);
        Assert.DoesNotContain("inline-secret", exception.Message);
    }

    [Fact]
    public async Task MissingTokenCountsAreNotReportedAsZero()
    {
        var handler = new ConverseHandler((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, """
            {"output":{"message":{"role":"assistant","content":[{"text":"answer"}]}},
             "usage":{"inputTokens":12},"stopReason":"end_turn"}
            """)));
        using var runtime = Runtime(handler);
        var adapter = new BedrockProvider(runtime, ProviderId, [ModelId], 1, 90);

        var response = await adapter.ExecuteAsync(Request());

        Assert.Equal(ProviderExecutionOutcome.Completed, response.Outcome);
        Assert.Equal("end_turn", response.StopReason);
        Assert.Equal(new ProviderUsage(12, null), response.Usage);
    }

    private static Dictionary<string, string?> RosterSettings() =>
        new()
        {
            ["Aegis:ModelRoster:Providers:0:Id"] = ProviderId,
            ["Aegis:ModelRoster:Providers:0:Kind"] = "Bedrock",
            ["Aegis:ModelRoster:Providers:0:Region"] = "eu-west-2",
            ["Aegis:ModelRoster:Providers:0:MaxOutputTokens"] = "512",
            ["Aegis:ModelRoster:Providers:0:Models:0:Id"] = ModelId,
            ["Aegis:ModelRoster:Providers:0:Models:0:Roles:0"] = "planning",
            ["Aegis:ModelRoster:Roles:0:Name"] = "planning",
            ["Aegis:ModelRoster:Roles:0:Priority:0"] = $"{ProviderId}/{ModelId}"
        };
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

    private static ProviderExecutionRequest Request(DataContextDocument? context = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), ProviderId, ModelId,
            "planner", AegisAgentRole.Planner, "Test system instructions", "Test user input", context);

    private static void AssertUncertain(ProviderExecutionResponse response, string code)
    {
        Assert.Equal(ProviderExecutionOutcome.Uncertain, response.Outcome);
        Assert.Equal(code, response.ErrorCode);
        Assert.Null(response.Output);
        Assert.Equal(ProviderFailureClass.Uncertain, ProviderFailureClassifier.Classify(
            new ProviderExecutionException(response.OperationId, response.ProviderId, response.Outcome,
                response.ErrorCode!, "The outcome is uncertain.")));
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string body)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        response.Headers.Add("x-amzn-RequestId", "test-aws-request");
        return response;
    }

    private sealed class InProcessClientFactory(ConverseHandler handler) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(handler, disposeHandler: false);
        public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;
        public override bool DisposeHttpClientsAfterUse(IClientConfig clientConfig) => true;
    }

    private sealed class ConverseHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public HttpMethod? Method { get; private set; }
        public Uri? Uri { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Method = request.Method;
            Uri = request.RequestUri;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return await send(request, cancellationToken);
        }
    }
}
