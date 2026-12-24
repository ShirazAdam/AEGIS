using Aegis.Agents;
using Aegis.Providers;

namespace Aegis.UnitTests;

public sealed class LocalDeviceChecksTests
{
    [Fact]
    public async Task InventoryDoesNotInferAndExplicitCheckPublishesUsability()
    {
        var roster = ModelRoster.Create(new ModelRosterOptions
        {
            Roles = [new() { Name = "planner", Priority = ["winml/local"] }],
            Providers = [new()
            {
                Id = "winml", Kind = "WindowsMl", MaxOutputTokens = 8,
                Models = [new() { Id = "local", Roles = ["planner"], Devices = ["Npu", "Gpu", "Cpu"] }]
            }]
        });
        var runtime = new Runtime();
        var checks = new LocalDeviceChecks(roster, [runtime]);

        var inventory = await checks.RefreshAsync(false, CancellationToken.None);
        Assert.Equal(LocalDeviceStatus.Available, Assert.Single(Assert.Single(inventory).Devices).Status);
        var inference = await checks.RefreshAsync(true, CancellationToken.None);
        Assert.Equal([false, true], runtime.Calls);
        Assert.Equal(LocalDeviceStatus.Usable, Assert.Single(Assert.Single(inference).Devices).Status);
        Assert.Same(inference, checks.Snapshot);
    }

    private sealed class Runtime : ILocalDeviceRuntime
    {
        public string ProviderId => "winml";
        public List<bool> Calls { get; } = [];

        public ValueTask<IReadOnlyList<LocalDeviceCheck>> InspectAsync(ModelRosterModel model, bool infer, CancellationToken token)
        {
            Calls.Add(infer);
            return ValueTask.FromResult<IReadOnlyList<LocalDeviceCheck>>(
                [new(LocalComputeDevice.Cpu, "CPUExecutionProvider", infer ? LocalDeviceStatus.Usable : LocalDeviceStatus.Available, 0, null)]);
        }
    }
}
