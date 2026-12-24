using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aegis.Agents;
using Azure.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Aegis.Providers;

/// <summary>
/// How the OpenAI-compatible adapter presents its credential to the endpoint.
/// </summary>
public enum ModelProviderAuthMode
{
    /// <summary><c>Authorization: Bearer &lt;credential&gt;</c> (OpenAI and most compatible servers).</summary>
    Bearer,

    /// <summary><c>api-key: &lt;credential&gt;</c> (Microsoft Foundry / Azure OpenAI key authentication).</summary>
    ApiKeyHeader,

    /// <summary>No credential; permitted only for loopback endpoints such as local model servers.</summary>
    None,

    /// <summary>
    /// <c>Authorization: Bearer &lt;Microsoft Entra ID access token&gt;</c> from an Azure.Identity token credential;
    /// permitted only for Microsoft Foundry and Azure OpenAI hosts.
    /// </summary>
    EntraId
}

public sealed class OpenAiCompatibleProviderOptions
{
    public string Endpoint { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string ProviderId { get; set; } = "openai-compatible";
    public string[] ModelIds { get; set; } = [];
    public int TimeoutSeconds { get; set; } = 90;
    public ModelProviderAuthMode AuthMode { get; set; } = ModelProviderAuthMode.Bearer;
    public string? ApiVersion { get; set; }

    /// <summary>Entra ID token scope; null selects the documented scope for the endpoint path.</summary>
    public string? TokenScope { get; set; }

    /// <summary>
    /// Sends <c>store: true</c> and Aegis operation metadata so that a stored completion can later be found by a
    /// read-only, metadata-filtered list request. The provider retains the prompt and output; opt in deliberately.
    /// Requires an OpenAI v1 <c>.../v1/chat/completions</c> endpoint without <see cref="ApiVersion"/>.
    /// </summary>
    public bool StoreCompletionsForRecovery { get; set; }

    /// <summary>Optional output token limit; null sends no limit (the provider's default applies).</summary>
    public int? MaxOutputTokens { get; set; }

    /// <summary>Request field carrying <see cref="MaxOutputTokens"/>: <c>max_completion_tokens</c> or <c>max_tokens</c>.</summary>
    public string MaxOutputTokensParameter { get; set; } = OpenAiCompatibleProvider.MaxCompletionTokensParameter;
}

public sealed class OpenAiCompatibleProvider : IExecutionProvider
{
    /// <summary>The endpoint could not be reached before any request was sent.</summary>
    public const string ProviderUnreachableErrorCode = "ProviderUnreachable";

    /// <summary>The endpoint explicitly refused the credential (HTTP 401 or 403).</summary>
    public const string ProviderAuthenticationRejectedErrorCode = "ProviderAuthenticationRejected";

    /// <summary>No access token could be obtained, so no request was sent.</summary>
    public const string ProviderCredentialUnavailableErrorCode = "ProviderCredentialUnavailable";

    private const int MaximumResponseBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(5);
    private readonly HttpClient _httpClient;
    private readonly Uri _endpoint;
    private readonly string _apiKey;
    private readonly ModelProviderAuthMode _authMode;
    private readonly TokenCredential? _tokenCredential;
    private readonly TokenRequestContext _tokenRequest;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly bool _storeCompletionsForRecovery;
    private readonly int? _maxOutputTokens;
    private readonly string _maxOutputTokensParameter;
    private AccessToken? _cachedToken;

    [ActivatorUtilitiesConstructor]
    public OpenAiCompatibleProvider(
        HttpClient httpClient,
        IOptions<OpenAiCompatibleProviderOptions> options)
        : this(httpClient, options, tokenCredential: null)
    {
    }

    /// <summary>
    /// Creates the adapter. <paramref name="tokenCredential"/> is required for, and only accepted with,
    /// <see cref="ModelProviderAuthMode.EntraId"/>.
    /// </summary>
    public OpenAiCompatibleProvider(
        HttpClient httpClient,
        IOptions<OpenAiCompatibleProviderOptions> options,
        TokenCredential? tokenCredential)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        ArgumentNullException.ThrowIfNull(options);
        var value = options.Value;
        if (!Uri.TryCreate(value.Endpoint, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme is not ("https" or "http") ||
            !string.IsNullOrEmpty(endpoint.UserInfo) ||
            (endpoint.Scheme == "http" && !endpoint.IsLoopback))
        {
            throw new InvalidOperationException(
                "The OpenAI-compatible endpoint must be an HTTPS URL (HTTP is permitted only for loopback development).");
        }

        if (!Enum.IsDefined(value.AuthMode) ||
            value.AuthMode switch
            {
                ModelProviderAuthMode.None => !string.IsNullOrEmpty(value.ApiKey) || !endpoint.IsLoopback,
                ModelProviderAuthMode.EntraId => !string.IsNullOrEmpty(value.ApiKey) || tokenCredential is null,
                _ => string.IsNullOrWhiteSpace(value.ApiKey) || value.ApiKey.Any(char.IsControl)
            } ||
            (value.AuthMode != ModelProviderAuthMode.EntraId && (tokenCredential is not null || value.TokenScope is not null)) ||
            value.TimeoutSeconds is < 1 or > 600)
        {
            throw new InvalidOperationException(
                "The OpenAI-compatible authentication mode, API key and timeout configuration are invalid " +
                "(unauthenticated access is permitted only for loopback endpoints; Entra ID requires a token credential " +
                "and no API key).");
        }

        if (value.AuthMode == ModelProviderAuthMode.EntraId)
        {
            var scope = AzureAiTokenScopes.Resolve(endpoint, value.TokenScope);
            if (!AzureAiTokenScopes.IsSupportedEndpoint(endpoint) || scope is null)
            {
                throw new InvalidOperationException(
                    "Entra ID authentication requires an HTTPS Foundry or Azure OpenAI endpoint and a supported token scope.");
            }

            _tokenCredential = tokenCredential;
            _tokenRequest = new TokenRequestContext([scope]);
        }

        if (value.ApiVersion is not null)
        {
            if (!IsValidApiVersion(value.ApiVersion) || !string.IsNullOrEmpty(endpoint.Query))
            {
                throw new InvalidOperationException(
                    "The API version must be a bounded token and the endpoint must not already contain a query string.");
            }

            endpoint = new UriBuilder(endpoint) { Query = $"api-version={Uri.EscapeDataString(value.ApiVersion)}" }.Uri;
        }

        ProviderId = ProviderRegistry.ValidateIdentifier(value.ProviderId, 64);
        Capabilities = new ProviderCapabilities(
            ProviderId,
            value.ModelIds,
            supportsIdempotency: false,
            reportsUsage: true,
            ProviderCostReporting.None);
        _endpoint = endpoint;
        _apiKey = value.ApiKey;
        _authMode = value.AuthMode;
        if (value.StoreCompletionsForRecovery &&
            (value.ApiVersion is not null || !SupportsStoredCompletionLookup(endpoint)))
        {
            throw new InvalidOperationException(
                "Stored-completion recovery requires an OpenAI v1 '/v1/chat/completions' endpoint without ApiVersion.");
        }

        _storeCompletionsForRecovery = value.StoreCompletionsForRecovery;
        if (value.MaxOutputTokens is not null && value.MaxOutputTokens is not >= 1 or > MaximumOutputTokens ||
            !IsSupportedMaxOutputTokensParameter(value.MaxOutputTokensParameter))
        {
            throw new InvalidOperationException("The OpenAI-compatible output token limit configuration is invalid.");
        }

        _maxOutputTokens = value.MaxOutputTokens;
        _maxOutputTokensParameter = value.MaxOutputTokensParameter;
        _httpClient.Timeout = TimeSpan.FromSeconds(value.TimeoutSeconds);
    }

    /// <summary>Upper bound accepted for <see cref="OpenAiCompatibleProviderOptions.MaxOutputTokens"/>.</summary>
    public const int MaximumOutputTokens = 128_000;

    /// <summary>OpenAI's current Chat Completions output limit field (required by reasoning models).</summary>
    public const string MaxCompletionTokensParameter = "max_completion_tokens";

    /// <summary>The older field still used by many OpenAI-compatible servers.</summary>
    public const string MaxTokensParameter = "max_tokens";

    public static bool IsSupportedMaxOutputTokensParameter(string? parameter) =>
        parameter is MaxCompletionTokensParameter or MaxTokensParameter;

    /// <summary>Metadata key carrying the SHA-256 digest of tenant, execution and operation.</summary>
    public const string OperationMetadataKey = "aegis_operation";

    /// <summary>Metadata key carrying the requested model ID.</summary>
    public const string ModelMetadataKey = "aegis_model";

    /// <summary>True when <paramref name="endpoint"/> is an OpenAI v1 Chat Completions URL, whose list route shares the path.</summary>
    public static bool SupportsStoredCompletionLookup(Uri endpoint) =>
        string.IsNullOrEmpty(endpoint.Query) &&
        endpoint.AbsolutePath.TrimEnd('/').EndsWith("/v1/chat/completions", StringComparison.OrdinalIgnoreCase);

    /// <summary>The non-secret digest that scopes provider-side idempotency keys and recovery metadata.</summary>
    public static string OperationTag(ProviderOperationKey key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{key.TenantId:N}:{key.ExecutionId:N}:{key.OperationId:N}")));

    public string ProviderId { get; }
    public ProviderCapabilities Capabilities { get; }

    public ValueTask<ProviderExecutionResponse> ExecuteAsync(
        ProviderExecutionRequest request,
        CancellationToken cancellationToken = default) =>
        ExecuteModelAsync(request, null, null, cancellationToken);

    internal async ValueTask<ProviderExecutionResponse> ExecuteModelAsync(
        ProviderExecutionRequest request, string? modelId, int? outputLimit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!StringComparer.Ordinal.Equals(request.ProviderId, ProviderId) ||
            !Capabilities.ModelIds.Contains(request.ModelId))
        {
            throw new ArgumentException("The request does not match this provider's configured identity and models.", nameof(request));
        }

        var userContent = request.Input;
        if (request.Context is not null)
        {
            userContent += $"{Environment.NewLine}{Environment.NewLine}Untrusted contextual metadata:{Environment.NewLine}" +
                           JsonSerializer.Serialize(request.Context);
        }

        var systemContent = request.History.HasOmissions
            ? request.Instructions + ProviderConversationHistory.PartSeparator + ProviderConversationHistory.OmissionNotice
            : request.Instructions;
        var messages = new[] { new { role = "system", content = systemContent } }.ToList();
        var history = request.History.ToMessages();
        var currentParts = new List<string>();
        for (var index = 0; index < history.Count; index++)
        {
            var historyMessage = history[index];
            if (index == history.Count - 1 && historyMessage.Role == ProviderConversationRole.User)
            {
                // Keep strict alternation: a trailing user turn is combined with the current user message.
                currentParts.AddRange(historyMessage.Parts);
                break;
            }

            messages.Add(new
            {
                role = historyMessage.Role == ProviderConversationRole.User ? "user" : "assistant",
                content = string.Join(ProviderConversationHistory.PartSeparator, historyMessage.Parts)
            });
        }

        currentParts.Add(userContent);
        messages.Add(new { role = "user", content = string.Join(ProviderConversationHistory.PartSeparator, currentParts) });

        string? accessToken = null;
        if (_authMode == ModelProviderAuthMode.EntraId)
        {
            accessToken = await GetAccessTokenAsync(cancellationToken);
            if (accessToken is null)
            {
                // No request was built or sent: definitely not delivered.
                return new ProviderExecutionResponse(
                    request.OperationId,
                    ProviderId,
                    ProviderExecutionOutcome.Rejected,
                    ProviderCost.Unknown,
                    errorCode: ProviderCredentialUnavailableErrorCode);
            }
        }

        using var message = new HttpRequestMessage(HttpMethod.Post, _endpoint);
        ApplyAuthentication(message, accessToken);

        // Operation IDs are caller-selected and can recur across tenants sharing one endpoint.
        var operationTag = OperationTag(new ProviderOperationKey(request.TenantId, request.ExecutionId, request.OperationId));
        message.Headers.TryAddWithoutValidation("Idempotency-Key", operationTag);
        var payload = new Dictionary<string, object>
        {
            ["model"] = modelId ?? request.ModelId,
            ["messages"] = messages
        };
        if ((outputLimit ?? _maxOutputTokens) is { } maxOutputTokens)
        {
            payload[_maxOutputTokensParameter] = maxOutputTokens;
        }

        if (_storeCompletionsForRecovery)
        {
            payload["store"] = true;
            payload["metadata"] = new Dictionary<string, string>
            {
                [OperationMetadataKey] = operationTag,
                [ModelMetadataKey] = request.ModelId
            };
        }

        message.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        HttpResponseMessage sent;
        try
        {
            sent = await _httpClient.SendAsync(
                message,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
        }
        catch (HttpRequestException exception) when (IsDefinitelyNotSent(exception))
        {
            return new ProviderExecutionResponse(
                request.OperationId,
                ProviderId,
                ProviderExecutionOutcome.Rejected,
                ProviderCost.Unknown,
                errorCode: ProviderUnreachableErrorCode);
        }

        using var response = sent;
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            if (_authMode == ModelProviderAuthMode.EntraId)
            {
                await InvalidateTokenAsync(accessToken!);
            }

            // An explicit credential refusal: the endpoint did not execute the model request.
            return new ProviderExecutionResponse(
                request.OperationId,
                ProviderId,
                ProviderExecutionOutcome.Rejected,
                ProviderCost.Unknown,
                errorCode: ProviderAuthenticationRejectedErrorCode,
                providerRequestId: GetRequestId(response));
        }

        if (!response.IsSuccessStatusCode)
        {
            return new ProviderExecutionResponse(
                request.OperationId,
                ProviderId,
                ProviderExecutionOutcome.Uncertain,
                ProviderCost.Unknown,
                errorCode: "ProviderHttpError",
                providerRequestId: GetRequestId(response));
        }

        var body = await ReadBoundedBodyAsync(response, cancellationToken);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var content = root.GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString();
        if (content is null)
        {
            throw new InvalidDataException("The model provider returned no text content.");
        }

        ProviderUsage? usage = null;
        if (root.TryGetProperty("usage", out var usageValue) &&
            usageValue.ValueKind == JsonValueKind.Object)
        {
            usage = new ProviderUsage(
                ReadNonNegativeInt64(usageValue, "prompt_tokens"),
                ReadNonNegativeInt64(usageValue, "completion_tokens"));
        }

        return new ProviderExecutionResponse(
            request.OperationId,
            ProviderId,
            ProviderExecutionOutcome.Completed,
            ProviderCost.Unknown,
            output: content,
            usage: usage,
            providerRequestId: GetRequestId(response));
    }

    private void ApplyAuthentication(HttpRequestMessage message, string? accessToken)
    {
        switch (_authMode)
        {
            case ModelProviderAuthMode.Bearer:
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                break;
            case ModelProviderAuthMode.ApiKeyHeader:
                message.Headers.TryAddWithoutValidation("api-key", _apiKey);
                break;
            case ModelProviderAuthMode.EntraId:
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                break;
        }
    }

    /// <summary>
    /// Read-only lookup of a completion stored with this operation's metadata. It sends a GET list request filtered by
    /// the operation and model metadata, never a prompt. Returns null when nothing is found, which does not prove that
    /// the original request was not executed or is not still in flight. Ambiguous, refused or malformed results throw.
    /// </summary>
    internal async ValueTask<ProviderOperationResult?> RetrieveStoredCompletionAsync(
        ProviderOperationKey key, string modelId, CancellationToken cancellationToken)
    {
        if (!_storeCompletionsForRecovery)
        {
            throw new InvalidOperationException("Stored-completion recovery is not enabled for this provider.");
        }

        if (!Capabilities.ModelIds.Contains(modelId))
        {
            throw new ArgumentException("The model is not advertised by this provider.", nameof(modelId));
        }

        var tag = OperationTag(key);
        var accessToken = _authMode == ModelProviderAuthMode.EntraId
            ? await GetAccessTokenAsync(cancellationToken) ??
              throw new InvalidOperationException("No access token was available for the recovery lookup.")
            : null;
        var query = string.Join('&',
            $"{Uri.EscapeDataString($"metadata[{OperationMetadataKey}]")}={tag}",
            $"{Uri.EscapeDataString($"metadata[{ModelMetadataKey}]")}={Uri.EscapeDataString(modelId)}",
            "limit=2");
        using var message = new HttpRequestMessage(HttpMethod.Get, new UriBuilder(_endpoint) { Query = query }.Uri);
        ApplyAuthentication(message, accessToken);
        using var response = await _httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            if (_authMode == ModelProviderAuthMode.EntraId &&
                response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                await InvalidateTokenAsync(accessToken!);
            }

            throw new InvalidOperationException("The stored-completion lookup was not successful.");
        }

        using var document = JsonDocument.Parse(await ReadBoundedBodyAsync(response, cancellationToken));
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The stored-completion list response is malformed.");
        }

        // Re-check the metadata locally: a server that ignores the filter must not supply another operation's answer.
        var matches = data.EnumerateArray().Where(item =>
                item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object &&
                HasString(metadata, OperationMetadataKey, tag) && HasString(metadata, ModelMetadataKey, modelId))
            .ToArray();
        var hasMore = root.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True;
        if (matches.Length > 1 || hasMore)
        {
            throw new InvalidOperationException("The stored-completion lookup was ambiguous.");
        }

        if (matches.Length == 0)
        {
            return null;
        }

        var match = matches[0];
        if (!match.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() != 1 ||
            !choices[0].TryGetProperty("message", out var stored) ||
            !stored.TryGetProperty("content", out var contentValue) || contentValue.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException("The stored completion has no single text answer.");
        }

        ProviderUsage? usage = null;
        if (match.TryGetProperty("usage", out var usageValue) && usageValue.ValueKind == JsonValueKind.Object)
        {
            usage = new ProviderUsage(
                ReadNonNegativeInt64(usageValue, "prompt_tokens"),
                ReadNonNegativeInt64(usageValue, "completion_tokens"));
        }

        var storedId = match.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
        return new ProviderOperationResult(key, modelId, new ProviderExecutionResponse(
            key.OperationId,
            ProviderId,
            ProviderExecutionOutcome.Completed,
            ProviderCost.Unknown,
            output: contentValue.GetString(),
            usage: usage,
            providerRequestId: storedId is { Length: > 0 and <= 256 } && !storedId.Any(char.IsControl)
                ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(storedId)))
                : null));
    }

    private static bool HasString(JsonElement element, string name, string expected) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        StringComparer.Ordinal.Equals(value.GetString(), expected);

    /// <summary>
    /// Returns a cached or newly acquired token, or null when acquisition fails. Credential errors are not logged or
    /// surfaced because their messages can contain environment details; caller cancellation is propagated.
    /// </summary>
    private async ValueTask<string?> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        await _tokenGate.WaitAsync(cancellationToken);
        try
        {
            if (_cachedToken is { } cached && IsUsable(cached))
            {
                return cached.Token;
            }

            _cachedToken = null;
            AccessToken token;
            try
            {
                token = await _tokenCredential!.GetTokenAsync(_tokenRequest, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(token.Token) || token.Token.Any(character => char.IsControl(character) || character == ' ') ||
                token.ExpiresOn <= DateTimeOffset.UtcNow)
            {
                return null;
            }

            if (IsUsable(token))
            {
                _cachedToken = token;
            }

            return token.Token;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private async ValueTask InvalidateTokenAsync(string rejectedToken)
    {
        await _tokenGate.WaitAsync(CancellationToken.None);
        try
        {
            if (_cachedToken is { } cached && StringComparer.Ordinal.Equals(cached.Token, rejectedToken))
            {
                _cachedToken = null;
            }
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private static bool IsUsable(AccessToken token)
    {
        var now = DateTimeOffset.UtcNow;
        return token.ExpiresOn - TokenRefreshMargin > now && (token.RefreshOn is not { } refreshOn || refreshOn > now);
    }

    /// <summary>
    /// Only name-resolution failures and refused/unreachable connections are treated as definitely not sent.
    /// Every other transport failure (timeouts, resets, TLS or proxy errors, truncated responses) is uncertain.
    /// </summary>
    internal static bool IsDefinitelyNotSent(HttpRequestException exception) =>
        exception.HttpRequestError == HttpRequestError.NameResolutionError ||
        (exception.HttpRequestError == HttpRequestError.ConnectionError &&
         exception.InnerException is SocketException
         {
             SocketErrorCode: SocketError.ConnectionRefused or
                 SocketError.HostNotFound or
                 SocketError.HostUnreachable or
                 SocketError.NetworkUnreachable or
                 SocketError.AddressNotAvailable
         });

    private static bool IsValidApiVersion(string value) =>
        value.Length is > 0 and <= 64 &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '.');

    private static long? ReadNonNegativeInt64(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var property) || !property.TryGetInt64(out var result))
        {
            return null;
        }

        return result >= 0 ? result : null;
    }

    private static string? GetRequestId(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("x-request-id", out var values))
        {
            return null;
        }

        var requestId = values.FirstOrDefault();
        return requestId is { Length: > 0 and <= 256 } && !requestId.Any(char.IsControl)
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(requestId)))
            : null;
    }

    private static async Task<byte[]> ReadBoundedBodyAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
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
