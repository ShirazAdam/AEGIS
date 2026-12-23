using System.Net;
using Aegis.Api;
using Azure.Core;
using Microsoft.Extensions.Configuration;

namespace Aegis.IntegrationTests;

public sealed class DeploymentHostingTests
{
    [Fact]
    public void NothingChangesWithoutDeploymentSettings()
    {
        var configuration = new ConfigurationManager();
        var sources = configuration.Sources.Count;

        DeploymentHosting.AddOptionalKeyVault(configuration, _ => throw new InvalidOperationException("No credential expected."),
            (_, _, _) => throw new InvalidOperationException("No source expected."));

        Assert.Equal(sources, configuration.Sources.Count);
        Assert.Null(DeploymentHosting.ResolveSiloEndpoints(configuration, _ => "10.0.0.9"));
    }

    [Fact]
    public void KeyVaultIsAddedOnlyForAVaultUriWithTheConfiguredManagedIdentity()
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [DeploymentHosting.KeyVaultUriKey] = "https://aegis-kv.vault.azure.net/",
            [DeploymentHosting.KeyVaultClientIdKey] = "00000000-0000-0000-0000-000000000001"
        });
        string? requestedClientId = null;
        var credential = new UnavailableCredential();
        Uri? addedVault = null;
        TokenCredential? addedCredential = null;

        DeploymentHosting.AddOptionalKeyVault(configuration, clientId =>
        {
            requestedClientId = clientId;
            return credential;
        }, (_, vault, tokenCredential) =>
        {
            addedVault = vault;
            addedCredential = tokenCredential;
        });

        Assert.Equal("00000000-0000-0000-0000-000000000001", requestedClientId);
        Assert.Equal(new Uri("https://aegis-kv.vault.azure.net/"), addedVault);
        Assert.Same(credential, addedCredential);

        configuration[DeploymentHosting.KeyVaultClientIdKey] = "not-a-guid";
        Assert.Throws<InvalidOperationException>(() =>
            DeploymentHosting.AddOptionalKeyVault(configuration, _ => credential,
                (_, _, _) => throw new InvalidOperationException("No source expected.")));
    }

    [Theory]
    [InlineData("http://aegis-kv.vault.azure.net/")]
    [InlineData("https://aegis.example.com/")]
    [InlineData("https://aegis-kv.vault.azure.net/secrets/x")]
    [InlineData("https://user:pass@aegis-kv.vault.azure.net/")]
    public void InvalidKeyVaultUrisAreRejected(string uri)
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { [DeploymentHosting.KeyVaultUriKey] = uri });

        var exception = Assert.Throws<InvalidOperationException>(() =>
            DeploymentHosting.AddOptionalKeyVault(configuration, _ => new UnavailableCredential(),
                (_, _, _) => throw new InvalidOperationException("No source expected.")));
        Assert.Contains(DeploymentHosting.KeyVaultUriKey, exception.Message);
    }

    [Fact]
    public void AppServicePrivateNetworkUsesTheInjectedPrivateIpAndFirstTwoPorts()
    {
        var configuration = Configuration(new() { ["Orleans:Endpoints:UseAppServicePrivateNetwork"] = "true" });
        var environment = new Dictionary<string, string?>
        {
            ["WEBSITE_PRIVATE_IP"] = "10.1.2.3",
            ["WEBSITE_PRIVATE_PORTS"] = "20001,20002,20003"
        };

        var settings = DeploymentHosting.ResolveSiloEndpoints(configuration, name => environment.GetValueOrDefault(name));

        Assert.Equal(new SiloEndpointSettings(IPAddress.Parse("10.1.2.3"), 20001, 20002, true), settings);
        environment["WEBSITE_PRIVATE_PORTS"] = "20001";
        Assert.Throws<InvalidOperationException>(() =>
            DeploymentHosting.ResolveSiloEndpoints(configuration, name => environment.GetValueOrDefault(name)));
        environment.Remove("WEBSITE_PRIVATE_IP");
        Assert.Throws<InvalidOperationException>(() =>
            DeploymentHosting.ResolveSiloEndpoints(configuration, name => environment.GetValueOrDefault(name)));
    }

    [Fact]
    public void ExplicitEndpointsAreValidated()
    {
        var settings = DeploymentHosting.ResolveSiloEndpoints(Configuration(new()
        {
            ["Orleans:Endpoints:AdvertisedIPAddress"] = "10.244.1.7",
            ["Orleans:Endpoints:SiloPort"] = "11111",
            ["Orleans:Endpoints:GatewayPort"] = "30000"
        }), _ => null);
        Assert.Equal(new SiloEndpointSettings(IPAddress.Parse("10.244.1.7"), 11111, 30000, false), settings);

        foreach (var (key, value) in new[]
        {
            ("AdvertisedIPAddress", "pod-ip"), ("SiloPort", "70000"), ("GatewayPort", "11111")
        })
        {
            Assert.Throws<InvalidOperationException>(() => DeploymentHosting.ResolveSiloEndpoints(Configuration(new()
            {
                ["Orleans:Endpoints:SiloPort"] = "11111",
                [$"Orleans:Endpoints:{key}"] = value
            }), _ => null));
        }
    }

    [Fact]
    public void EveryDeploymentArtefactKeepsTheGoalWorkerGateClosedAndCarriesNoSecrets()
    {
        var root = RepositoryRoot();
        var files = Directory.EnumerateFiles(Path.Combine(root, "deploy"), "*", SearchOption.AllDirectories)
            .Where(path => !path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotMatch(@"(?i)GoalWorker(__|:|"":\s*\{\s*""Enabled"")\s*[^\r\n]*\btrue\b", text);
            Assert.DoesNotMatch(@"(?i)(password|pwd)\s*=\s*[^;<\s'""]+", text);
            Assert.DoesNotMatch(@"(?i)AccountKey=", text);
        }

        var deployable = files.Where(path => Path.GetFileName(path) is not ".dockerignore").ToArray();
        Assert.Contains(deployable, path => File.ReadAllText(path).Contains("GoalWorker", StringComparison.Ordinal));
        Assert.All(deployable.Where(path => path.EndsWith(".bicep", StringComparison.Ordinal) ||
                                            path.EndsWith(".yaml", StringComparison.Ordinal) ||
                                            Path.GetFileName(path).StartsWith("Dockerfile", StringComparison.Ordinal)),
            path => Assert.Matches(@"GoalWorker(__|--|:)Enabled['""]?\s*[:=,]?\s*['""]?\s*(value:\s*)?['""]?false", File.ReadAllText(path)));
    }

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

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

    private sealed class UnavailableCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unavailable.");

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unavailable.");
    }
}
