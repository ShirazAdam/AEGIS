using System.Net.Http.Json;

namespace Aegis.Samples.Contracts;

public sealed record PromptRequest(string Role, string Prompt, string Classification, string? PreferredDevice = null);
public sealed record PromptReply(string Text, string Provider, string Model, bool HistoryRecorded,
    string? Device = null, string? ExecutionProvider = null);
public sealed record HistoryTurn(string Role, string Text, string Provider, string Model);
public sealed record ModelRoute(string Provider, string Model, string MaximumClassification);
public sealed record RoleRoutes(string Role, ModelRoute[] Priority);
public sealed record DeviceCapability(string Device, string Status, string? ExecutionProvider, long LatencyMilliseconds, string? Reason)
{
    public string Display => $"{Status}" + (ExecutionProvider is null ? "" : $" ({ExecutionProvider})") +
        (Reason is null ? "" : $": {Reason}");
}

public sealed record LocalModelCapabilities(string Provider, string Model, DeviceCapability[] Devices)
{
    public string Cpu => Display("Cpu");
    public string Gpu => Display("Gpu");
    public string Npu => Display("Npu");
    private string Display(string device) =>
        string.Join("; ", Devices.Where(item => item.Device == device).Select(item => item.Display));
}

public sealed class SampleApi(HttpClient client)
{
    public Task<RoleRoutes[]> RolesAsync(CancellationToken token = default) =>
        ReadAsync<RoleRoutes[]>("models", token);

    public Task<HistoryTurn[]> HistoryAsync(CancellationToken token = default) =>
        ReadAsync<HistoryTurn[]>("history", token);

    public Task<LocalModelCapabilities[]> LocalModelsAsync(CancellationToken token = default) =>
        ReadAsync<LocalModelCapabilities[]>("local-models", token);

    public async Task<LocalModelCapabilities[]> CheckDevicesAsync(CancellationToken token = default)
    {
        using var response = await client.PostAsync("local-models/check", null, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<LocalModelCapabilities[]>(token)
            ?? throw new InvalidOperationException("The sample API returned no device check results.");
    }

    public async Task<PromptReply> SendAsync(PromptRequest prompt, CancellationToken token = default)
    {
        using var response = await client.PostAsJsonAsync("prompt", prompt, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<PromptReply>(token)
            ?? throw new InvalidOperationException("The sample API returned no reply.");
    }

    private async Task<T> ReadAsync<T>(string path, CancellationToken token) where T : class =>
        await client.GetFromJsonAsync<T>(path, token)
        ?? throw new InvalidOperationException("The sample API returned no data.");
}
