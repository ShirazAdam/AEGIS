using System.Net;
using System.Net.Http.Json;
using Aegis.Samples.AspNet;
using Aegis.Samples.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Aegis.Samples.Tests;

public sealed class SampleApiTests
{
    [Fact]
    public async Task OfflineHostRoutesTwoRolesAndRecordsProviderNeutralHistory()
    {
        await using var host = new WebApplicationFactory<SampleHost>();
        using var client = host.CreateClient();
        var api = new SampleApi(client);

        var roles = await api.RolesAsync();
        Assert.Equal(["planner", "writer"], roles.Select(route => route.Role));
        Assert.All(roles, role => Assert.Equal(new ModelRoute("echo", "offline", "Restricted"), Assert.Single(role.Priority)));
        Assert.Empty(await api.HistoryAsync());
        Assert.Empty(await api.LocalModelsAsync());
        Assert.Empty(await api.CheckDevicesAsync());

        var first = await api.SendAsync(new PromptRequest("planner", "First prompt", "Public"));
        Assert.Equal(new PromptReply("Offline echo (2 messages): First prompt", "echo", "offline", true), first);
        var second = await api.SendAsync(new PromptRequest("writer", "Second prompt", "Public"));
        Assert.Equal(new PromptReply("Offline echo (4 messages): Second prompt", "echo", "offline", true), second);
        var history = await api.HistoryAsync();
        Assert.Equal([
            new HistoryTurn("User", "First prompt", "echo", "offline"),
            new HistoryTurn("Assistant", first.Text, "echo", "offline"),
            new HistoryTurn("User", "Second prompt", "echo", "offline"),
            new HistoryTurn("Assistant", second.Text, "echo", "offline")
        ], history);
    }

    [Fact]
    public async Task HostRejectsNonLocalHostHeaderAndUnknownRoles()
    {
        await using var host = new WebApplicationFactory<SampleHost>();
        using var client = host.CreateClient();
        using var rebinding = new HttpRequestMessage(HttpMethod.Get, "history");
        rebinding.Headers.Host = "not-local.example.test";
        using var hostResponse = await client.SendAsync(rebinding);
        using var roleResponse = await client.PostAsJsonAsync("prompt", new PromptRequest("unconfigured", "Example", "Public"));
        using var deviceResponse = await client.PostAsJsonAsync("prompt", new PromptRequest("planner", "Example", "Public", "1"));

        Assert.Equal(HttpStatusCode.BadRequest, hostResponse.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, roleResponse.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, deviceResponse.StatusCode);
        Assert.Empty(await new SampleApi(client).HistoryAsync());
    }
}
