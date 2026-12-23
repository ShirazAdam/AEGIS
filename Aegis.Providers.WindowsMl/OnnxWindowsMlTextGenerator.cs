using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.ML.OnnxRuntimeGenAI;

namespace Aegis.Providers.WindowsMl;

public sealed class OnnxWindowsMlTextGenerator : IWindowsMlTextGenerator, IDisposable
{
    private const int MaximumInputTokens = 2048;
    // Keep the packaged runtime loaded for the process so GenAI does not bind to Windows' older system DLL.
    private static readonly Lazy<nint> Runtime = new(() => NativeLibrary.Load("onnxruntime.dll", typeof(Config).Assembly,
        DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.UseDllDirectoryForDependencies));
    private readonly string _modelDirectory;
    private readonly string _template;
    private Model? _model;

    public OnnxWindowsMlTextGenerator(string modelDirectory)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362) ||
            RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64))
        {
            throw new PlatformNotSupportedException("Windows ML requires Windows build 18362 or later and an x64 or Arm64 process.");
        }

        if (!Path.IsPathFullyQualified(modelDirectory) || Path.GetPathRoot(modelDirectory) is not { Length: 3 } root ||
            new DriveInfo(root).DriveType != DriveType.Fixed ||
            !File.Exists(Path.Combine(modelDirectory, "genai_config.json")))
        {
            throw new ArgumentException("Use an existing, trusted ONNX GenAI model directory on a fixed local drive.", nameof(modelDirectory));
        }

        var template = new FileInfo(Path.Combine(modelDirectory, "chat_template.jinja"));
        if (!template.Exists || template.Length is < 1 or > 65_536)
        {
            throw new ArgumentException("The model directory must contain a trusted chat_template.jinja file of at most 64 KiB.", nameof(modelDirectory));
        }

        _modelDirectory = modelDirectory;
        _template = File.ReadAllText(template.FullName);
    }

    public WindowsMlGeneration Generate(IReadOnlyList<WindowsMlMessage> messages, int maxOutputTokens, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_model is null)
        {
            _ = Runtime.Value;
            using var configuration = new Config(_modelDirectory);
            configuration.ClearProviders();
            _model = new Model(configuration);
        }

        token.ThrowIfCancellationRequested();
        using var tokenizer = new Tokenizer(_model);
        var chat = JsonSerializer.Serialize(messages, JsonSerializerOptions.Web);
        var prompt = tokenizer.ApplyChatTemplate(_template, chat, string.Empty, add_generation_prompt: true);
        using var inputs = tokenizer.Encode(prompt);
        var inputTokens = inputs[0].Length;
        if (inputTokens is < 1 or > MaximumInputTokens)
        {
            throw new WindowsMlInputLimitException();
        }

        using var parameters = new GeneratorParams(_model);
        parameters.SetSearchOption("max_length", inputTokens + maxOutputTokens);
        using var generator = new Generator(_model, parameters);
        generator.AppendTokenSequences(inputs);
        for (var generated = 0; generated < maxOutputTokens && !generator.IsDone(); generated++)
        {
            token.ThrowIfCancellationRequested();
            generator.GenerateNextToken();
        }

        token.ThrowIfCancellationRequested();
        var output = generator.GetSequence(0)[inputTokens..];
        return new WindowsMlGeneration(tokenizer.Decode(output), inputTokens, output.Length);
    }

    public void Dispose() => _model?.Dispose();
}
