using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Aegis.Agents;
using Aegis.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Aegis.UnitTests;

public sealed class AnthropicProviderTests
{
    private const string Model = "claude-fixture";
    private const string Success =
        """{"id":"msg_1","type":"message","role":"assistant","content":[{"type":"text","text":"Hello "},{"type":"text","text":"there"}],"stop_reason":"end_turn","usage":{"input_tokens":21,"output_tokens":4}}""";

    [Fact]
    public async Task SendsNativeMessagesRequestAndReadsTextStopReasonAndUsage()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, Success);
        var history = new ProviderConversationHistory(
        [
            new ProviderConversationTurn(ProviderConversationRole.User, "u1"),
            new ProviderConversationTurn(ProviderConversationRole.User, "u2"),
            new ProviderConversationTurn(ProviderConversationRole.Assistant, "a1"),
            new ProviderConversationTurn(ProviderConversationRole.Assistant, "a2"),
            new ProviderConversationTurn(ProviderConversationRole.User, "u3")
        ], omittedTurnCount: 2);

        var result = await Provider(handler).ExecuteAsync(Request(history));

        Assert.Equal(ProviderExecutionOutcome.Completed, result.Outcome);
        Assert.Equal("Hello there", result.Output);
        Assert.Equal("end_turn", result.StopReason);
        Assert.Equal((21L, 4L), (result.Usage!.InputTokens!.Value, result.Usage.OutputTokens!.Value));
        Assert.Equal(64, result.ProviderRequestId!.Length);
        Assert.Equal(new Uri("https://api.anthropic.example/v1/messages"), handler.RequestUri);
        Assert.Equal(("anthropic-secret", "2023-06-01"), (handler.ApiKey, handler.Version));
        Assert.Null(handler.Authorization);
        Assert.DoesNotContain("anthropic-secret", handler.Body);

        using var body = JsonDocument.Parse(handler.Body);
        var root = body.RootElement;
        Assert.Equal((Model, 512), (root.GetProperty("model").GetString(), root.GetProperty("max_tokens").GetInt32()));
        Assert.StartsWith("Instructions", root.GetProperty("system").GetString());
        Assert.Contains(ProviderConversationHistory.OmissionNotice, root.GetProperty("system").GetString());
        var messages = root.GetProperty("messages").EnumerateArray().Select(message => (
            Role: message.GetProperty("role").GetString(),
            Texts: message.GetProperty("content").EnumerateArray().Select(block => block.GetProperty("text").GetString()!).ToArray()))
            .ToArray();
        Assert.Equal(["user", "assistant", "user"], messages.Select(message => message.Role));
        Assert.Equal(["u1", "u2"], messages[0].Texts);
        Assert.Equal(["a1", "a2"], messages[1].Texts);
        Assert.Equal(["u3", "Goal"], messages[2].Texts);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, ProviderExecutionOutcome.Rejected, OpenAiCompatibleProvider.ProviderAuthenticationRejectedErrorCode)]
    [InlineData(HttpStatusCode.Forbidden, ProviderExecutionOutcome.Rejected, OpenAiCompatibleProvider.ProviderAuthenticationRejectedErrorCode)]
    [InlineData(HttpStatusCode.TooManyRequests, ProviderExecutionOutcome.Uncertain, "AnthropicRateLimited")]
    [InlineData((HttpStatusCode)529, ProviderExecutionOutcome.Uncertain, "AnthropicOverloaded")]
    [InlineData(HttpStatusCode.InternalServerError, ProviderExecutionOutcome.Uncertain, "ProviderHttpError")]
    [InlineData(HttpStatusCode.BadRequest, ProviderExecutionOutcome.Uncertain, "ProviderHttpError")]
    public async Task HttpStatusesFollowTheSharedDeliveryClassification(
        HttpStatusCode status, ProviderExecutionOutcome outcome, string code)
    {
        var result = await Provider(new RecordingHandler(status, """{"type":"error","error":{"message":"secret detail"}}"""))
            .ExecuteAsync(Request());

        Assert.Equal((outcome, code), (result.Outcome, result.ErrorCode));
        Assert.Null(result.Output);
        var expected = outcome == ProviderExecutionOutcome.Rejected ? ProviderFailureClass.NotDelivered : ProviderFailureClass.Uncertain;
        Assert.Equal(expected, ProviderFailureClassifier.Classify(
            new ProviderExecutionException(result.OperationId, result.ProviderId, result.Outcome, code, "x")));
    }

    [Fact]
    public async Task OnlyRefusedConnectionsAreNotDeliveredAndOtherTransportFailuresPropagateAsUncertain()
    {
        var refused = await Provider(new ThrowingHandler(new HttpRequestException(HttpRequestError.ConnectionError, "refused",
            new SocketException((int)SocketError.ConnectionRefused)))).ExecuteAsync(Request());
        Assert.Equal((ProviderExecutionOutcome.Rejected, OpenAiCompatibleProvider.ProviderUnreachableErrorCode),
            (refused.Outcome, refused.ErrorCode));

        await Assert.ThrowsAsync<HttpRequestException>(() => Provider(new ThrowingHandler(
            new HttpRequestException(HttpRequestError.ResponseEnded, "ended"))).ExecuteAsync(Request()).AsTask());
        await Assert.ThrowsAsync<TaskCanceledException>(() => Provider(new ThrowingHandler(
            new TaskCanceledException("timeout"))).ExecuteAsync(Request()).AsTask());
    }

    [Theory]
    [InlineData("max_tokens", ProviderExecutionOutcome.Completed, null)]
    [InlineData("stop_sequence", ProviderExecutionOutcome.Completed, null)]
    [InlineData("refusal", ProviderExecutionOutcome.Failed, "AnthropicRefusal")]
    [InlineData("tool_use", ProviderExecutionOutcome.Failed, "AnthropicToolUseUnsupported")]
    [InlineData("pause_turn", ProviderExecutionOutcome.Failed, "AnthropicPauseTurnUnsupported")]
    [InlineData("model_context_window_exceeded", ProviderExecutionOutcome.Failed, "AnthropicContextWindowExceeded")]
    [InlineData("something_new", ProviderExecutionOutcome.Uncertain, "AnthropicUnknownStopReason")]
    public async Task StopReasonsAreAllowListed(string stopReason, ProviderExecutionOutcome outcome, string? code)
    {
        var body = Success.Replace("\"end_turn\"", $"\"{stopReason}\"", StringComparison.Ordinal);
        var result = await Provider(new RecordingHandler(HttpStatusCode.OK, body)).ExecuteAsync(Request());

        Assert.Equal((outcome, code), (result.Outcome, result.ErrorCode));
        Assert.Equal(outcome == ProviderExecutionOutcome.Completed, result.Output is not null);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"type":"error"}""")]
    [InlineData("""{"type":"message","role":"assistant","content":[{"type":"tool_use","id":"x"}],"stop_reason":"end_turn"}""")]
    public async Task MalformedOrEmptyResponsesAreUncertain(string body)
    {
        var result = await Provider(new RecordingHandler(HttpStatusCode.OK, body)).ExecuteAsync(Request());

        Assert.Equal(ProviderExecutionOutcome.Uncertain, result.Outcome);
        Assert.Null(result.Output);
    }

    [Theory]
    [InlineData("http://api.anthropic.example")]
    [InlineData("https://api.anthropic.example/v1")]
    [InlineData("https://api.anthropic.example/v1/messages")]
    [InlineData("https://api.anthropic.example?x=1")]
    public void RejectsUnsafeOrAmbiguousBaseUrls(string baseUrl)
    {
        Assert.Null(AnthropicProvider.MessagesEndpoint(baseUrl));
        Assert.Throws<InvalidOperationException>(() => new AnthropicProvider(new HttpClient(), Options.Create(
            new AnthropicProviderOptions { BaseUrl = baseUrl, ApiKey = "k", MaxOutputTokens = 1, ModelIds = [Model] })));
    }

    [Fact]
    public async Task RosterRegistersNativeAnthropicWithReferencedKeyAndRequiresMaxOutputTokens()
    {
        var values = new Dictionary<string, string?>
        {
            ["Aegis:ModelRoster:Roles:0:Name"] = "planner",
            ["Aegis:ModelRoster:Roles:0:Priority:0"] = $"claude/{Model}",
            ["Aegis:ModelRoster:Providers:0:Id"] = "claude",
            ["Aegis:ModelRoster:Providers:0:Kind"] = "Anthropic",
            ["Aegis:ModelRoster:Providers:0:Endpoint"] = "https://api.anthropic.example",
            ["Aegis:ModelRoster:Providers:0:CredentialReference"] = "Aegis:Secrets:Anthropic",
            ["Aegis:ModelRoster:Providers:0:ApiVersion"] = "2026-10-21",
            ["Aegis:ModelRoster:Providers:0:MaxOutputTokens"] = "256",
            ["Aegis:ModelRoster:Providers:0:Models:0:Id"] = Model,
            ["Aegis:ModelRoster:Providers:0:Models:0:Roles:0"] = "planner",
            ["Aegis:ModelRoster:Providers:0:Models:0:MaximumDataClassification"] = "Internal",
            ["Aegis:Secrets:Anthropic"] = "anthropic-secret"
        };
        var services = new ServiceCollection();
        var roster = services.AddAegisModelRoster(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        var handler = new RecordingHandler(HttpStatusCode.OK, Success);
        services.AddHttpClient(ModelRosterServiceCollectionExtensions.HttpClientName("claude"))
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        using var provider = services.BuildServiceProvider();

        var result = await provider.GetServices<IExecutionProvider>().Single().ExecuteAsync(Request(providerId: "claude"));

        Assert.Equal(ProviderExecutionOutcome.Completed, result.Outcome);
        Assert.Equal(("anthropic-secret", "2026-10-21"), (handler.ApiKey, handler.Version));
        Assert.Equal(256, JsonDocument.Parse(handler.Body).RootElement.GetProperty("max_tokens").GetInt32());
        Assert.Equal(false, roster.Models.Single().Capability.SupportsTools);

        foreach (var (key, value) in new (string, string?)[]
        {
            ("MaxOutputTokens", null), ("MaxOutputTokens", "128001"), ("AuthMode", "Bearer"), ("CredentialReference", null),
            ("ApiVersion", "latest"), ("Endpoint", "https://api.anthropic.example/v1/messages"), ("Region", "eu-west-2")
        })
        {
            var invalid = new Dictionary<string, string?>(values) { [$"Aegis:ModelRoster:Providers:0:{key}"] = value };
            Assert.Throws<ModelRosterValidationException>(() =>
                ModelRoster.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(invalid).Build()));
        }
    }

    private static AnthropicProvider Provider(HttpMessageHandler handler) =>
        new(new HttpClient(handler), Options.Create(new AnthropicProviderOptions
        {
            BaseUrl = "https://api.anthropic.example",
            ApiKey = "anthropic-secret",
            MaxOutputTokens = 512,
            ModelIds = [Model]
        }));

    private static ProviderExecutionRequest Request(ProviderConversationHistory? history = null, string providerId = "anthropic") =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), providerId, Model, "agent", AegisAgentRole.Planner,
            "Instructions", "Goal", history: history);

    private sealed class RecordingHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public string Body { get; private set; } = string.Empty;
        public string? ApiKey { get; private set; }
        public string? Version { get; private set; }
        public string? Authorization { get; private set; }
        public Uri? RequestUri { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            ApiKey = request.Headers.GetValues("x-api-key").Single();
            Version = request.Headers.GetValues("anthropic-version").Single();
            Authorization = request.Headers.Authorization?.ToString();
            RequestUri = request.RequestUri;
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            response.Headers.Add("request-id", "req_fixture");
            return response;
        }
    }

    private sealed class ThrowingHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(exception);
    }
}
