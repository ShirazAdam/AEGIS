using Aegis.Agents;

namespace Aegis.Providers;

public static class LocalDeviceRouting
{
    public const string UnavailableErrorCode = "LocalDeviceUnavailable";

    public static IEnumerable<LocalComputeDevice> InOrder(IReadOnlyList<LocalComputeDevice> devices,
        LocalComputeDevice? preferred)
    {
        if (preferred is { } device && devices.Contains(device))
        {
            yield return device;
        }

        foreach (var candidate in devices)
        {
            if (candidate != preferred)
            {
                yield return candidate;
            }
        }
    }

    public static ProviderExecutionResponse Unavailable(ProviderExecutionRequest request) =>
        new(request.OperationId, request.ProviderId, ProviderExecutionOutcome.Rejected,
            ProviderCost.Unknown, errorCode: UnavailableErrorCode);
}
