using Aegis.Agents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aegis.Providers;

public enum LocalDeviceStatus { Unavailable, Available, Usable, Failed }

public sealed record LocalDeviceCheck(LocalComputeDevice Device, string? ExecutionProvider, LocalDeviceStatus Status,
    long LatencyMilliseconds, string? Reason);

public interface ILocalDeviceRuntime
{
    string ProviderId { get; }
    ValueTask<IReadOnlyList<LocalDeviceCheck>> InspectAsync(ModelRosterModel model, bool infer, CancellationToken token);
}

public sealed record LocalModelDeviceReport(string ProviderId, string ModelId, IReadOnlyList<LocalDeviceCheck> Devices);

public sealed class LocalDeviceChecks(ModelRoster roster, IEnumerable<ILocalDeviceRuntime> runtimes)
{
    private readonly SemaphoreSlim _slot = new(1);
    private IReadOnlyList<LocalModelDeviceReport> _snapshot = [];

    public IReadOnlyList<LocalModelDeviceReport> Snapshot => Volatile.Read(ref _snapshot);

    public async Task<IReadOnlyList<LocalModelDeviceReport>> RefreshAsync(bool infer, CancellationToken token)
    {
        await _slot.WaitAsync(token);
        try
        {
            var results = new List<LocalModelDeviceReport>();
            var byId = runtimes.ToDictionary(runtime => runtime.ProviderId, StringComparer.Ordinal);
            foreach (var model in roster.Models.Where(model => model.Devices.Count != 0))
            {
                token.ThrowIfCancellationRequested();
                var devices = byId.TryGetValue(model.ProviderId, out var runtime)
                    ? await runtime.InspectAsync(model, infer, token)
                    : Unreported();
                results.Add(new(model.ProviderId, model.ModelId, devices));
            }

            var snapshot = results.AsReadOnly();
            Volatile.Write(ref _snapshot, snapshot);
            return snapshot;
        }
        finally
        {
            _slot.Release();
        }
        }

        internal static IReadOnlyList<LocalDeviceCheck> Unreported() =>
            Enum.GetValues<LocalComputeDevice>().Select(device => new LocalDeviceCheck(device, null,
                LocalDeviceStatus.Unavailable, 0, "DeviceNotReportedByProvider")).ToArray();
}

public static class LocalDeviceCheckHosting
{
    public static void AddAegisLocalDeviceChecks(this IServiceCollection services)
    {
        services.TryAddSingleton<LocalDeviceChecks>();
        services.AddHostedService(provider => new StartupLocalDeviceInventory(
            provider.GetRequiredService<LocalDeviceChecks>(),
            provider.GetRequiredService<ILogger<StartupLocalDeviceInventory>>()));
    }

    private sealed class StartupLocalDeviceInventory(LocalDeviceChecks checks, ILogger<StartupLocalDeviceInventory> logger) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            var reports = await checks.RefreshAsync(false, stoppingToken);
            foreach (var report in reports)
            foreach (var device in report.Devices)
            {
                logger.LogInformation("Local model {Provider}/{Model}: {Device} {ExecutionProvider} {Status} {LatencyMs} ms ({Reason})",
                    report.ProviderId, report.ModelId, device.Device, device.ExecutionProvider, device.Status,
                    device.LatencyMilliseconds, device.Reason);
            }
        }
    }
}
