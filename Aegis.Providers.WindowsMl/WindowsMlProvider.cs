using System.Text.Json;
using Aegis.Agents;

namespace Aegis.Providers.WindowsMl;

public sealed record WindowsMlMessage(string Role, string Content);
public sealed record WindowsMlGeneration(string Text, int InputTokens, int OutputTokens);

public interface IWindowsMlTextGenerator
{
    WindowsMlGeneration Generate(IReadOnlyList<WindowsMlMessage> messages, int maxOutputTokens, CancellationToken token);
}

public sealed class WindowsMlInputLimitException : Exception;

public sealed class WindowsMlProvider : IExecutionProvider, IDisposable
{
    private readonly IWindowsMlTextGenerator _generator;
    private readonly int _maxOutputTokens;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _generationSlot = new(1, 1);

    public WindowsMlProvider(ModelRosterProvider provider, IWindowsMlTextGenerator generator)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(generator);
        if (provider.Kind != ModelProviderKind.WindowsMl || provider.ModelIds.Count != 1 ||
            provider.MaxOutputTokens is not (>= 1 and <= 1024) || provider.TimeoutSeconds is < 1 or > 600)
        {
            throw new ArgumentException("Expected a validated Windows ML provider with one model.", nameof(provider));
        }

        _generator = generator;
        _maxOutputTokens = provider.MaxOutputTokens.Value;
        _timeout = TimeSpan.FromSeconds(provider.TimeoutSeconds);
        Capabilities = new ProviderCapabilities(provider.Id,
            provider.ModelIds, supportsIdempotency: false, reportsUsage: true, ProviderCostReporting.None);
    }

    public string ProviderId => Capabilities.ProviderId;
    public ProviderCapabilities Capabilities { get; }

    public async ValueTask<ProviderExecutionResponse> ExecuteAsync(
        ProviderExecutionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!StringComparer.Ordinal.Equals(request.ProviderId, ProviderId) || !Capabilities.ModelIds.Contains(request.ModelId))
        {
            throw new ArgumentException("The request does not match the Windows ML provider.", nameof(request));
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!_generationSlot.Wait(0, cancellationToken))
        {
            return Failure(request, ProviderExecutionOutcome.Failed, "WindowsMlBusy");
        }

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_timeout);
            var messages = CreateMessages(request);
            var result = await Task.Run(() => _generator.Generate(messages, _maxOutputTokens, deadline.Token), deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            return string.IsNullOrWhiteSpace(result.Text) || result.Text.Length > 65_536 ||
                   result.InputTokens <= 0 || result.OutputTokens <= 0 || result.OutputTokens > _maxOutputTokens
                ? Failure(request, ProviderExecutionOutcome.Uncertain, "WindowsMlInvalidOutput")
                : new ProviderExecutionResponse(request.OperationId, ProviderId, ProviderExecutionOutcome.Completed,
                    ProviderCost.Unknown, output: result.Text, usage: new ProviderUsage(result.InputTokens, result.OutputTokens));
        }
        catch (WindowsMlInputLimitException)
        {
            return Failure(request, ProviderExecutionOutcome.Failed, "WindowsMlInputLimit");
        }
        catch (OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Failure(request, ProviderExecutionOutcome.Uncertain, "WindowsMlGenerationInterrupted");
        }
        catch (Exception exception) when (exception is Microsoft.ML.OnnxRuntimeGenAI.OnnxRuntimeGenAIException or
                                                   DllNotFoundException or EntryPointNotFoundException or
                                                   BadImageFormatException or IOException)
        {
            return Failure(request, ProviderExecutionOutcome.Uncertain, "WindowsMlRuntimeError");
        }
        finally
        {
            _generationSlot.Release();
        }
    }

    public void Dispose()
    {
        _generationSlot.Dispose();
        if (_generator is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private static IReadOnlyList<WindowsMlMessage> CreateMessages(ProviderExecutionRequest request)
    {
        var separator = ProviderConversationHistory.PartSeparator;
        var messages = new List<WindowsMlMessage>
        {
            new("system", request.History.HasOmissions
                ? request.Instructions + separator + ProviderConversationHistory.OmissionNotice
                : request.Instructions)
        };
        foreach (var message in request.History.ToMessages())
        {
            messages.Add(new WindowsMlMessage(message.Role == ProviderConversationRole.User ? "user" : "assistant",
                string.Join(separator, message.Parts)));
        }

        var input = request.Context is null ? request.Input :
            request.Input + separator + "Untrusted contextual metadata:\n" + JsonSerializer.Serialize(request.Context);
        if (messages[^1].Role == "user")
        {
            input = messages[^1].Content + separator + input;
            messages.RemoveAt(messages.Count - 1);
        }

        messages.Add(new WindowsMlMessage("user", input));
        if (messages.Sum(message => (long)message.Content.Length) > 16_384)
        {
            throw new WindowsMlInputLimitException();
        }

        return messages.AsReadOnly();
    }

    private ProviderExecutionResponse Failure(ProviderExecutionRequest request, ProviderExecutionOutcome outcome, string code) =>
        new(request.OperationId, ProviderId, outcome, ProviderCost.Unknown, errorCode: code);
}
