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
        _httpClient.Timeout = TimeSpan.FromSeconds(value.TimeoutSeconds);
    }

    public string ProviderId { get; }
    public ProviderCapabilities Capabilities { get; }

    public async ValueTask<ProviderExecutionResponse> ExecuteAsync(
        ProviderExecutionRequest request,
        CancellationToken cancellationToken = default)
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

        // Operation IDs are caller-selected and can recur across tenants sharing one endpoint.
        var operationKey = $"{request.TenantId:N}:{request.ExecutionId:N}:{request.OperationId:N}";
        message.Headers.TryAddWithoutValidation("Idempotency-Key",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(operationKey))));
        message.Content = new StringContent(
            JsonSerializer.Serialize(new
            {
                model = request.ModelId,
                messages
            }),
            Encoding.UTF8,
            "application/json");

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
