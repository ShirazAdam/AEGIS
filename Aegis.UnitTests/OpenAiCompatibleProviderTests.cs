using System.Net;
using System.Text;
using System.Text.Json;
using Aegis.Agents;
using Aegis.DataContext;
using Aegis.Providers;
using Microsoft.Extensions.Options;

namespace Aegis.UnitTests;

public sealed class OpenAiCompatibleProviderTests
{
    [Fact]
    public async Task SendsConfiguredChatRequestAndReadsUsage()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK,
            """{"choices":[{"message":{"content":"answer"}}],"usage":{"prompt_tokens":12,"completion_tokens":3}}""");
        var provider = CreateProvider(handler);
        var request = CreateRequest();

        var result = await provider.ExecuteAsync(request);

        Assert.Equal(ProviderExecutionOutcome.Completed, result.Outcome);
        Assert.Equal("answer", result.Output);
        Assert.Equal(12, result.Usage!.InputTokens);
        Assert.Equal(3, result.Usage.OutputTokens);
        Assert.Equal(ProviderCostKnowledge.Unknown, result.Cost.Knowledge);
        Assert.NotEqual("sensitive-request-id", result.ProviderRequestId);
        Assert.Equal(64, result.ProviderRequestId!.Length);
        Assert.Contains("\"model\":\"test-model\"", handler.Body);
        Assert.Contains("\"role\":\"system\"", handler.Body);
        Assert.Contains("\"role\":\"user\"", handler.Body);
        Assert.Equal("Bearer", handler.Scheme);
        Assert.Equal("test-secret", handler.Credential);
        Assert.DoesNotContain("test-secret", handler.Body);
    }

    [Fact]
    public async Task ContextMetadataIsSentInTheUserMessageNotSystemInstructions()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, """{"choices":[{"message":{"content":"answer"}}]}""");
        var tenant = Guid.NewGuid();
        var source = new DataSourceReference("sql", "source", DataSourceKind.SqlServer);
        var provenance = new DataMetadataProvenance(source, DataMetadataMethod.NativeSchema, DateTimeOffset.UtcNow, 1);
        var asset = new DataAsset(tenant, Guid.NewGuid(), source, "untrusted metadata", DataClassification.Public,
            DataDiscoveryStatus.Complete, provenance, []);
        var context = new DataContextDocument([new DataContextAsset(asset, [], [])], 0, 0, [],
            DateTimeOffset.UtcNow, true);
        var request = new ProviderExecutionRequest(tenant, Guid.NewGuid(), Guid.NewGuid(), "openai-compatible",
            "test-model", "goal-worker", AegisAgentRole.Conversation, "Instructions", "Goal", context);

        await CreateProvider(handler).ExecuteAsync(request);

        using var body = JsonDocument.Parse(handler.Body);
        var messages = body.RootElement.GetProperty("messages");
        Assert.Equal("Instructions", messages[0].GetProperty("content").GetString());
        var userContent = messages[1].GetProperty("content").GetString()!;
        Assert.Contains("Untrusted contextual metadata:", userContent);
        Assert.Contains("untrusted metadata", userContent);
        Assert.Contains("\"Provenance\"", userContent);
    }

    [Fact]
    public async Task HttpFailureIsUncertainAndDoesNotExposeResponseBody()
    {
        var handler = new RecordingHandler(HttpStatusCode.InternalServerError, "secret server response");
        var result = await CreateProvider(handler).ExecuteAsync(CreateRequest());

        Assert.Equal(ProviderExecutionOutcome.Uncertain, result.Outcome);
        Assert.Equal("ProviderHttpError", result.ErrorCode);
        Assert.Null(result.Output);
    }

    [Fact]
    public void RejectsUnencryptedRemoteEndpoint()
    {
        var options = Options.Create(new OpenAiCompatibleProviderOptions
        {
            Endpoint = "http://example.test/chat",
            ApiKey = "test-secret",
            ModelIds = ["test-model"]
        });
        Assert.Throws<InvalidOperationException>(() =>
            new OpenAiCompatibleProvider(new HttpClient(new RecordingHandler(HttpStatusCode.OK, "{}")), options));
    }

    private static OpenAiCompatibleProvider CreateProvider(HttpMessageHandler handler) =>
        new(new HttpClient(handler), Options.Create(new OpenAiCompatibleProviderOptions
        {
            Endpoint = "https://example.test/chat",
            ApiKey = "test-secret",
            ModelIds = ["test-model"]
        }));

    private static ProviderExecutionRequest CreateRequest() =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "openai-compatible", "test-model",
            "goal-worker", AegisAgentRole.Conversation, "Instructions", "Goal");

    private sealed class RecordingHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public string Body { get; private set; } = string.Empty;
        public string? Scheme { get; private set; }
        public string? Credential { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Scheme = request.Headers.Authorization?.Scheme;
            Credential = request.Headers.Authorization?.Parameter;
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            response.Headers.Add("x-request-id", "sensitive-request-id");
            return response;
        }
    }
}
