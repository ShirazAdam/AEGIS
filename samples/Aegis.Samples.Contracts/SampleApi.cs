using System.Net.Http.Json;

namespace Aegis.Samples.Contracts;

public sealed record PromptRequest(string Role, string Prompt, string Classification);
public sealed record PromptReply(string Text, string Provider, string Model, bool HistoryRecorded);
public sealed record HistoryTurn(string Role, string Text, string Provider, string Model);
public sealed record ModelRoute(string Provider, string Model, string MaximumClassification);
public sealed record RoleRoutes(string Role, ModelRoute[] Priority);

public sealed class SampleApi(HttpClient client)
{
    public Task<RoleRoutes[]> RolesAsync(CancellationToken token = default) =>
        ReadAsync<RoleRoutes[]>("models", token);

    public Task<HistoryTurn[]> HistoryAsync(CancellationToken token = default) =>
        ReadAsync<HistoryTurn[]>("history", token);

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
