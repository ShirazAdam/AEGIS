using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Aegis.Agents;

namespace Aegis.Providers;

internal sealed class FoundryLocalDeviceProvider(
    ModelRosterProvider settings, OpenAiCompatibleProvider adapter, HttpClient client) : IExecutionProvider, ILocalDeviceRuntime
{
    private readonly Uri _catalogue = new(settings.Endpoint!, "/v1/models");
    private const string ProbeInstruction = "You are a local device health probe.";
    private const string ProbePrompt = "Reply with OK.";

    public string ProviderId => adapter.ProviderId;
    public ProviderCapabilities Capabilities => adapter.Capabilities;

    public async ValueTask<ProviderExecutionResponse> ExecuteAsync(
        ProviderExecutionRequest request, CancellationToken cancellationToken = default)
    {
        var model = settings.Models.Single(item => item.ModelId == request.ModelId);
        if (model.DeviceModelIds.Count == 0)
        {
            return await adapter.ExecuteAsync(request, cancellationToken);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        foreach (var device in LocalDeviceRouting.InOrder(model.Devices, request.PreferredDevice))
        {
            var target = Target(model, device);
            string? loadFailure;
            try
            {
                loadFailure = await LoadAsync(target.ModelVariant!, deadline.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return LocalDeviceRouting.Unavailable(request);
            }

            if (loadFailure is null)
            {
                var response = await adapter.ExecuteModelAsync(request, target.ModelVariant!, null, deadline.Token);
                return response with { LocalDevice = response.Outcome == ProviderExecutionOutcome.Completed ? target : null };
            }
        }

        return LocalDeviceRouting.Unavailable(request);
    }

    public async ValueTask<IReadOnlyList<LocalDeviceCheck>> InspectAsync(ModelRosterModel model, bool infer, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        HashSet<string> ids;
        try
        {
            using var catalogue = await client.GetFromJsonAsync<JsonDocument>(_catalogue, deadline.Token);
            ids = catalogue?.RootElement.GetProperty("data").EnumerateArray()
                .Select(item => item.GetProperty("id").GetString()).OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? throw new JsonException("The catalogue was empty.");
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException ||
            exception is OperationCanceledException && !token.IsCancellationRequested)
        {
            return Enum.GetValues<LocalComputeDevice>().Select(device => new LocalDeviceCheck(device, null,
                LocalDeviceStatus.Failed, 0, "FoundryLocalCatalogueUnavailable")).ToArray();
        }

        var checks = new List<LocalDeviceCheck>();
        foreach (var device in Enum.GetValues<LocalComputeDevice>())
        {
            if (!model.DeviceModelIds.TryGetValue(device, out var variant) || !ids.Contains(variant))
            {
                checks.Add(new(device, null, LocalDeviceStatus.Unavailable, 0, "FoundryLocalVariantNotAdvertised"));
                continue;
            }

            var target = Target(model, device);
            if (!infer)
            {
                checks.Add(new(device, target.ExecutionProvider, LocalDeviceStatus.Available, 0, null));
                continue;
            }

            var start = Stopwatch.GetTimestamp();
            string? reason;
            try
            {
                reason = await LoadAsync(variant, deadline.Token);
                if (reason is null)
                {
                    var request = new ProviderExecutionRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                        ProviderId, model.ModelId, "device-probe", AegisAgentRole.Conversation, ProbeInstruction, ProbePrompt);
                    var response = await adapter.ExecuteModelAsync(request, variant, 8, deadline.Token);
                    reason = response.Outcome == ProviderExecutionOutcome.Completed && response.Usage?.OutputTokens is > 0
                        ? null : response.ErrorCode ?? "FoundryLocalNoGeneratedTokens";
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidDataException or
                InvalidOperationException or KeyNotFoundException ||
                exception is OperationCanceledException && !token.IsCancellationRequested)
            {
                reason = "FoundryLocalProbeInterrupted";
            }

            checks.Add(new(device, target.ExecutionProvider, reason is null ? LocalDeviceStatus.Usable : LocalDeviceStatus.Failed,
                (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds, reason));
        }

        return checks;
    }

    private async Task<string?> LoadAsync(string variant, CancellationToken token)
    {
        // The daemon's load operation does not submit a completion; its failure is safe to fall back from.
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(settings.Endpoint!, $"/models/load/{variant}"));
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            return response.IsSuccessStatusCode ? null : $"FoundryLocalLoadHttp{(int)response.StatusCode}";
        }
        catch (HttpRequestException)
        {
            return "FoundryLocalLoadUnreachable";
        }
    }

    private static LocalExecutionDevice Target(ModelRosterModel model, LocalComputeDevice device)
    {
        var variant = model.DeviceModelIds[device];
        var ep = variant.Contains("-openvino-", StringComparison.OrdinalIgnoreCase) ? "OpenVINOExecutionProvider"
            : variant.Contains("-trtrtx-", StringComparison.OrdinalIgnoreCase) ? "NvTensorRtRtxExecutionProvider"
            : variant.Contains("-qnn-", StringComparison.OrdinalIgnoreCase) ? "QNNExecutionProvider"
            : variant.Contains("-vitisai-", StringComparison.OrdinalIgnoreCase) ? "VitisAIExecutionProvider"
            : variant.Contains("-generic-cpu", StringComparison.OrdinalIgnoreCase) ? "CPUExecutionProvider"
            : null;
        return new(device, ep, variant);
    }
}
