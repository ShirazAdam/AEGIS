using System.Net;
using System.Text;
using System.Text.Json;
using Aegis.Agents;
using Aegis.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Aegis.UnitTests;

public sealed class FoundryLocalDeviceProviderTests
{
    [Fact]
    public async Task FallsBackOnLoadFailureAndReportsServingVariant()
    {
        var handler = new Handler(failGpuLoad: true, failCompletion: false);
        await using var services = Compose(handler);
        var result = await services.GetRequiredService<IExecutionProvider>().ExecuteAsync(Request());

        Assert.Equal(ProviderExecutionOutcome.Completed, result.Outcome);
        Assert.Equal(new LocalExecutionDevice(LocalComputeDevice.Cpu, "CPUExecutionProvider", "Phi-generic-cpu:2"),
            result.LocalDevice);
        Assert.Equal(["/models/load/Phi-trtrtx-gpu:2", "/models/load/Phi-generic-cpu:2", "/v1/chat/completions"],
            handler.Paths);
        Assert.Equal("Phi-generic-cpu:2", handler.CompletionModel);
    }

    [Theory]
    [InlineData(null, "Phi-trtrtx-gpu:2")]
    [InlineData(LocalComputeDevice.Cpu, "Phi-generic-cpu:2")]
    public async Task StopsAfterAmbiguousCompletionAndHonoursPreferredDevice(LocalComputeDevice? preferred, string variant)
    {
        var handler = new Handler(failGpuLoad: false, failCompletion: true);
        await using var services = Compose(handler);
        var result = await services.GetRequiredService<IExecutionProvider>().ExecuteAsync(Request() with { PreferredDevice = preferred });

        Assert.Equal(ProviderExecutionOutcome.Uncertain, result.Outcome);
        Assert.Null(result.LocalDevice);
        Assert.Equal([$"/models/load/{variant}", "/v1/chat/completions"], handler.Paths);
    }

    private static ProviderExecutionRequest Request() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        "foundry-local", "phi", "test", AegisAgentRole.Conversation, "Give a short answer.", "Hello");

    private static ServiceProvider Compose(Handler handler)
    {
        const string provider = "Aegis:ModelRoster:Providers:0:";
        const string model = provider + "Models:0:";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [provider + "Id"] = "foundry-local",
            [provider + "Kind"] = "Local",
            [provider + "AuthMode"] = "None",
            [provider + "Endpoint"] = "http://127.0.0.1:9876/v1/chat/completions",
            [model + "Id"] = "phi",
            [model + "Roles:0"] = "planner",
            [model + "Devices:0"] = "Gpu",
            [model + "Devices:1"] = "Cpu",
            [model + "DeviceModelIds:Gpu"] = "Phi-trtrtx-gpu:2",
            [model + "DeviceModelIds:Cpu"] = "Phi-generic-cpu:2",
            ["Aegis:ModelRoster:Roles:0:Name"] = "planner",
            ["Aegis:ModelRoster:Roles:0:Priority:0"] = "foundry-local/phi"
        }).Build();
        var services = new ServiceCollection();
        services.AddAegisModelRoster(configuration);
        services.AddHttpClient(ModelRosterServiceCollectionExtensions.HttpClientName("foundry-local"))
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        return services.BuildServiceProvider();
    }

    private sealed class Handler(bool failGpuLoad, bool failCompletion) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public string? CompletionModel { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Get)
            {
                return new(failGpuLoad && Paths[^1].Contains("-gpu:", StringComparison.Ordinal)
                    ? HttpStatusCode.InternalServerError : HttpStatusCode.OK);
            }

            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            CompletionModel = body.RootElement.GetProperty("model").GetString();
            return new(failCompletion ? HttpStatusCode.InternalServerError : HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"Hello"}}]}""",
                    Encoding.UTF8, "application/json")
            };
        }
    }
}
