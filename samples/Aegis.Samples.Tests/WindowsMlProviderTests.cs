using Aegis.Agents;
using Aegis.Providers;
using Aegis.Providers.WindowsMl;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.ML.OnnxRuntimeGenAI;

namespace Aegis.Samples.Tests;

public sealed class WindowsMlProviderTests
{
    [Fact]
    public async Task ConfiguredInProcessProviderReceivesAlternatingHistoryAndReportsUsage()
    {
        var fake = new RecordingGenerator((_, _) => new WindowsMlGeneration("Local answer", 42, 3));
        using var services = Compose(fake);
        var provider = Assert.Single(services.GetServices<IExecutionProvider>());
        var history = new ProviderConversationHistory([
            new(ProviderConversationRole.User, "Previous question"),
            new(ProviderConversationRole.Assistant, "Previous answer"),
            new(ProviderConversationRole.User, "Follow-up")
        ], omittedTurnCount: 2);
        var request = Request(history: history);

        var response = await provider.ExecuteAsync(request);

        Assert.Equal(ProviderExecutionOutcome.Completed, response.Outcome);
        Assert.Equal(request.OperationId, response.OperationId);
        Assert.Equal("Local answer", response.Output);
        Assert.Equal(new ProviderUsage(42, 3), response.Usage);
        Assert.Equal(64, fake.OutputLimit);
        Assert.Equal([
            new WindowsMlMessage("system", "Sample instructions\n\n" + ProviderConversationHistory.OmissionNotice),
            new WindowsMlMessage("user", "Previous question"),
            new WindowsMlMessage("assistant", "Previous answer"),
            new WindowsMlMessage("user", "Follow-up\n\nCurrent question")
        ], fake.Messages);
    }

    [Fact]
    public async Task OversizedPromptIsRejectedBeforeLocalGeneration()
    {
        var fake = new RecordingGenerator((_, _) => throw new InvalidOperationException("Unexpected dispatch."));
        using var services = Compose(fake);

        var result = await services.GetRequiredService<IExecutionProvider>().ExecuteAsync(Request(new string('x', 16_384)));

        Assert.Equal(ProviderExecutionOutcome.Failed, result.Outcome);
        Assert.Equal("WindowsMlInputLimit", result.ErrorCode);
        Assert.Empty(fake.Messages);
    }

    [Theory]
    [InlineData(true, ProviderExecutionOutcome.Failed, "WindowsMlInputLimit")]
    [InlineData(false, ProviderExecutionOutcome.Uncertain, "WindowsMlRuntimeError")]
    public async Task LocalEngineFailureDoesNotReturnPartialOutput(
        bool inputLimit, ProviderExecutionOutcome expectedOutcome, string expectedCode)
    {
        var fake = new RecordingGenerator((_, _) => throw (inputLimit
            ? new WindowsMlInputLimitException()
            : new IOException("Model path and content must not be surfaced.")));
        using var services = Compose(fake);

        var result = await services.GetRequiredService<IExecutionProvider>().ExecuteAsync(Request());

        Assert.Equal(expectedOutcome, result.Outcome);
        Assert.Equal(expectedCode, result.ErrorCode);
        Assert.Null(result.Output);
    }

    [Fact]
    public async Task InFlightCancellationReachesTheGenerator()
    {
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new RecordingGenerator((_, token) =>
        {
            started.SetResult();
            if (!token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("The generator did not receive cancellation.");
            }

            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The generator did not stop.");
        });
        using var services = Compose(fake);
        var operation = services.GetRequiredService<IExecutionProvider>().ExecuteAsync(Request(), cancellation.Token).AsTask();

        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
    }

    [Fact]
    public void WindowsMlRequiresExplicitHostRegistrationAndRejectsAnHttpEndpoint()
    {
        var services = new ServiceCollection();
        var configuration = Configuration();
        Assert.Contains("explicit host registration", Assert.Throws<ModelRosterValidationException>(
            () => services.AddAegisModelRoster(configuration)).Message);

        configuration["Aegis:ModelRoster:Providers:0:Endpoint"] = "https://example.test/v1/chat/completions";
        Assert.Contains("does not accept connection", Assert.Throws<ModelRosterValidationException>(() =>
            services.AddAegisModelRoster(configuration, _ => _ => throw new InvalidOperationException("Unexpected dispatch."))).Message);
    }

    [Fact]
    public void PackagedNativeRuntimeParsesConfigurationWithoutLoadingAModel()
    {
        var directory = Directory.CreateTempSubdirectory("aegis-winml-");
        var config = Path.Combine(directory.FullName, "genai_config.json");
        var template = Path.Combine(directory.FullName, "chat_template.jinja");
        try
        {
            File.WriteAllText(config, "{");
            File.WriteAllText(template, "{{ messages }}");
            using var generator = new OnnxWindowsMlTextGenerator(directory.FullName);

            Assert.Throws<OnnxRuntimeGenAIException>(() =>
                generator.Generate([new WindowsMlMessage("user", "Sample prompt")], 64, CancellationToken.None));
        }
        finally
        {
            File.Delete(template);
            File.Delete(config);
            directory.Delete();
        }
    }

    private static ServiceProvider Compose(RecordingGenerator fake)
    {
        var services = new ServiceCollection();
        services.AddAegisModelRoster(Configuration(), provider => _ => new WindowsMlProvider(provider, fake));
        return services.BuildServiceProvider();
    }

    private static IConfigurationRoot Configuration() => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["Aegis:ModelRoster:Providers:0:Id"] = "winml",
            ["Aegis:ModelRoster:Providers:0:Kind"] = "WindowsMl",
            ["Aegis:ModelRoster:Providers:0:MaxOutputTokens"] = "64",
            ["Aegis:ModelRoster:Providers:0:Models:0:Id"] = "local-chat",
            ["Aegis:ModelRoster:Providers:0:Models:0:Roles:0"] = "planner",
            ["Aegis:ModelRoster:Providers:0:Models:0:MaximumDataClassification"] = "Confidential",
            ["Aegis:ModelRoster:Roles:0:Name"] = "planner",
            ["Aegis:ModelRoster:Roles:0:Priority:0"] = "winml/local-chat"
        }).Build();

    private static ProviderExecutionRequest Request(string input = "Current question", ProviderConversationHistory? history = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "winml", "local-chat", "sample-agent",
            AegisAgentRole.Conversation, "Sample instructions", input, history: history);

    private sealed class RecordingGenerator(Func<int, CancellationToken, WindowsMlGeneration> generate) : IWindowsMlTextGenerator
    {
        public IReadOnlyList<WindowsMlMessage> Messages { get; private set; } = [];
        public int OutputLimit { get; private set; }

        public WindowsMlGeneration Generate(IReadOnlyList<WindowsMlMessage> messages, int maxOutputTokens, CancellationToken token)
        {
            Messages = messages;
            OutputLimit = maxOutputTokens;
            return generate(maxOutputTokens, token);
        }
    }
}
