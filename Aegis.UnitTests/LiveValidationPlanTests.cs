using Aegis.LiveValidation;
using Aegis.Providers;
using Microsoft.Extensions.Configuration;

namespace Aegis.UnitTests;

public sealed class LiveValidationPlanTests
{
    [Fact]
    public void EveryCheckIsSkippedWhenNothingIsConfigured()
    {
        var configuration = Configuration([]);

        var checks = LiveValidationPlan.Build(configuration);

        Assert.Equal(LiveValidationPlan.CheckNames, checks.Select(check => check.Name));
        Assert.All(checks, check => Assert.False(check.IsConfigured));
        Assert.False(LiveValidationPlan.BuildOidc(configuration).IsConfigured);
    }

    [Fact]
    public void ConfiguredChecksProduceValidRostersWithASmallExplicitOutputLimitAndReferencedSecrets()
    {
        var configuration = Configuration(new()
        {
            ["AEGIS_LIVE_OPENAI_API_KEY"] = "sk-live-fixture-value",
            ["AEGIS_LIVE_OPENAI_MODEL"] = "gpt-test",
            ["AEGIS_LIVE_FOUNDRY_ENDPOINT"] = "https://contoso.services.ai.azure.com/openai/v1/chat/completions",
            ["AEGIS_LIVE_FOUNDRY_DEPLOYMENT"] = "chat",
            ["AEGIS_LIVE_BEDROCK_REGION"] = "eu-west-2",
            ["AEGIS_LIVE_BEDROCK_MODEL"] = "anthropic.test-v1:0",
            ["AEGIS_LIVE_ANTHROPIC_API_KEY"] = "anthropic-fixture-value",
            ["AEGIS_LIVE_ANTHROPIC_MODEL"] = "claude-test",
            ["AEGIS_LIVE_MAX_OUTPUT_TOKENS"] = "8"
        });

        var checks = LiveValidationPlan.Build(configuration).Where(check => check.IsConfigured).ToArray();

        Assert.Equal(["OpenAI", "Foundry (Entra ID)", "Bedrock", "Anthropic"], checks.Select(check => check.Name));
        foreach (var check in checks)
        {
            var roster = ModelRoster.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(check.Configuration).Build());
            var provider = Assert.Single(roster.Providers);
            Assert.Equal(8, provider.MaxOutputTokens);
            Assert.Equal(check.ModelId, Assert.Single(provider.ModelIds));
            Assert.All(check.Secrets, secret => Assert.DoesNotContain(
                check.Configuration.Where(pair => pair.Key != LiveValidationPlan.SecretKey), pair => pair.Value == secret));
        }

        Assert.Equal(ModelProviderAuthMode.EntraId, ModelRoster.FromConfiguration(
            new ConfigurationBuilder().AddInMemoryCollection(checks[1].Configuration).Build()).Providers[0].AuthMode);
        Assert.Equal("max_completion_tokens", ModelRoster.FromConfiguration(
            new ConfigurationBuilder().AddInMemoryCollection(checks[0].Configuration).Build()).Providers[0].MaxOutputTokensParameter);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65")]
    [InlineData("many")]
    public void OutputLimitsOutsideTheSmallRangeAreRejected(string value) =>
        Assert.Throws<InvalidOperationException>(() =>
            LiveValidationPlan.Build(Configuration(new() { ["AEGIS_LIVE_MAX_OUTPUT_TOKENS"] = value })));

    [Fact]
    public void OidcRequiresAnHttpsIssuerAndAudience()
    {
        Assert.Throws<InvalidOperationException>(() => LiveValidationPlan.BuildOidc(Configuration(new()
        {
            ["AEGIS_LIVE_OIDC_ISSUER"] = "http://issuer.example",
            ["AEGIS_LIVE_OIDC_AUDIENCE"] = "api://aegis"
        })));
        var check = LiveValidationPlan.BuildOidc(Configuration(new()
        {
            ["AEGIS_LIVE_OIDC_ISSUER"] = "https://login.microsoftonline.com/tenant/v2.0",
            ["AEGIS_LIVE_OIDC_AUDIENCE"] = "api://aegis"
        }));
        Assert.True(check.IsConfigured);
        Assert.Null(check.Token);
    }

    [Fact]
    public void RedactionRemovesSecretsAndBearerTokens()
    {
        var text = LiveValidationPlan.Redact(
            "key sk-live-fixture-value and Authorization: Bearer eyJhbGciOi.payload.signature",
            ["sk-live-fixture-value"]);

        Assert.DoesNotContain("sk-live-fixture-value", text);
        Assert.DoesNotContain("eyJhbGciOi", text);
        Assert.Contains("[redacted]", text);
    }

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
