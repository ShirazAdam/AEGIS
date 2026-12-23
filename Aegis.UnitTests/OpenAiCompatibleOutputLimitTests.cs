using System.Net;
using System.Text;
using System.Text.Json;
using Aegis.Agents;
using Aegis.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Aegis.UnitTests;

public sealed class OpenAiCompatibleOutputLimitTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData(32, "max_completion_tokens")]
    [InlineData(32, "max_tokens")]
    public async Task TheOptionalOutputLimitIsSentOnlyWhenConfiguredUsingTheSelectedField(int? limit, string? field)
    {
        var handler = new CapturingHandler();
        var options = new OpenAiCompatibleProviderOptions
        {
            Endpoint = "https://api.openai.example/v1/chat/completions",
            ApiKey = "k",
            ModelIds = ["m"],
            MaxOutputTokens = limit
        };
        if (field is not null)
        {
            options.MaxOutputTokensParameter = field;
        }

        await new OpenAiCompatibleProvider(new HttpClient(handler), Options.Create(options)).ExecuteAsync(
            new ProviderExecutionRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "openai-compatible", "m", "agent",
                AegisAgentRole.Planner, "Instructions", "Goal"));

        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal(field is "max_tokens" ? limit : null, Read(body, "max_tokens"));
        Assert.Equal(field is "max_completion_tokens" ? limit : null, Read(body, "max_completion_tokens"));
    }

    [Theory]
    [InlineData("MaxOutputTokens", "0")]
    [InlineData("MaxOutputTokens", "128001")]
    [InlineData("MaxOutputTokensParameter", "max_output_tokens")]
    [InlineData("OnlyParameter", "max_tokens")]
    [InlineData("Region", "eu-west-2")]
    public void InvalidOutputLimitConfigurationIsRejected(string key, string value)
    {
        var values = new Dictionary<string, string?>
        {
            ["Aegis:ModelRoster:Roles:0:Name"] = "planner",
            ["Aegis:ModelRoster:Roles:0:Priority:0"] = "openai/m",
            ["Aegis:ModelRoster:Providers:0:Id"] = "openai",
            ["Aegis:ModelRoster:Providers:0:Kind"] = "OpenAiCompatible",
            ["Aegis:ModelRoster:Providers:0:AuthMode"] = "Bearer",
            ["Aegis:ModelRoster:Providers:0:Endpoint"] = "https://api.openai.example/v1/chat/completions",
            ["Aegis:ModelRoster:Providers:0:CredentialReference"] = "Secrets:OpenAI",
            ["Aegis:ModelRoster:Providers:0:MaxOutputTokens"] = "16",
            ["Aegis:ModelRoster:Providers:0:Models:0:Id"] = "m",
            ["Aegis:ModelRoster:Providers:0:Models:0:Roles:0"] = "planner"
        };
        if (key == "OnlyParameter")
        {
            values.Remove("Aegis:ModelRoster:Providers:0:MaxOutputTokens");
            key = "MaxOutputTokensParameter";
        }

        values[$"Aegis:ModelRoster:Providers:0:{key}"] = value;
        Assert.Throws<ModelRosterValidationException>(() =>
            ModelRoster.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build()));
    }

    private static int? Read(JsonDocument body, string name) =>
        body.RootElement.TryGetProperty(name, out var value) ? value.GetInt32() : null;

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"ok"}}]}""", Encoding.UTF8, "application/json")
            };
        }
    }
}
