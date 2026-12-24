using System.Text.Json;
using System.Diagnostics;
using Aegis.Agents;
using Microsoft.Extensions.Configuration;

namespace Aegis.Providers.WindowsMl;

public sealed record WindowsMlMessage(string Role, string Content);
public sealed record WindowsMlGeneration(string Text, int InputTokens, int OutputTokens);

public interface IWindowsMlTextGenerator
{
    WindowsMlGeneration Generate(IReadOnlyList<WindowsMlMessage> messages, int maxOutputTokens, CancellationToken token);
}

public sealed class WindowsMlInputLimitException : Exception;
public sealed class WindowsMlDeviceLoadException(Exception cause) : Exception("The local model could not load on the selected device.", cause);

public sealed class WindowsMlProvider : IExecutionProvider, ILocalDeviceRuntime, IDisposable
{
    private readonly Func<LocalExecutionDevice, IWindowsMlTextGenerator> _factory;
    private readonly IWindowsMlDeviceCatalogue? _catalogue;
    private readonly Lazy<Task>? _registerInstalledProviders;
    private readonly Dictionary<LocalExecutionDevice, IWindowsMlTextGenerator> _generators = [];
    private static readonly LocalExecutionDevice Cpu = new(LocalComputeDevice.Cpu, "CPUExecutionProvider");
    private readonly IReadOnlyList<LocalComputeDevice> _devices;
    private readonly int _maxOutputTokens;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _generationSlot = new(1, 1);

    public WindowsMlProvider(ModelRosterProvider provider, IWindowsMlTextGenerator generator)
        : this(provider, _ => generator, null)
    {
        ArgumentNullException.ThrowIfNull(generator);
        _generators.Add(Cpu, generator);
    }

    public WindowsMlProvider(ModelRosterProvider provider, Func<LocalExecutionDevice, IWindowsMlTextGenerator> factory,
        IWindowsMlDeviceCatalogue? catalogue, bool registerInstalledProviders = false)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(factory);
        if (provider.Kind != ModelProviderKind.WindowsMl || provider.ModelIds.Count != 1 ||
            provider.MaxOutputTokens is not (>= 1 and <= 1024) || provider.TimeoutSeconds is < 1 or > 600)
        {
            throw new ArgumentException("Expected a validated Windows ML provider with one model.", nameof(provider));
        }

        _factory = factory;
        _catalogue = catalogue;
        if (registerInstalledProviders)
        {
            _registerInstalledProviders = new(() => WindowsMlDeviceCatalogue.RegisterAsync(allowDownloads: false));
        }
        _devices = provider.Models.SingleOrDefault()?.Devices is { Count: > 0 } devices ? devices : [LocalComputeDevice.Cpu];
        _maxOutputTokens = provider.MaxOutputTokens.Value;
        _timeout = TimeSpan.FromSeconds(provider.TimeoutSeconds);
        Capabilities = new ProviderCapabilities(provider.Id,
            provider.ModelIds, supportsIdempotency: false, reportsUsage: true, ProviderCostReporting.None);
    }

    public string ProviderId => Capabilities.ProviderId;
    public ProviderCapabilities Capabilities { get; }

    public static WindowsMlProvider FromConfiguration(ModelRosterProvider provider, IConfiguration configuration,
        string? directoryOverride = null)
    {
        var key = $"Aegis:WindowsMl:{provider.Id}:ModelDirectory";
        var directory = directoryOverride ?? configuration[key];
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ModelRosterValidationException($"Set {key} before enabling Windows ML.");
        }

        return new WindowsMlProvider(provider, device => new OnnxWindowsMlTextGenerator(directory, device),
            new WindowsMlDeviceCatalogue(), configuration.GetValue<bool>("Aegis:WindowsMl:RegisterInstalledExecutionProviders"));
    }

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
            var targets = await EnumerateDevicesAsync(true, deadline.Token);
            foreach (var device in LocalDeviceRouting.InOrder(_devices, request.PreferredDevice))
            {
                foreach (var target in targets.Where(target => target.Device == device))
                {
                    try
                    {
                        var result = await GenerateAsync(target, messages, _maxOutputTokens, deadline.Token);
                        deadline.Token.ThrowIfCancellationRequested();
                        return string.IsNullOrWhiteSpace(result.Text) || result.Text.Length > 65_536 ||
                               result.InputTokens <= 0 || result.OutputTokens <= 0 || result.OutputTokens > _maxOutputTokens
                            ? Failure(request, ProviderExecutionOutcome.Uncertain, "WindowsMlInvalidOutput")
                            : new ProviderExecutionResponse(request.OperationId, ProviderId, ProviderExecutionOutcome.Completed,
                                ProviderCost.Unknown, output: result.Text, usage: new ProviderUsage(result.InputTokens, result.OutputTokens))
                            { LocalDevice = target };
                    }
                    catch (WindowsMlDeviceLoadException)
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                    }
                }
            }

            return LocalDeviceRouting.Unavailable(request);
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
        catch (Exception exception) when (IsRuntimeFailure(exception))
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
        foreach (var disposable in _generators.Values.OfType<IDisposable>().Distinct())
        {
            disposable.Dispose();
        }
    }

    public async ValueTask<IReadOnlyList<LocalDeviceCheck>> InspectAsync(ModelRosterModel model, bool infer, CancellationToken token)
    {
        IReadOnlyList<LocalExecutionDevice> targets;
        try
        {
            targets = await EnumerateDevicesAsync(infer, token);
        }
        catch (Exception exception) when (IsRuntimeFailure(exception))
        {
            return Enum.GetValues<LocalComputeDevice>().Select(device => new LocalDeviceCheck(device, null,
                LocalDeviceStatus.Failed, 0, "WindowsMlCatalogueUnavailable")).ToArray();
        }
        var checks = new List<LocalDeviceCheck>();
        foreach (var device in Enum.GetValues<LocalComputeDevice>())
        {
            var candidates = targets.Where(target => target.Device == device).ToArray();
            if (candidates.Length == 0 || !model.Devices.Contains(device))
            {
                checks.Add(new(device, candidates.FirstOrDefault()?.ExecutionProvider, LocalDeviceStatus.Unavailable, 0,
                    candidates.Length == 0 ? "WindowsMlNoRegisteredExecutionProvider" : "DeviceNotConfigured"));
                continue;
            }

            foreach (var target in candidates)
            {
                if (!infer)
                {
                    checks.Add(new(device, target.ExecutionProvider, LocalDeviceStatus.Available, 0, null));
                    continue;
                }

                var start = Stopwatch.GetTimestamp();
                string? reason;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(_timeout);
                try
                {
                    await _generationSlot.WaitAsync(deadline.Token);
                    try
                    {
                        var result = await GenerateAsync(target, [new("user", "Reply with OK.")], 8, deadline.Token);
                        reason = result.OutputTokens is > 0 and <= 8 ? null : "WindowsMlNoGeneratedTokens";
                    }
                    finally
                    {
                        _generationSlot.Release();
                    }
                }
                catch (WindowsMlDeviceLoadException)
                {
                    reason = "WindowsMlModelLoadFailed";
                }
                catch (Exception exception) when (IsRuntimeFailure(exception) ||
                    exception is OperationCanceledException && !token.IsCancellationRequested)
                {
                    reason = "WindowsMlInferenceFailed";
                }

                checks.Add(new(device, target.ExecutionProvider, reason is null ? LocalDeviceStatus.Usable : LocalDeviceStatus.Failed,
                    (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds, reason));
            }
        }

        return checks;
    }

    private async ValueTask<IReadOnlyList<LocalExecutionDevice>> EnumerateDevicesAsync(bool register, CancellationToken token)
    {
        if (register && _registerInstalledProviders is { } registration)
        {
            await registration.Value.WaitAsync(token);
        }

        return _catalogue?.Enumerate() ?? [Cpu];
    }

    private Task<WindowsMlGeneration> GenerateAsync(LocalExecutionDevice device, IReadOnlyList<WindowsMlMessage> messages,
        int maxOutputTokens, CancellationToken token) => Task.Run(() =>
    {
        if (!_generators.TryGetValue(device, out var generator))
        {
            try
            {
                generator = _factory(device);
                _generators.Add(device, generator);
            }
            catch (Exception exception) when (exception is ArgumentException or PlatformNotSupportedException || IsRuntimeFailure(exception))
            {
                throw new WindowsMlDeviceLoadException(exception);
            }
        }

        return generator.Generate(messages, maxOutputTokens, token);
    }, token);

    internal static bool IsRuntimeFailure(Exception exception) => exception is
        Microsoft.ML.OnnxRuntimeGenAI.OnnxRuntimeGenAIException or Microsoft.ML.OnnxRuntime.OnnxRuntimeException or
        DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or IOException or
        TypeInitializationException or System.Runtime.InteropServices.COMException;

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
