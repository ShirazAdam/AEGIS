using Aegis.Agents;

namespace Aegis.Providers;

public enum LocalDeviceStatus { Unavailable, Available, Usable, Failed }

public sealed record LocalDeviceCheck(LocalComputeDevice Device, string? ExecutionProvider, LocalDeviceStatus Status,
    long LatencyMilliseconds, string? Reason);

public interface ILocalDeviceRuntime
{
    string ProviderId { get; }
    ValueTask<IReadOnlyList<LocalDeviceCheck>> InspectAsync(ModelRosterModel model, bool infer, CancellationToken token);
}
