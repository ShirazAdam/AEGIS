using System.Globalization;
using Aegis.Providers;
using Microsoft.Extensions.Configuration;

namespace Aegis.LiveValidation;

/// <summary>
/// One opt-in live check. A check either carries a skip reason or an in-memory roster configuration for a
/// single provider and model, built only from environment variables or user secrets. Secret values are
/// kept so that anything printed can be redacted; they are never written anywhere.
/// </summary>
public sealed record LiveCheck(
    string Name,
    string? SkipReason,
    IReadOnlyDictionary<string, string?> Configuration,
    string ProviderId,
    string ModelId,
    IReadOnlyList<string> Secrets,
    string? WindowsMlModelDirectory = null)
{
    public bool IsConfigured => SkipReason is null;
}

public sealed record OidcCheck(string? SkipReason, string Issuer, string Audience, string? Token)
{
    public bool IsConfigured => SkipReason is null;
}

public static class LiveValidationPlan
{
    public const string Prefix = "AEGIS_LIVE_";
    public const int DefaultMaxOutputTokens = 16;
    public const int MaximumMaxOutputTokens = 64;
    public const string Role = "live";
    public const string SecretKey = "LiveValidation:Secret";

    public static readonly IReadOnlyList<string> CheckNames =
    [
        "OpenAI", "DeepSeek", "AzureOpenAI", "Foundry", "Bedrock", "Anthropic", "WindowsMl", "FoundryLocal"
    ];

    public static int MaxOutputTokens(IConfiguration configuration)
    {
        var value = configuration[Prefix + "MAX_OUTPUT_TOKENS"];
        if (value is null)
        {
            return DefaultMaxOutputTokens;
        }

        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
               parsed is >= 1 and <= MaximumMaxOutputTokens
            ? parsed
            : throw new InvalidOperationException(
                $"{Prefix}MAX_OUTPUT_TOKENS must be an integer between 1 and {MaximumMaxOutputTokens}.");
    }

    public static IReadOnlyList<LiveCheck> Build(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var maxTokens = MaxOutputTokens(configuration);
        return
        [
            Bearer(configuration, "OpenAI", "OPENAI", "openai", "https://api.openai.com/v1/chat/completions", "max_completion_tokens", maxTokens),
            Bearer(configuration, "DeepSeek", "DEEPSEEK", "deepseek", "https://api.deepseek.com/chat/completions", "max_tokens", maxTokens),
            Azure(configuration, "AzureOpenAI", "AZUREOPENAI", "azure-openai", maxTokens),
            Azure(configuration, "Foundry", "FOUNDRY", "foundry", maxTokens),
            Bedrock(configuration, maxTokens),
            Anthropic(configuration, maxTokens),
            WindowsMl(configuration, maxTokens),
            FoundryLocal(configuration, maxTokens)
        ];
    }

    public static IReadOnlyList<LiveCheck> BuildDevices(IConfiguration configuration)
    {
        var checks = new List<LiveCheck>();
        var windows = WindowsMl(configuration, 8);
        if (windows.IsConfigured)
        {
            var settings = new Dictionary<string, string?>(windows.Configuration, StringComparer.OrdinalIgnoreCase);
            settings[P("Models:0:Devices:0")] = "Npu";
            settings[P("Models:0:Devices:1")] = "Gpu";
            settings[P("Models:0:Devices:2")] = "Cpu";
            checks.Add(windows with { Configuration = settings });
        }

        var variants = configuration[Prefix + "FOUNDRYLOCAL_DEVICE_MODELS"]?.Split(',',
            StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
        var endpoint = configuration[Prefix + "FOUNDRYLOCAL_ENDPOINT"];
        if (variants.Length > 16 || variants.Distinct(StringComparer.OrdinalIgnoreCase).Count() != variants.Length ||
            variants.Length != 0 && string.IsNullOrWhiteSpace(endpoint))
        {
            throw new ModelRosterValidationException("Use at most 16 unique cached Foundry Local device model IDs and provide the loopback endpoint.");
        }

        foreach (var variant in variants)
        {
            var separator = variant.LastIndexOf(':');
            var device = separator <= 4 ? null : variant[..separator][^4..].ToLowerInvariant() switch
            {
                "-cpu" => "Cpu",
                "-gpu" => "Gpu",
                "-npu" => "Npu",
                _ => null
            };
            if (device is null)
            {
                throw new ModelRosterValidationException("Foundry Local device checks require exact variant IDs ending in -cpu, -gpu or -npu before the version.");
            }

            var settings = Roster("foundry-local", variant, "Local");
            settings[P("AuthMode")] = "None";
            settings[P("Endpoint")] = endpoint;
            settings[P("MaxOutputTokens")] = "8";
            settings[P("MaxOutputTokensParameter")] = "max_tokens";
            settings[P("Models:0:Devices:0")] = device;
            settings[P($"Models:0:DeviceModelIds:{device}")] = variant;
            checks.Add(new("FoundryLocal", null, settings, "foundry-local", variant, []));
        }

        return checks;
    }

    public static OidcCheck BuildOidc(IConfiguration configuration)
    {
        var issuer = configuration[Prefix + "OIDC_ISSUER"];
        var audience = configuration[Prefix + "OIDC_AUDIENCE"];
        if (string.IsNullOrWhiteSpace(issuer) || string.IsNullOrWhiteSpace(audience))
        {
            return new OidcCheck($"set {Prefix}OIDC_ISSUER and {Prefix}OIDC_AUDIENCE", string.Empty, string.Empty, null);
        }

        if (!Uri.TryCreate(issuer, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException($"{Prefix}OIDC_ISSUER must be an absolute HTTPS URL.");
        }

        var token = configuration[Prefix + "OIDC_TOKEN"];
        return new OidcCheck(null, issuer, audience, string.IsNullOrWhiteSpace(token) ? null : token);
    }

    /// <summary>Replaces every known secret value, and anything that looks like a bearer token, with a marker.</summary>
    public static string Redact(string text, IEnumerable<string> secrets)
    {
        ArgumentNullException.ThrowIfNull(text);
        foreach (var secret in secrets.Where(secret => secret.Length >= 4).OrderByDescending(secret => secret.Length))
        {
            text = text.Replace(secret, "[redacted]", StringComparison.Ordinal);
        }

        return System.Text.RegularExpressions.Regex.Replace(
            text, @"(?i)\b(bearer\s+)[A-Za-z0-9._~+/=-]{8,}", "$1[redacted]");
    }

    private static LiveCheck Bearer(
        IConfiguration configuration, string name, string key, string providerId, string defaultEndpoint,
        string defaultParameter, int maxTokens)
    {
        var apiKey = configuration[$"{Prefix}{key}_API_KEY"];
        var model = configuration[$"{Prefix}{key}_MODEL"];
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(model))
        {
            return Skip(name, $"set {Prefix}{key}_API_KEY and {Prefix}{key}_MODEL", providerId);
        }

        var settings = Roster(providerId, model, "OpenAiCompatible");
        settings[P("AuthMode")] = "Bearer";
        settings[P("Endpoint")] = configuration[$"{Prefix}{key}_ENDPOINT"] ?? defaultEndpoint;
        settings[P("CredentialReference")] = SecretKey;
        settings[P("MaxOutputTokens")] = maxTokens.ToString(CultureInfo.InvariantCulture);
        settings[P("MaxOutputTokensParameter")] = configuration[$"{Prefix}{key}_MAX_TOKENS_PARAMETER"] ?? defaultParameter;
        settings[SecretKey] = apiKey;
        return new LiveCheck(name, null, settings, providerId, model, [apiKey]);
    }

    private static LiveCheck Azure(IConfiguration configuration, string name, string key, string providerId, int maxTokens)
    {
        var endpoint = configuration[$"{Prefix}{key}_ENDPOINT"];
        var deployment = configuration[$"{Prefix}{key}_DEPLOYMENT"];
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(deployment))
        {
            return Skip(name, $"set {Prefix}{key}_ENDPOINT and {Prefix}{key}_DEPLOYMENT", providerId);
        }

        var settings = Roster(providerId, deployment, "Foundry");
        settings[P("Endpoint")] = endpoint;
        settings[P("MaxOutputTokens")] = maxTokens.ToString(CultureInfo.InvariantCulture);
        settings[P("MaxOutputTokensParameter")] = configuration[$"{Prefix}{key}_MAX_TOKENS_PARAMETER"] ?? "max_completion_tokens";
        if (configuration[$"{Prefix}{key}_API_VERSION"] is { Length: > 0 } apiVersion)
        {
            settings[P("ApiVersion")] = apiVersion;
        }

        var apiKey = configuration[$"{Prefix}{key}_API_KEY"];
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            settings[P("AuthMode")] = "EntraId";
            if (configuration[$"{Prefix}{key}_MANAGED_IDENTITY_CLIENT_ID"] is { Length: > 0 } clientId)
            {
                settings[P("ManagedIdentityClientId")] = clientId;
            }

            return new LiveCheck(name + " (Entra ID)", null, settings, providerId, deployment, []);
        }

        settings[P("AuthMode")] = "ApiKeyHeader";
        settings[P("CredentialReference")] = SecretKey;
        settings[SecretKey] = apiKey;
        return new LiveCheck(name + " (API key)", null, settings, providerId, deployment, [apiKey]);
    }

    private static LiveCheck Bedrock(IConfiguration configuration, int maxTokens)
    {
        var region = configuration[Prefix + "BEDROCK_REGION"];
        var model = configuration[Prefix + "BEDROCK_MODEL"];
        if (string.IsNullOrWhiteSpace(region) || string.IsNullOrWhiteSpace(model))
        {
            return Skip("Bedrock", $"set {Prefix}BEDROCK_REGION and {Prefix}BEDROCK_MODEL (AWS credentials come from the SDK chain)", "bedrock");
        }

        var settings = Roster("bedrock", model, "Bedrock");
        settings[P("Region")] = region;
        settings[P("MaxOutputTokens")] = maxTokens.ToString(CultureInfo.InvariantCulture);
        return new LiveCheck("Bedrock", null, settings, "bedrock", model, []);
    }

    private static LiveCheck Anthropic(IConfiguration configuration, int maxTokens)
    {
        var apiKey = configuration[Prefix + "ANTHROPIC_API_KEY"];
        var model = configuration[Prefix + "ANTHROPIC_MODEL"];
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(model))
        {
            return Skip("Anthropic", $"set {Prefix}ANTHROPIC_API_KEY and {Prefix}ANTHROPIC_MODEL", "anthropic");
        }

        var settings = Roster("anthropic", model, "Anthropic");
        settings[P("Endpoint")] = configuration[Prefix + "ANTHROPIC_BASE_URL"] ?? "https://api.anthropic.com";
        settings[P("CredentialReference")] = SecretKey;
        settings[P("MaxOutputTokens")] = maxTokens.ToString(CultureInfo.InvariantCulture);
        if (configuration[Prefix + "ANTHROPIC_API_VERSION"] is { Length: > 0 } version)
        {
            settings[P("ApiVersion")] = version;
        }

        settings[SecretKey] = apiKey;
        return new LiveCheck("Anthropic", null, settings, "anthropic", model, [apiKey]);
    }

    private static LiveCheck WindowsMl(IConfiguration configuration, int maxTokens)
    {
        var directory = configuration[Prefix + "WINML_MODEL_DIRECTORY"];
        if (string.IsNullOrWhiteSpace(directory))
        {
            return Skip("WindowsMl", $"set {Prefix}WINML_MODEL_DIRECTORY to an existing local model directory", "winml");
        }

        var settings = Roster("winml", "local-onnx-chat", "WindowsMl");
        settings[P("MaxOutputTokens")] = maxTokens.ToString(CultureInfo.InvariantCulture);
        return new LiveCheck("WindowsMl", null, settings, "winml", "local-onnx-chat", [], directory);
    }

    private static LiveCheck FoundryLocal(IConfiguration configuration, int maxTokens)
    {
        var endpoint = configuration[Prefix + "FOUNDRYLOCAL_ENDPOINT"];
        var model = configuration[Prefix + "FOUNDRYLOCAL_MODEL"];
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(model))
        {
            return Skip("FoundryLocal", $"set {Prefix}FOUNDRYLOCAL_ENDPOINT and {Prefix}FOUNDRYLOCAL_MODEL", "foundry-local");
        }

        var settings = Roster("foundry-local", model, "Local");
        settings[P("AuthMode")] = "None";
        settings[P("Endpoint")] = endpoint;
        settings[P("MaxOutputTokens")] = maxTokens.ToString(CultureInfo.InvariantCulture);
        settings[P("MaxOutputTokensParameter")] = configuration[Prefix + "FOUNDRYLOCAL_MAX_TOKENS_PARAMETER"] ?? "max_tokens";
        return new LiveCheck("FoundryLocal", null, settings, "foundry-local", model, []);
    }

    private static LiveCheck Skip(string name, string reason, string providerId) =>
        new(name, reason, new Dictionary<string, string?>(), providerId, string.Empty, []);

    private static Dictionary<string, string?> Roster(string providerId, string model, string kind) => new(StringComparer.OrdinalIgnoreCase)
    {
        ["Aegis:ModelRoster:Roles:0:Name"] = Role,
        ["Aegis:ModelRoster:Roles:0:Priority:0"] = $"{providerId}/{model}",
        [P("Id")] = providerId,
        [P("Kind")] = kind,
        [P("TimeoutSeconds")] = "60",
        [P("Models:0:Id")] = model,
        [P("Models:0:Roles:0")] = Role,
        [P("Models:0:MaximumDataClassification")] = "Public"
    };

    private static string P(string key) => "Aegis:ModelRoster:Providers:0:" + key;
}
