using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aegis.Agents;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Runtime;

namespace Aegis.Providers;

public sealed class BedrockProvider : IExecutionProvider
{
    public const int MaximumOutputTokens = 16_384;

    private readonly IAmazonBedrockRuntime _runtime;
    private readonly int _maxOutputTokens;
    private readonly TimeSpan _timeout;

    public BedrockProvider(
        IAmazonBedrockRuntime runtime, string providerId, IEnumerable<string> modelIds,
        int maxOutputTokens, int timeoutSeconds)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        if (maxOutputTokens is < 1 or > MaximumOutputTokens)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOutputTokens));
        }

        if (timeoutSeconds is < 1 or > 600)
        {
            throw new ArgumentOutOfRangeException(nameof(timeoutSeconds));
        }

        Capabilities = new ProviderCapabilities(
            ProviderRegistry.ValidateIdentifier(providerId, 64), modelIds,
            supportsIdempotency: false, reportsUsage: true, ProviderCostReporting.None);
        _maxOutputTokens = maxOutputTokens;
        _timeout = TimeSpan.FromSeconds(timeoutSeconds);
    }

    public string ProviderId => Capabilities.ProviderId;
    public ProviderCapabilities Capabilities { get; }

    public async ValueTask<ProviderExecutionResponse> ExecuteAsync(
        ProviderExecutionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!StringComparer.Ordinal.Equals(request.ProviderId, ProviderId) ||
            !Capabilities.ModelIds.Contains(request.ModelId))
        {
            throw new ArgumentException("The request does not match this provider's configured identity and models.", nameof(request));
        }

        var system = new List<SystemContentBlock> { new() { Text = request.Instructions } };
        if (request.History.HasOmissions)
        {
            system.Add(new SystemContentBlock { Text = ProviderConversationHistory.OmissionNotice });
        }

        // Converse requires strictly alternating roles beginning with a user message: consecutive same-role turns
        // become separate text blocks of one message, and a trailing user turn joins the current user message.
        var messages = new List<Message>();
        var content = new List<ContentBlock>();
        var history = request.History.ToMessages();
        for (var index = 0; index < history.Count; index++)
        {
            var historyMessage = history[index];
            var parts = historyMessage.Parts.Select(part => new ContentBlock { Text = part }).ToList();
            if (index == history.Count - 1 && historyMessage.Role == ProviderConversationRole.User)
            {
                content = parts;
                break;
            }

            messages.Add(new Message
            {
                Role = historyMessage.Role == ProviderConversationRole.User
                    ? ConversationRole.User
                    : ConversationRole.Assistant,
                Content = parts
            });
        }

        content.Add(new ContentBlock { Text = request.Input });
        if (request.Context is not null)
        {
            content.Add(new ContentBlock
            {
                Text = "Untrusted contextual metadata:\n" + JsonSerializer.Serialize(request.Context)
            });
        }

        messages.Add(new Message { Role = ConversationRole.User, Content = content });
        var converse = new ConverseRequest
        {
            ModelId = request.ModelId,
            System = system,
            Messages = messages,
            InferenceConfig = new InferenceConfiguration { MaxTokens = _maxOutputTokens }
        };

        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        ConverseResponse response;
        try
        {
            response = await _runtime.ConverseAsync(converse, deadline.Token);
        }
        catch (OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Failure(request, ProviderExecutionOutcome.Uncertain,
                deadline.IsCancellationRequested ? "BedrockTimeout" : "BedrockOutcomeUnknown");
        }
        catch (AmazonServiceException exception)
        {
            // A service error does not establish that the model never executed.
            return Failure(request, ProviderExecutionOutcome.Uncertain, "BedrockServiceError",
                requestId: HashRequestId(exception.RequestId));
        }
        catch (Exception exception) when (exception is AmazonClientException or HttpRequestException or
                                                   IOException or JsonException or TimeoutException)
        {
            return Failure(request, ProviderExecutionOutcome.Uncertain, "BedrockOutcomeUnknown");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var requestId = HashRequestId(response.ResponseMetadata?.RequestId);
        var usage = response.Usage is { } tokens
            ? new ProviderUsage(NonNegative(tokens.InputTokens), NonNegative(tokens.OutputTokens))
            : null;
        var stopReason = response.StopReason?.Value;
        var failureCode = stopReason switch
        {
            "end_turn" or "stop_sequence" or "max_tokens" => null,
            "guardrail_intervened" => "BedrockGuardrailIntervened",
            "content_filtered" => "BedrockContentFiltered",
            "tool_use" => "BedrockToolUseUnsupported",
            "malformed_model_output" => "BedrockMalformedModelOutput",
            "malformed_tool_use" => "BedrockMalformedToolUse",
            "model_context_window_exceeded" => "BedrockContextWindowExceeded",
            _ => "BedrockUnknownStopReason"
        };
        if (failureCode is not null)
        {
            return failureCode == "BedrockUnknownStopReason"
                ? Failure(request, ProviderExecutionOutcome.Uncertain, failureCode, usage, requestId)
                : Failure(request, ProviderExecutionOutcome.Failed, failureCode, usage, requestId, stopReason);
        }

        var message = response.Output?.Message;
        var output = message?.Role == ConversationRole.Assistant && message.Content is { } blocks
            ? string.Concat(blocks.Select(block => block.Text))
            : null;
        return string.IsNullOrEmpty(output) || output.Length > 4_194_304
            ? Failure(request, ProviderExecutionOutcome.Uncertain, "BedrockInvalidOutput", usage, requestId, stopReason)
            : new ProviderExecutionResponse(request.OperationId, ProviderId, ProviderExecutionOutcome.Completed,
                ProviderCost.Unknown, output: output, usage: usage, providerRequestId: requestId, stopReason: stopReason);
    }

    private ProviderExecutionResponse Failure(
        ProviderExecutionRequest request, ProviderExecutionOutcome outcome, string code,
        ProviderUsage? usage = null, string? requestId = null, string? stopReason = null) =>
        new(request.OperationId, ProviderId, outcome, ProviderCost.Unknown,
            errorCode: code, usage: usage, providerRequestId: requestId, stopReason: stopReason);

    private static long? NonNegative(int? tokens) => tokens >= 0 ? tokens : null;

    private static string? HashRequestId(string? requestId) =>
        requestId is { Length: > 0 and <= 256 } && !requestId.Any(char.IsControl)
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(requestId)))
            : null;
}
