using System.Security.Cryptography;
using Aegis.Api;
using Aegis.Audit;
using Aegis.ExecutionGraph;
using Aegis.Mcp;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aegis.IntegrationTests;

public sealed class McpRemoteCompositionTests
{
    private const string ServerPrefix = McpRemoteComposition.RemoteServersPath + ":0:";
    private const string SecretMarker = "marker-4b91";
    private const string Schema =
        """{"type":"object","properties":{"query":{"type":"string","maxLength":64}},"required":["query"],"additionalProperties":false}""";

    [Fact]
    public void NothingIsRegisteredWithoutRemoteServerConfiguration()
    {
        var services = new ServiceCollection();

        services.AddAegisRemoteMcp(Configuration([]));

        Assert.Empty(services);
    }

    [Fact]
    public async Task ConfiguredServersComposeWithoutNetworkAccess()
    {
        var services = new ServiceCollection();
        services.AddAegisRemoteMcp(Configuration(ValidSettings()));
        await using var provider = services.BuildServiceProvider();

        var server = Assert.IsType<RemoteMcpServer>(Assert.Single(provider.GetServices<IMcpServer>()));
        Assert.IsType<McpHttpTransport>(provider.GetRequiredService<IMcpTransport>());
        Assert.Equal("remote-one", server.Descriptor.ServerId);
        Assert.Equal(new Uri("https://mcp.example.test/mcp"), server.Registration.Endpoint);
        Assert.Equal(McpProtocolVersions.Current, server.Registration.ProtocolVersion);
        Assert.Equal(McpRemoteAuthMode.Bearer, server.Registration.AuthMode);
        Assert.Equal("McpSecrets:Remote", server.Registration.CredentialReference);
        Assert.Equal(TimeSpan.FromSeconds(15), server.Registration.Timeout);
        Assert.False(server.Registration.VerifyToolDefinitions);
        var tool = Assert.Single(server.DiscoverTools());
        Assert.Equal("search", tool.Capability.ToolId);
        Assert.Equal(Schema, tool.Capability.InputSchemaJson);
    }

    [Fact]
    public async Task ToolDefinitionVerificationIsOptIn()
    {
        var settings = ValidSettings();
        settings[ServerPrefix + "VerifyToolDefinitions"] = "true";
        var services = new ServiceCollection();
        services.AddAegisRemoteMcp(Configuration(settings));
        await using var provider = services.BuildServiceProvider();

        var server = Assert.IsType<RemoteMcpServer>(Assert.Single(provider.GetServices<IMcpServer>()));
        Assert.True(server.Registration.VerifyToolDefinitions);
    }

    public static TheoryData<string, string> InvalidConfigurations() => new()
    {
        { "inline-api-key", "unsupported key 'ApiKey'" },
        { "inline-tool-secret", "unsupported key 'Secret'" },
        { "unresolved-reference", "did not resolve" },
        { "credential-in-url", "user information" },
        { "plain-http", "HTTPS" },
        { "metadata-endpoint", "not permitted" },
        { "duplicate-server", "configured more than once" },
        { "unsupported-schema", "cannot enforce" },
        { "unknown-auth-mode", "AuthMode" },
        { "unsupported-protocol", "protocol version" }
    };

    [Theory]
    [MemberData(nameof(InvalidConfigurations))]
    public void InvalidRemoteServerConfigurationFailsWithoutEchoingSecrets(string scenario, string expected)
    {
        var settings = ValidSettings();
        switch (scenario)
        {
            case "inline-api-key":
                settings[ServerPrefix + "ApiKey"] = SecretMarker;
                break;
            case "inline-tool-secret":
                settings[ServerPrefix + "Tools:0:Secret"] = SecretMarker;
                break;
            case "unresolved-reference":
                settings.Remove("McpSecrets:Remote");
                break;
            case "credential-in-url":
                settings[ServerPrefix + "Endpoint"] = $"https://user:{SecretMarker}@mcp.example.test/mcp";
                break;
            case "plain-http":
                settings[ServerPrefix + "Endpoint"] = "http://mcp.example.test/mcp";
                break;
            case "metadata-endpoint":
                settings[ServerPrefix + "Endpoint"] = "https://169.254.169.254/latest/meta-data";
                break;
            case "duplicate-server":
                foreach (var (key, value) in ValidSettings().Where(pair => pair.Key.StartsWith(ServerPrefix, StringComparison.Ordinal)))
                {
                    settings[McpRemoteComposition.RemoteServersPath + ":1:" + key[ServerPrefix.Length..]] = value;
                }

                break;
            case "unsupported-schema":
                settings[ServerPrefix + "Tools:0:InputSchema"] = """{"type":"object","patternProperties":{".*":{}}}""";
                break;
            case "unknown-auth-mode":
                settings[ServerPrefix + "AuthMode"] = "Basic";
                break;
            case "unsupported-protocol":
                settings[ServerPrefix + "ProtocolVersion"] = "2024-11-05";
                break;
        }

        var exception = Assert.ThrowsAny<Exception>(() =>
            new ServiceCollection().AddAegisRemoteMcp(Configuration(settings)));

        Assert.Contains(expected, Flatten(exception), StringComparison.Ordinal);
        Assert.DoesNotContain(SecretMarker, Flatten(exception), StringComparison.Ordinal);
        Assert.DoesNotContain("credential-value", Flatten(exception), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApiHostComposesConfiguredRemoteServersIntoTheGovernedRegistry()
    {
        var settings = ValidSettings();
        settings["Aegis:Internal:ScopeTicketSigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var host = new RemoteMcpHost(settings);

        var server = Assert.Single(host.Services.GetServices<IMcpServer>().OfType<RemoteMcpServer>());
        var registry = Assert.IsType<McpRegistry>(host.Services.GetRequiredService<IMcpRegistry>());

        Assert.Equal("remote-one", server.Descriptor.ServerId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.DiscoverToolsAsync("remote-one").AsTask());
    }

    private static Dictionary<string, string?> ValidSettings() => new()
    {
        [ServerPrefix + "ServerId"] = "remote-one",
        [ServerPrefix + "Name"] = "Remote MCP",
        [ServerPrefix + "Description"] = "Operator-registered remote MCP server.",
        [ServerPrefix + "Endpoint"] = "https://mcp.example.test/mcp",
        [ServerPrefix + "AuthMode"] = "Bearer",
        [ServerPrefix + "CredentialReference"] = "McpSecrets:Remote",
        [ServerPrefix + "TimeoutSeconds"] = "15",
        [ServerPrefix + "Tools:0:ToolId"] = "search",
        [ServerPrefix + "Tools:0:Name"] = "Search",
        [ServerPrefix + "Tools:0:Description"] = "Searches the remote index.",
        [ServerPrefix + "Tools:0:InputSchema"] = Schema,
        ["McpSecrets:Remote"] = "credential-value"
    };

    private static IConfiguration Configuration(Dictionary<string, string?> settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

    private static string Flatten(Exception exception) =>
        exception.InnerException is null ? exception.Message : exception.Message + " " + Flatten(exception.InnerException);

    private sealed class RemoteMcpHost(Dictionary<string, string?> settings) : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(settings));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(Environments.Production);
            builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IExecutionGraph>(new InMemoryExecutionGraph());
                services.AddSingleton<IAuditEventStore>(new InMemoryAuditEventStore());
            });
        }
    }
}
