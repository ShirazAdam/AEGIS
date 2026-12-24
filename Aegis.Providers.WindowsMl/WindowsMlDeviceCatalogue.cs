using Aegis.Agents;
using Microsoft.ML.OnnxRuntime;
using Microsoft.Windows.AI.MachineLearning;

namespace Aegis.Providers.WindowsMl;

public interface IWindowsMlDeviceCatalogue
{
    IReadOnlyList<LocalExecutionDevice> Enumerate();
}

public sealed class WindowsMlDeviceCatalogue : IWindowsMlDeviceCatalogue
{
    private static readonly IReadOnlyDictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["CPUExecutionProvider"] = "CPU",
        ["DmlExecutionProvider"] = "DML",
        ["OpenVINOExecutionProvider"] = "OpenVINO",
        ["QNNExecutionProvider"] = "QNN",
        ["VitisAIExecutionProvider"] = "VitisAI",
        ["NvTensorRtRtxExecutionProvider"] = "NvTensorRtRtx",
        ["RyzenAIExecutionProvider"] = "RyzenAI"
    };

    internal static string GenAiName(string executionProvider) => Aliases[executionProvider];

    public IReadOnlyList<LocalExecutionDevice> Enumerate()
    {
        OnnxWindowsMlTextGenerator.EnsureRuntimeLoaded();
        return OrtEnv.Instance().GetEpDevices()
            .Where(device => Aliases.ContainsKey(device.EpName))
            .Select(device => new LocalExecutionDevice(device.HardwareDevice.Type switch
            {
                OrtHardwareDeviceType.GPU => LocalComputeDevice.Gpu,
                OrtHardwareDeviceType.NPU => LocalComputeDevice.Npu,
                _ => LocalComputeDevice.Cpu
            }, device.EpName))
            .Where(device => device.Device != LocalComputeDevice.Cpu || device.ExecutionProvider == "CPUExecutionProvider")
            .Distinct().ToArray();
    }

    public static async Task RegisterAsync(bool allowDownloads, CancellationToken token = default)
    {
        OnnxWindowsMlTextGenerator.EnsureRuntimeLoaded();
        var catalogue = ExecutionProviderCatalog.GetDefault();
        if (allowDownloads)
        {
            await catalogue.EnsureAndRegisterCertifiedAsync().AsTask(token);
        }
        else
        {
            await catalogue.RegisterCertifiedAsync().AsTask(token);
        }
    }
}
