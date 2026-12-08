using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aegis.Agents;
using Microsoft.Extensions.Options;

namespace Aegis.Providers;

public sealed class OpenAiCompatibleProviderOptions
{
    public string Endpoint { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string ProviderId { get; set; } = "openai-compatible";
    public string[] ModelIds { get; set; } = [];
    public int TimeoutSeconds { get; set; } = 90;
}

public sealed class OpenAiCompatibleProvider : IExecutionProvider
{
    private const int MaximumResponseBytes = 4 * 1024 * 1024;
    private readonly HttpClient _httpClient;
    private readonly Uri _endpoint;
    private readonly string _apiKey;

    public OpenAiCompatibleProvider(
        HttpClient httpClient,
        IOptions<OpenAiCompatibleProviderOptions> options)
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

        if (string.IsNullOrWhiteSpace(value.ApiKey) ||
            value.ApiKey.Any(char.IsControl) ||
            value.TimeoutSeconds is < 1 or > 600)
        {
            throw new InvalidOperationException("The OpenAI-compatible API key and timeout configuration are invalid.");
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

        using var message = new HttpRequestMessage(HttpMethod.Post, _endpoint);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        message.Headers.TryAddWithoutValidation("Idempotency-Key", request.OperationId.ToString("D"));
        message.Content = new StringContent(
            JsonSerializer.Serialize(new
            {
                model = request.ModelId,
                messages = new[]
                {
                    new { role = "system", content = request.Instructions },
                    new { role = "user", content = userContent }
                }
            }),
            Encoding.UTF8,
            "application/json");

        using var response = await _httpClient.SendAsync(
            message,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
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
