using Aegis.Agents;
using Aegis.Api;
using Aegis.Mcp;
using Aegis.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Aegis.IntegrationTests;

public sealed class McpLearnRegistrationTests
{
    private const string SubstituteSchema =
        """{"type":"object","properties":{"owner":{"type":"string","maxLength":100},"repo":{"type":"string","maxLength":100}},"required":["owner","repo"],"additionalProperties":false}""";

    [Fact]
    public async Task MicrosoftLearnProfileRegistersAPublicReadOnlyServerForOneResearchAgentWithoutNetworkAccess()
    {
        var services = new ServiceCollection();
        services.AddAegisRemoteMcp(LearnConfiguration());
        await using var provider = services.BuildServiceProvider();

        var server = Assert.IsType<RemoteMcpServer>(Assert.Single(provider.GetServices<IMcpServer>()));
        var registration = server.Registration;
        Assert.Equal("microsoft-learn", registration.ServerId);
        Assert.Equal(new Uri("https://learn.microsoft.com/api/mcp"), registration.Endpoint);
        Assert.Equal(McpRemoteAuthMode.None, registration.AuthMode);
        Assert.Null(registration.CredentialReference);
        Assert.False(registration.AllowPrivateNetwork);
        Assert.True(registration.VerifyToolDefinitions);
        Assert.Equal(new DateOnly(2026, 12, 23), registration.ToolDefinitionsPinnedOn);
        Assert.Equal(
            ["microsoft_code_sample_search", "microsoft_docs_fetch", "microsoft_docs_search"],
            registration.Tools.Keys.Order(StringComparer.Ordinal));

        var policy = provider.GetRequiredService<IAgentMcpToolGrantPolicy>();
        var mappings = policy.GetMappings("learn-research-agent", AegisAgentRole.Sme);
        Assert.Equal(3, mappings.Count);
        Assert.All(mappings, mapping =>
        {
            Assert.Equal("microsoft-learn", mapping.ServerId);
            Assert.Equal(registration.Tools[mapping.ToolId].InputSchema.Json, mapping.InputSchema.Json);
        });
        foreach (var role in Enum.GetValues<AegisAgentRole>().Where(role => role != AegisAgentRole.Sme))
        {
            Assert.Empty(policy.GetMappings("learn-research-agent", role));
        }

        Assert.Empty(policy.GetMappings("goal-worker", AegisAgentRole.Sme));
        Assert.Empty(policy.GetMappings("another-agent", AegisAgentRole.Sme));
    }

    [Fact]
    public async Task ASubstituteServerIsSwappedByConfigurationAloneAndConsumersSeeOnlyTheNewServer()
    {
        var settings = new Dictionary<string, string?>
        {
            ["Aegis:Mcp:RemoteServers:0:ServerId"] = "github",
            ["Aegis:Mcp:RemoteServers:0:Name"] = "GitHub",
            ["Aegis:Mcp:RemoteServers:0:Description"] = "Substitute authenticated server.",
            ["Aegis:Mcp:RemoteServers:0:Endpoint"] = "https://mcp.example.test/mcp/",
            ["Aegis:Mcp:RemoteServers:0:AuthMode"] = "Bearer",
            ["Aegis:Mcp:RemoteServers:0:CredentialReference"] = "McpSecrets:GitHub",
            ["Aegis:Mcp:RemoteServers:0:VerifyToolDefinitions"] = "true",
            ["Aegis:Mcp:RemoteServers:0:Tools:0:ToolId"] = "get_repository",
            ["Aegis:Mcp:RemoteServers:0:Tools:0:Name"] = "Get repository",
            ["Aegis:Mcp:RemoteServers:0:Tools:0:Description"] = "Reads repository metadata.",
            ["Aegis:Mcp:RemoteServers:0:Tools:0:InputSchema"] = SubstituteSchema,
            ["Aegis:Mcp:AgentToolGrants:0:AgentId"] = "learn-research-agent",
            ["Aegis:Mcp:AgentToolGrants:0:Role"] = "Sme",
            ["Aegis:Mcp:AgentToolGrants:0:ServerId"] = "github",
            ["Aegis:Mcp:AgentToolGrants:0:ToolId"] = "get_repository",
            ["McpSecrets:GitHub"] = "fixture-token"
        };
        var resolver = new RecordingCredentialResolver();
        var transport = new RecordingTransport();
        var services = new ServiceCollection();
        services.AddSingleton<IMcpCredentialResolver>(resolver);
        services.AddSingleton<IMcpTransport>(transport);
        services.AddAegisRemoteMcp(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        await using var provider = services.BuildServiceProvider();

        var server = Assert.IsType<RemoteMcpServer>(Assert.Single(provider.GetServices<IMcpServer>()));
        Assert.Equal("github", server.Descriptor.ServerId);
        Assert.Equal("McpSecrets:GitHub", server.Registration.CredentialReference);
        Assert.Same(transport, provider.GetRequiredService<IMcpTransport>());
        Assert.Same(resolver, provider.GetRequiredService<IMcpCredentialResolver>());
        var mapping = Assert.Single(provider.GetRequiredService<IAgentMcpToolGrantPolicy>()
            .GetMappings("learn-research-agent", AegisAgentRole.Sme));
        Assert.Equal(("github", "get_repository", "get_repository"), (mapping.ServerId, mapping.ToolId, mapping.FunctionName));
        Assert.Equal("github", Assert.Single(provider.GetRequiredService<IMcpServerRegistrationSource>().GetRegistrations()).ServerId);
        Assert.Empty(transport.Requests);
        Assert.Empty(resolver.References);
    }

    [Fact]
    public async Task TheDefaultTransportResolvesCredentialsThroughTheInjectedResolverPerRequest()
    {
        var resolver = new RecordingCredentialResolver();
        var registration = new McpRemoteServerRegistration(
            new McpServerDescriptor("github", "GitHub", "Substitute."),
            new Uri("https://mcp.example.test/mcp/"),
            [new McpRemoteToolDefinition("get_repository", "Get repository", "Reads metadata.", SubstituteSchema)],
            credentialReference: "McpSecrets:GitHub");
        var handler = new CapturingHandler();
        using var transport = new McpHttpTransport([registration], resolver, _ => handler);

        await Assert.ThrowsAnyAsync<Exception>(() => transport.SendAsync(new McpTransportRequest(
            "github", McpTransportOperation.Send, "{}"u8.ToArray(),
            new Dictionary<string, string>(StringComparer.Ordinal))).AsTask());

        Assert.Equal(["McpSecrets:GitHub"], resolver.References);
        Assert.Equal("Bearer substitute-token", handler.Authorization);
    }

    public static TheoryData<string, string> InvalidGrants() => new()
    {
        { "goal-worker", "goal worker" },
        { "unknown-tool", "pinned on a registered" },
        { "unknown-server", "pinned on a registered" },
        { "inline-endpoint", "unsupported key 'Endpoint'" },
        { "bad-role", "valid agent Role" },
        { "duplicate", "only once per agent" },
        { "mixed-roles", "same role" }
    };

    [Theory]
    [MemberData(nameof(InvalidGrants))]
    public void InvalidAgentToolGrantsFailAtStartup(string scenario, string expected)
    {
        var settings = LearnSettings();
        const string grant = "Aegis:Mcp:AgentToolGrants:0:";
        switch (scenario)
        {
            case "goal-worker": settings[grant + "AgentId"] = "goal-worker"; break;
            case "unknown-tool": settings[grant + "ToolId"] = "microsoft_docs_delete"; break;
            case "unknown-server": settings[grant + "ServerId"] = "other"; break;
            case "inline-endpoint": settings[grant + "Endpoint"] = "https://attacker.example/mcp"; break;
            case "bad-role": settings[grant + "Role"] = "sme"; break;
            case "duplicate": settings["Aegis:Mcp:AgentToolGrants:1:ToolId"] = "microsoft_docs_search"; break;
            default: settings["Aegis:Mcp:AgentToolGrants:1:Role"] = "Planner"; break;
        }

        var exception = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddAegisRemoteMcp(new ConfigurationBuilder().AddInMemoryCollection(settings).Build()));
        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GrantsWithoutRegisteredServersAreRejected()
    {
        var settings = new Dictionary<string, string?>
        {
            ["Aegis:Mcp:AgentToolGrants:0:AgentId"] = "learn-research-agent",
            ["Aegis:Mcp:AgentToolGrants:0:Role"] = "Sme",
            ["Aegis:Mcp:AgentToolGrants:0:ServerId"] = "microsoft-learn",
            ["Aegis:Mcp:AgentToolGrants:0:ToolId"] = "microsoft_docs_search"
        };

        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddAegisRemoteMcp(new ConfigurationBuilder().AddInMemoryCollection(settings).Build()));
    }

    [Fact]
    public void TheShippedApiConfigurationRegistersNoRemoteServerOrGrant()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(RepositoryRoot(), "Aegis.Api", "appsettings.json"))
            .Build();

        Assert.False(configuration.GetSection(McpRemoteComposition.RemoteServersPath).Exists());
        Assert.False(configuration.GetSection(McpRemoteComposition.AgentToolGrantsPath).Exists());
    }

    private static IConfiguration LearnConfiguration() =>
        new ConfigurationBuilder().AddInMemoryCollection(LearnSettings()).Build();

    private static Dictionary<string, string?> LearnSettings() =>
        new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(RepositoryRoot(), "samples", "mcp", "microsoft-learn.appsettings.json"))
            .Build()
            .AsEnumerable()
            .Where(pair => pair.Value is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Aegis.sln")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("The repository root was not found.");
    }

    private sealed class RecordingCredentialResolver : IMcpCredentialResolver
    {
        public List<string> References { get; } = [];

        public string? Resolve(string credentialReference)
        {
            References.Add(credentialReference);
            return "substitute-token";
        }
    }

    private sealed class RecordingTransport : IMcpTransport
    {
        public List<McpTransportRequest> Requests { get; } = [];

        public ValueTask<McpTransportResponse> SendAsync(McpTransportRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            throw new McpTransportException(McpTransportFailure.NotSent, "Fake");
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? Authorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest));
        }
    }
}
