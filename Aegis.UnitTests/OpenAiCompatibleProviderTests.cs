using System.Net;
using System.Net.Sockets;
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
    public async Task IdempotencyKeyIsStableOnlyWithinTheSameTenantExecutionAndOperation()
    {
        var handler = new RecordingHandler(HttpStatusCode.Forbidden, "denied");
        var provider = CreateProvider(handler);
        var original = CreateRequest();
        await provider.ExecuteAsync(original);
        var key = handler.IdempotencyKey;
        await provider.ExecuteAsync(original);
        Assert.Equal(key, handler.IdempotencyKey);

        foreach (var other in new[]
        {
            (Guid.NewGuid(), original.ExecutionId, original.OperationId),
            (original.TenantId, Guid.NewGuid(), original.OperationId),
            (original.TenantId, original.ExecutionId, Guid.NewGuid())
        })
        {
            await provider.ExecuteAsync(new ProviderExecutionRequest(other.Item1, other.Item2, other.Item3,
                original.ProviderId, original.ModelId, original.AgentId, original.AgentRole, original.Instructions, original.Input));
            Assert.NotEqual(key, handler.IdempotencyKey);
        }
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

    [Fact]
    public async Task ApiKeyHeaderModeSendsAzureStyleHeaderAndApiVersion()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, """{"choices":[{"message":{"content":"answer"}}]}""");
        var provider = new OpenAiCompatibleProvider(new HttpClient(handler), Options.Create(new OpenAiCompatibleProviderOptions
        {
            Endpoint = "https://foundry.example.test/openai/deployments/test-model/chat/completions",
            ApiKey = "foundry-secret",
            AuthMode = ModelProviderAuthMode.ApiKeyHeader,
            ApiVersion = "2024-10-21",
            ModelIds = ["test-model"]
        }));

        await provider.ExecuteAsync(CreateRequest());

        Assert.Null(handler.Scheme);
        Assert.Equal("foundry-secret", handler.ApiKeyHeader);
        Assert.Equal("?api-version=2024-10-21", handler.RequestUri!.Query);
        Assert.DoesNotContain("foundry-secret", handler.Body);
    }

    [Fact]
    public async Task UnauthenticatedModeIsLoopbackOnlyAndSendsNoCredential()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, """{"choices":[{"message":{"content":"answer"}}]}""");
        var provider = new OpenAiCompatibleProvider(new HttpClient(handler), Options.Create(new OpenAiCompatibleProviderOptions
        {
            Endpoint = "http://127.0.0.1:11434/v1/chat/completions",
            AuthMode = ModelProviderAuthMode.None,
            ModelIds = ["test-model"]
        }));

        await provider.ExecuteAsync(CreateRequest());

        Assert.Null(handler.Scheme);
        Assert.Null(handler.ApiKeyHeader);
        Assert.Throws<InvalidOperationException>(() => new OpenAiCompatibleProvider(
            new HttpClient(handler),
            Options.Create(new OpenAiCompatibleProviderOptions
            {
                Endpoint = "https://remote.example.test/chat",
                AuthMode = ModelProviderAuthMode.None,
                ModelIds = ["test-model"]
            })));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ExplicitCredentialRefusalIsRejectedNotUncertain(HttpStatusCode status)
    {
        var result = await CreateProvider(new RecordingHandler(status, "denied")).ExecuteAsync(CreateRequest());

        Assert.Equal(ProviderExecutionOutcome.Rejected, result.Outcome);
        Assert.Equal(OpenAiCompatibleProvider.ProviderAuthenticationRejectedErrorCode, result.ErrorCode);
    }

    [Fact]
    public async Task RefusedConnectionIsRejectedButOtherTransportFailuresRemainUncertain()
    {
        var refused = new ThrowingHandler(new HttpRequestException(
            HttpRequestError.ConnectionError,
            "refused",
            new SocketException((int)SocketError.ConnectionRefused)));
        var result = await CreateProvider(refused).ExecuteAsync(CreateRequest());
        Assert.Equal(ProviderExecutionOutcome.Rejected, result.Outcome);
        Assert.Equal(OpenAiCompatibleProvider.ProviderUnreachableErrorCode, result.ErrorCode);

        var reset = new ThrowingHandler(new HttpRequestException(
            HttpRequestError.ConnectionError,
            "reset",
            new SocketException((int)SocketError.ConnectionReset)));
        await Assert.ThrowsAsync<HttpRequestException>(() => CreateProvider(reset).ExecuteAsync(CreateRequest()).AsTask());

        var ended = new ThrowingHandler(new HttpRequestException(HttpRequestError.ResponseEnded, "ended"));
        await Assert.ThrowsAsync<HttpRequestException>(() => CreateProvider(ended).ExecuteAsync(CreateRequest()).AsTask());

        var timeout = new ThrowingHandler(new TaskCanceledException("timeout"));
        await Assert.ThrowsAsync<TaskCanceledException>(() => CreateProvider(timeout).ExecuteAsync(CreateRequest()).AsTask());
    }

    [Fact]
    public async Task EntraIdModeSendsCachedBearerTokenForTheDocumentedScope()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, """{"choices":[{"message":{"content":"answer"}}]}""");
        var credential = new FakeTokenCredential("entra-access-token", TimeSpan.FromHours(1));
        var provider = EntraProvider(handler, credential, "https://contoso.services.ai.azure.com/openai/v1/chat/completions");

        var first = await provider.ExecuteAsync(CreateRequest());
        var second = await provider.ExecuteAsync(CreateRequest());

        Assert.Equal(ProviderExecutionOutcome.Completed, first.Outcome);
        Assert.Equal(ProviderExecutionOutcome.Completed, second.Outcome);
        Assert.Equal(("Bearer", "entra-access-token"), (handler.Scheme, handler.Credential));
        Assert.Null(handler.ApiKeyHeader);
        Assert.DoesNotContain("entra-access-token", handler.Body);
        Assert.Equal(1, credential.Calls);
        Assert.Equal([AzureAiTokenScopes.Foundry], credential.Scopes);
    }

    [Fact]
    public async Task EntraIdDeploymentEndpointUsesCognitiveServicesScopeAndRefreshesAfterRefusal()
    {
        var handler = new RecordingHandler(HttpStatusCode.Unauthorized, "denied");
        var credential = new FakeTokenCredential("entra-access-token", TimeSpan.FromHours(1));
        var provider = EntraProvider(handler, credential,
            "https://contoso.openai.azure.com/openai/deployments/test-model/chat/completions", "2024-10-21");

        var refused = await provider.ExecuteAsync(CreateRequest());
        await provider.ExecuteAsync(CreateRequest());

        Assert.Equal(ProviderExecutionOutcome.Rejected, refused.Outcome);
        Assert.Equal(OpenAiCompatibleProvider.ProviderAuthenticationRejectedErrorCode, refused.ErrorCode);
        Assert.Equal([AzureAiTokenScopes.CognitiveServices], credential.Scopes);
        Assert.Equal(2, credential.Calls);
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("empty")]
    [InlineData("expired")]
    public async Task EntraIdTokenFailureIsNotDeliveredAndSendsNothing(string failure)
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, """{"choices":[{"message":{"content":"answer"}}]}""");
        var credential = failure switch
        {
            "throws" => new FakeTokenCredential(null, TimeSpan.Zero, new InvalidOperationException("tenant detail")),
            "empty" => new FakeTokenCredential(" ", TimeSpan.FromHours(1)),
            _ => new FakeTokenCredential("stale-token", TimeSpan.FromMinutes(-1))
        };

        var result = await EntraProvider(handler, credential, "https://contoso.openai.azure.com/openai/v1/chat/completions")
            .ExecuteAsync(CreateRequest());

        Assert.Equal(ProviderExecutionOutcome.Rejected, result.Outcome);
        Assert.Equal(OpenAiCompatibleProvider.ProviderCredentialUnavailableErrorCode, result.ErrorCode);
        Assert.Null(handler.RequestUri);
        Assert.Equal(ProviderFailureClass.NotDelivered, ProviderFailureClassifier.Classify(new ProviderExecutionException(
            result.OperationId, result.ProviderId, result.Outcome, result.ErrorCode!, "x")));
    }

    [Theory]
    [InlineData("https://example.test/openai/v1/chat/completions", null, false)]
    [InlineData("https://contoso.openai.azure.com.example.test/openai/v1/chat/completions", null, false)]
    [InlineData("https://contoso.openai.azure.com:8443/openai/v1/chat/completions", null, false)]
    [InlineData("https://contoso.openai.azure.com/custom/chat", null, false)]
    [InlineData("https://contoso.openai.azure.com/custom/chat", "https://management.azure.com/.default", false)]
    [InlineData("https://contoso.openai.azure.com/custom/chat", AzureAiTokenScopes.CognitiveServices, true)]
    [InlineData("https://contoso.openai.azure.com/openai/v1/chat/completions", null, true)]
    public void EntraIdRequiresAnAzureAiHostAndSupportedScope(string endpoint, string? scope, bool valid)
    {
        var options = Options.Create(new OpenAiCompatibleProviderOptions
        {
            Endpoint = endpoint,
            AuthMode = ModelProviderAuthMode.EntraId,
            TokenScope = scope,
            ModelIds = ["test-model"]
        });
        var credential = new FakeTokenCredential("token", TimeSpan.FromHours(1));
        var create = () => new OpenAiCompatibleProvider(new HttpClient(), options, credential);
        if (valid)
        {
            Assert.NotNull(create());
        }
        else
        {
            Assert.Throws<InvalidOperationException>(create);
        }
    }

    [Fact]
    public void EntraIdRejectsApiKeysAndMissingCredentialsAndOtherModesRejectTokenCredentials()
    {
        OpenAiCompatibleProviderOptions Options(ModelProviderAuthMode mode, string key) => new()
        {
            Endpoint = "https://contoso.openai.azure.com/openai/v1/chat/completions",
            AuthMode = mode,
            ApiKey = key,
            ModelIds = ["test-model"]
        };
        var credential = new FakeTokenCredential("token", TimeSpan.FromHours(1));

        Assert.Throws<InvalidOperationException>(() => new OpenAiCompatibleProvider(new HttpClient(),
            Microsoft.Extensions.Options.Options.Create(Options(ModelProviderAuthMode.EntraId, "key")), credential));
        Assert.Throws<InvalidOperationException>(() => new OpenAiCompatibleProvider(new HttpClient(),
            Microsoft.Extensions.Options.Options.Create(Options(ModelProviderAuthMode.EntraId, string.Empty))));
        Assert.Throws<InvalidOperationException>(() => new OpenAiCompatibleProvider(new HttpClient(),
            Microsoft.Extensions.Options.Options.Create(Options(ModelProviderAuthMode.Bearer, "key")), credential));
    }

    private static OpenAiCompatibleProvider EntraProvider(
        HttpMessageHandler handler, Azure.Core.TokenCredential credential, string endpoint, string? apiVersion = null) =>
        new(new HttpClient(handler), Options.Create(new OpenAiCompatibleProviderOptions
        {
            Endpoint = endpoint,
            AuthMode = ModelProviderAuthMode.EntraId,
            ApiVersion = apiVersion,
            ModelIds = ["test-model"]
        }), credential);

    private sealed class FakeTokenCredential(string? token, TimeSpan lifetime, Exception? failure = null)
        : Azure.Core.TokenCredential
    {
        public int Calls { get; private set; }
        public string[] Scopes { get; private set; } = [];

        public override Azure.Core.AccessToken GetToken(
            Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            GetTokenAsync(requestContext, cancellationToken).AsTask().GetAwaiter().GetResult();

        public override ValueTask<Azure.Core.AccessToken> GetTokenAsync(
            Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            Calls++;
            Scopes = requestContext.Scopes;
            return failure is not null
                ? ValueTask.FromException<Azure.Core.AccessToken>(failure)
                : ValueTask.FromResult(new Azure.Core.AccessToken(token!, DateTimeOffset.UtcNow + lifetime));
        }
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
        public string? ApiKeyHeader { get; private set; }
        public string? IdempotencyKey { get; private set; }
        public Uri? RequestUri { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Scheme = request.Headers.Authorization?.Scheme;
            Credential = request.Headers.Authorization?.Parameter;
            IdempotencyKey = request.Headers.GetValues("Idempotency-Key").Single();
            ApiKeyHeader = request.Headers.TryGetValues("api-key", out var values) ? values.Single() : null;
            RequestUri = request.RequestUri;
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            response.Headers.Add("x-request-id", "sensitive-request-id");
            return response;
        }
    }

    private sealed class ThrowingHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(exception);
    }
}
