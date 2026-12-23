using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aegis.Agents;
using Microsoft.Extensions.Options;

namespace Aegis.Providers;

public sealed class AnthropicProviderOptions
{
    /// <summary>The API base URL, for example <c>https://api.anthropic.com</c>; <c>/v1/messages</c> is appended.</summary>
    public string BaseUrl { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string ProviderId { get; set; } = "anthropic";
    public string[] ModelIds { get; set; } = [];
    public string ApiVersion { get; set; } = AnthropicProvider.DefaultApiVersion;
    public int MaxOutputTokens { get; set; }
    public int TimeoutSeconds { get; set; } = 90;
}

/// <summary>
/// A non-streaming, text-only adapter for the native Anthropic Claude Messages API (<c>POST /v1/messages</c>).
/// Definite pre-delivery failures are <see cref="ProviderExecutionOutcome.Rejected"/> with the shared not-delivered
/// codes; every other failure after sending, including 429, 529, 5xx and timeouts, is uncertain.
/// </summary>
public sealed class AnthropicProvider : IExecutionProvider
{
    /// <summary>The documented original Messages API version, available on every Anthropic deployment surface.</summary>
    public const string DefaultApiVersion = "2023-06-01";

    public const int MaximumOutputTokens = 128_000;
    private const int MaximumResponseBytes = 4 * 1024 * 1024;
    private const int MaximumOutputCharacters = 4_194_304;
    private readonly HttpClient _httpClient;
    private readonly Uri _endpoint;
    private readonly string _apiKey;
    private readonly string _apiVersion;
    private readonly int _maxOutputTokens;

    public AnthropicProvider(HttpClient httpClient, IOptions<AnthropicProviderOptions> options)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        ArgumentNullException.ThrowIfNull(options);
        var value = options.Value;
        _endpoint = MessagesEndpoint(value.BaseUrl) ?? throw new InvalidOperationException(
            "The Anthropic base URL must be an HTTPS URL without user information, query, fragment or an API path.");
        if (string.IsNullOrWhiteSpace(value.ApiKey) || value.ApiKey.Any(char.IsControl) ||
            !IsValidApiVersion(value.ApiVersion) ||
            value.MaxOutputTokens is < 1 or > MaximumOutputTokens ||
            value.TimeoutSeconds is < 1 or > 600)
        {
            throw new InvalidOperationException(
                "The Anthropic API key, anthropic-version, MaxOutputTokens or timeout configuration is invalid.");
        }

        Capabilities = new ProviderCapabilities(
            ProviderRegistry.ValidateIdentifier(value.ProviderId, 64), value.ModelIds,
            supportsIdempotency: false, reportsUsage: true, ProviderCostReporting.None);
        _apiKey = value.ApiKey;
        _apiVersion = value.ApiVersion;
        _maxOutputTokens = value.MaxOutputTokens;
        _httpClient.Timeout = TimeSpan.FromSeconds(value.TimeoutSeconds);
    }

    public string ProviderId => Capabilities.ProviderId;
    public ProviderCapabilities Capabilities { get; }

    /// <summary>Returns <c>{base}/v1/messages</c>, or null when the base URL is not an acceptable HTTPS API root.</summary>
    public static Uri? MessagesEndpoint(string? baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var root) ||
            root.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(root.UserInfo) ||
            !string.IsNullOrEmpty(root.Query) ||
            !string.IsNullOrEmpty(root.Fragment))
        {
            return null;
        }

        var path = root.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("/v1/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new UriBuilder(root) { Path = path + "/v1/messages" }.Uri;
    }

    /// <summary>Accepts dated versions such as <c>2023-06-01</c>.</summary>
    public static bool IsValidApiVersion(string? value) =>
        value is { Length: 10 } &&
        DateOnly.TryParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out _);

    public async ValueTask<ProviderExecutionResponse> ExecuteAsync(
        ProviderExecutionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!StringComparer.Ordinal.Equals(request.ProviderId, ProviderId) ||
            !Capabilities.ModelIds.Contains(request.ModelId))
        {
            throw new ArgumentException("The request does not match this provider's configured identity and models.", nameof(request));
        }

        var system = request.History.HasOmissions
            ? request.Instructions + ProviderConversationHistory.PartSeparator + ProviderConversationHistory.OmissionNotice
            : request.Instructions;

        // Messages alternate and begin with the user: consecutive same-role turns become separate text blocks of one
        // message, and trailing user history becomes the first blocks of the current user message.
        var messages = new JsonArray();
        var current = new JsonArray();
        var history = request.History.ToMessages();
        for (var index = 0; index < history.Count; index++)
        {
            var historyMessage = history[index];
            var blocks = TextBlocks(historyMessage.Parts);
            if (index == history.Count - 1 && historyMessage.Role == ProviderConversationRole.User)
            {
                current = blocks;
                break;
            }

            if (blocks.Count > 0)
            {
                messages.Add(new JsonObject
                {
                    ["role"] = historyMessage.Role == ProviderConversationRole.User ? "user" : "assistant",
                    ["content"] = blocks
                });
            }
        }

        current.Add(TextBlock(request.Input));
        if (request.Context is not null)
        {
            current.Add(TextBlock("Untrusted contextual metadata:\n" + JsonSerializer.Serialize(request.Context)));
        }

        messages.Add(new JsonObject { ["role"] = "user", ["content"] = current });
        var body = new JsonObject
        {
            ["model"] = request.ModelId,
            ["max_tokens"] = _maxOutputTokens,
            ["system"] = system,
            ["messages"] = messages
        };

        using var message = new HttpRequestMessage(HttpMethod.Post, _endpoint);
        message.Headers.TryAddWithoutValidation("x-api-key", _apiKey);
        message.Headers.TryAddWithoutValidation("anthropic-version", _apiVersion);
        message.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        HttpResponseMessage sent;
        try
        {
            sent = await _httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException exception) when (OpenAiCompatibleProvider.IsDefinitelyNotSent(exception))
        {
            return Failure(request, ProviderExecutionOutcome.Rejected, OpenAiCompatibleProvider.ProviderUnreachableErrorCode);
        }

        using var response = sent;
        var requestId = HashRequestId(response);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return Failure(request, ProviderExecutionOutcome.Rejected,
                OpenAiCompatibleProvider.ProviderAuthenticationRejectedErrorCode, requestId: requestId);
        }

        if (!response.IsSuccessStatusCode)
        {
            // Rate limiting, overload and server errors do not prove that the model did not run.
            var code = (int)response.StatusCode switch
            {
                429 => "AnthropicRateLimited",
                529 => "AnthropicOverloaded",
                _ => "ProviderHttpError"
            };
            return Failure(request, ProviderExecutionOutcome.Uncertain, code, requestId: requestId);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(await ReadBoundedBodyAsync(response, cancellationToken));
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            return Failure(request, ProviderExecutionOutcome.Uncertain, "AnthropicInvalidResponse", requestId: requestId);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !IsString(root, "type", "message") || !IsString(root, "role", "assistant") ||
                !root.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            {
                return Failure(request, ProviderExecutionOutcome.Uncertain, "AnthropicInvalidResponse", requestId: requestId);
            }

            ProviderUsage? usage = null;
            if (root.TryGetProperty("usage", out var usageValue) && usageValue.ValueKind == JsonValueKind.Object)
            {
                usage = new ProviderUsage(NonNegative(usageValue, "input_tokens"), NonNegative(usageValue, "output_tokens"));
            }

            var stopReason = root.TryGetProperty("stop_reason", out var stop) && stop.ValueKind == JsonValueKind.String
                ? stop.GetString()
                : null;
            var failureCode = stopReason switch
            {
                "end_turn" or "stop_sequence" or "max_tokens" => null,
                "refusal" => "AnthropicRefusal",
                "tool_use" => "AnthropicToolUseUnsupported",
                "pause_turn" => "AnthropicPauseTurnUnsupported",
                "model_context_window_exceeded" => "AnthropicContextWindowExceeded",
                "server_timeout" => "AnthropicServerTimeout",
                "schema_enforcement_failed" => "AnthropicSchemaEnforcementFailed",
                _ => "AnthropicUnknownStopReason"
            };
            if (failureCode is not null)
            {
                return failureCode == "AnthropicUnknownStopReason"
                    ? Failure(request, ProviderExecutionOutcome.Uncertain, failureCode, usage, requestId)
                    : Failure(request, ProviderExecutionOutcome.Failed, failureCode, usage, requestId, stopReason);
            }

            var output = new StringBuilder();
            foreach (var block in content.EnumerateArray())
            {
                if (block.ValueKind == JsonValueKind.Object && IsString(block, "type", "text") &&
                    block.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                {
                    output.Append(text.GetString());
                }
            }

            return output.Length is 0 or > MaximumOutputCharacters
                ? Failure(request, ProviderExecutionOutcome.Uncertain, "AnthropicInvalidOutput", usage, requestId, stopReason)
                : new ProviderExecutionResponse(request.OperationId, ProviderId, ProviderExecutionOutcome.Completed,
                    ProviderCost.Unknown, output: output.ToString(), usage: usage, providerRequestId: requestId,
                    stopReason: stopReason);
        }
    }

    private static JsonArray TextBlocks(IEnumerable<string> parts)
    {
        var blocks = new JsonArray();
        foreach (var part in parts.Where(part => !string.IsNullOrEmpty(part)))
        {
            blocks.Add(TextBlock(part));
        }

        return blocks;
    }

    private static JsonObject TextBlock(string text) => new() { ["type"] = "text", ["text"] = text };

    private static bool IsString(JsonElement element, string name, string expected) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        StringComparer.Ordinal.Equals(value.GetString(), expected);

    private ProviderExecutionResponse Failure(
        ProviderExecutionRequest request, ProviderExecutionOutcome outcome, string code,
        ProviderUsage? usage = null, string? requestId = null, string? stopReason = null) =>
        new(request.OperationId, ProviderId, outcome, ProviderCost.Unknown,
            errorCode: code, usage: usage, providerRequestId: requestId, stopReason: stopReason);

    private static long? NonNegative(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.TryGetInt64(out var result) && result >= 0 ? result : null;

    private static string? HashRequestId(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("request-id", out var values))
        {
            return null;
        }

        var requestId = values.FirstOrDefault();
        return requestId is { Length: > 0 and <= 256 } && !requestId.Any(char.IsControl)
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(requestId)))
            : null;
    }

    private static async Task<byte[]> ReadBoundedBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
        {
            throw new InvalidDataException("The model provider response exceeds the supported size.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > MaximumResponseBytes)
            {
                throw new InvalidDataException("The model provider response exceeds the supported size.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
