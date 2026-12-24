using System.Collections.ObjectModel;
using Aegis.Agents;
using Aegis.DataContext;
using Aegis.Models;
using Amazon;
using Microsoft.Extensions.Configuration;

namespace Aegis.Providers;

/// <summary>
/// The kind of model service behind a roster provider. Each kind maps to exactly one adapter in
/// <see cref="ModelRosterServiceCollectionExtensions"/>.
/// </summary>
public enum ModelProviderKind
{
    /// <summary>An OpenAI-compatible server on loopback (Ollama, Foundry Local, LM Studio and similar).</summary>
    Local,

    /// <summary>A Microsoft Foundry / Azure OpenAI OpenAI-compatible HTTPS endpoint (API key or Entra ID).</summary>
    Foundry,

    /// <summary>A text model on Amazon Bedrock Runtime's Converse API.</summary>
    Bedrock,

    /// <summary>An authenticated OpenAI-compatible HTTPS endpoint.</summary>
    OpenAiCompatible,

    /// <summary>A host-registered, in-process Windows ML text model.</summary>
    WindowsMl,

    /// <summary>The native Anthropic Claude Messages API over HTTPS.</summary>
    Anthropic
}

public sealed class ModelRosterOptions
{
    public List<ModelRosterRoleOptions> Roles { get; set; } = [];
    public List<ModelRosterProviderOptions> Providers { get; set; } = [];
}

public sealed class ModelRosterRoleOptions
{
    public string? Name { get; set; }
    public List<string> Priority { get; set; } = [];
}

public sealed class ModelRosterProviderOptions
{
    public string? Id { get; set; }
    public string? Kind { get; set; }
    public string? Endpoint { get; set; }
    public string? AuthMode { get; set; }
    public string? CredentialReference { get; set; }
    public string? ApiVersion { get; set; }
    public string? Region { get; set; }
    public int? MaxOutputTokens { get; set; }
    public string? MaxOutputTokensParameter { get; set; }
    public int? TimeoutSeconds { get; set; }
    public string? TokenScope { get; set; }
    public string? ManagedIdentityClientId { get; set; }
    public string? RecoveryLookup { get; set; }
    public string? RecoveryNamespace { get; set; }
    public List<ModelRosterModelOptions> Models { get; set; } = [];
}

/// <summary>An opt-in, read-only provider lookup used only to recover an uncertain operation.</summary>
public enum ProviderRecoveryLookup
{
    /// <summary>No lookup: uncertain operations are parked for operator resolution.</summary>
    None,

    /// <summary>OpenAI v1 stored Chat Completions found by Aegis operation metadata.</summary>
    StoredCompletions
}

public sealed class ModelRosterModelOptions
{
    public string? Id { get; set; }
    public string? Description { get; set; }
    public List<string> Roles { get; set; } = [];
    public string? MaximumDataClassification { get; set; }
    public string? Family { get; set; }
    public long? ContextWindowTokens { get; set; }
    public int? LatencyMilliseconds { get; set; }
    public decimal? ReasoningQuality { get; set; }
    public bool? SupportsTools { get; set; }
    public decimal? CodeGenerationQuality { get; set; }
    public ModelRosterCostOptions? Cost { get; set; }
    public ModelRosterCostOptions? CostCap { get; set; }
    public string? EvidenceSource { get; set; }
    public DateTimeOffset? EvidenceObservedAt { get; set; }
    public int? HistoryBudgetCharacters { get; set; }
    public List<string>? Devices { get; set; }
    public Dictionary<string, string>? DeviceModelIds { get; set; }
}

public sealed class ModelRosterCostOptions
{
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public string? Unit { get; set; }
}

public sealed record ModelRosterProvider(
    string Id,
    ModelProviderKind Kind,
    Uri? Endpoint,
    ModelProviderAuthMode? AuthMode,
    string? CredentialReference,
    string? ApiVersion,
    int TimeoutSeconds,
    IReadOnlyList<string> ModelIds,
    string? Region = null,
    int? MaxOutputTokens = null,
    string? TokenScope = null,
    string? ManagedIdentityClientId = null,
    ProviderRecoveryLookup RecoveryLookup = ProviderRecoveryLookup.None,
    string? RecoveryNamespace = null,
    string? MaxOutputTokensParameter = null)
{
    public IReadOnlyList<ModelRosterModel> Models { get; init; } = [];
}

public sealed record ModelRosterModel(
    string ProviderId,
    string ModelId,
    IReadOnlyList<string> Roles,
    string? Description,
    DataClassification MaximumDataClassification,
    ModelCapability Capability,
    ModelCostQuote? CostCap,
    int HistoryBudgetCharacters = ModelRoster.DefaultHistoryBudgetCharacters)
{
    public string RouteId => $"{ProviderId}/{ModelId}";
    public IReadOnlyList<LocalComputeDevice> Devices { get; init; } = [];
    public IReadOnlyDictionary<LocalComputeDevice, string> DeviceModelIds { get; init; } =
        new ReadOnlyDictionary<LocalComputeDevice, string>(new Dictionary<LocalComputeDevice, string>());
}

public sealed record ModelRosterRole(string Name, IReadOnlyList<ModelRosterModel> Priority);

public sealed class ModelRosterValidationException(string message) : InvalidOperationException(message);

/// <summary>
/// A validated, immutable roster of model providers, models and role priorities. It contains credential
/// references only; credentials are resolved at registration time and are never part of the roster.
/// </summary>
public sealed class ModelRoster
{
    public const string ConfigurationSectionPath = "Aegis:ModelRoster";
    public const int MaximumProviders = 32;
    public const int MaximumModels = 256;
    public const int MaximumRoles = 64;
    public const int MaximumRoutesPerRole = 32;

    /// <summary>
    /// Conservative conversation history allowance, in characters (UTF-16 code units) of prior turn text, for a model
    /// that does not configure <c>HistoryBudgetCharacters</c>. Token counts are not available before dispatch.
    /// </summary>
    public const int DefaultHistoryBudgetCharacters = 16_384;

    public const int MaximumHistoryBudgetCharacters = Aegis.Agents.ProviderConversationHistory.MaximumCharacters;

    private static readonly string[] InlineSecretKeys =
        ["ApiKey", "Key", "Secret", "ClientSecret", "Password", "Token", "Credential", "ConnectionString",
         "AccessKey", "AccessKeyId", "SecretKey", "SecretAccessKey", "SessionToken",
         "AwsAccessKeyId", "AwsSecretAccessKey", "AwsSessionToken",
         "AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY", "AWS_SESSION_TOKEN", "AWS_BEARER_TOKEN_BEDROCK"];

    private readonly IReadOnlyDictionary<string, ModelRosterRole> _roles;

    private ModelRoster(
        IReadOnlyList<ModelRosterProvider> providers,
        IReadOnlyList<ModelRosterModel> models,
        IReadOnlyDictionary<string, ModelRosterRole> roles)
    {
        Providers = providers;
        Models = models;
        _roles = roles;
    }

    public IReadOnlyList<ModelRosterProvider> Providers { get; }
    public IReadOnlyList<ModelRosterModel> Models { get; }
    public IReadOnlyCollection<ModelRosterRole> Roles => _roles.Values.ToArray();

    public bool TryGetRole(string role, out ModelRosterRole? value) => _roles.TryGetValue(role, out value);

    public bool TryGetModel(string providerId, string modelId, out ModelRosterModel? value)
    {
        value = Models.FirstOrDefault(model =>
            StringComparer.Ordinal.Equals(model.ProviderId, providerId) &&
            StringComparer.Ordinal.Equals(model.ModelId, modelId));
        return value is not null;
    }

    /// <summary>
    /// Binds and validates <c>Aegis:ModelRoster</c>. Inline secret-like keys under a provider are rejected;
    /// use <c>CredentialReference</c> to name a configuration key supplied by environment or secret store.
    /// </summary>
    public static ModelRoster FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(ConfigurationSectionPath);
        foreach (var provider in section.GetSection("Providers").GetChildren())
        {
            var inline = provider.GetChildren()
                .Select(child => child.Key)
                .FirstOrDefault(key => InlineSecretKeys.Contains(key, StringComparer.OrdinalIgnoreCase));
            if (inline is not null)
            {
                throw new ModelRosterValidationException(
                    $"Roster provider entry {provider.Key} contains an inline secret-like key '{inline}'. " +
                    "Use CredentialReference to name a configuration key supplied by environment or secret store.");
            }
        }

        ModelRosterOptions? options;
        try
        {
            options = section.Get<ModelRosterOptions>();
        }
        catch (InvalidOperationException exception)
        {
            throw new ModelRosterValidationException(
                $"The model roster configuration could not be read: {exception.Message}");
        }

        return Create(options ?? new ModelRosterOptions());
    }

    public static ModelRoster Create(ModelRosterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var roleOptions = options.Roles ?? [];
        var providerOptions = options.Providers ?? [];
        if (providerOptions.Count is 0 or > MaximumProviders)
        {
            throw Invalid($"The roster must configure between 1 and {MaximumProviders} providers.");
        }

        if (roleOptions.Count is 0 or > MaximumRoles)
        {
            throw Invalid($"The roster must define between 1 and {MaximumRoles} roles.");
        }

        var roleNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var role in roleOptions)
        {
            var name = RoleName(role?.Name, "Roles");
            if (!roleNames.Add(name))
            {
                throw Invalid($"Role '{name}' is defined more than once.");
            }
        }

        var providers = new List<ModelRosterProvider>();
        var models = new Dictionary<string, ModelRosterModel>(StringComparer.Ordinal);
        var providerIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var provider in providerOptions)
        {
            if (provider is null)
            {
                throw Invalid("Roster providers cannot contain empty entries.");
            }

            var providerId = Identifier(provider.Id, "provider Id", 64, allowSlash: false);
            if (!providerIds.Add(providerId))
            {
                throw Invalid($"Provider '{providerId}' is configured more than once.");
            }

            var kind = ParseEnum<ModelProviderKind>(provider.Kind, $"provider '{providerId}' Kind");
            ModelProviderAuthMode? authMode = null;
            Uri? endpoint = null;
            string? credentialReference = null;
            string? tokenScope = null;
            if ((provider.TokenScope is not null || provider.ManagedIdentityClientId is not null) &&
                !StringComparer.OrdinalIgnoreCase.Equals(provider.AuthMode, nameof(ModelProviderAuthMode.EntraId)))
            {
                throw Invalid($"Provider '{providerId}' sets TokenScope or ManagedIdentityClientId without AuthMode EntraId.");
            }

            if (kind == ModelProviderKind.Bedrock)
            {
                if (provider.Endpoint is not null || provider.AuthMode is not null ||
                    provider.CredentialReference is not null || provider.ApiVersion is not null)
                {
                    throw Invalid($"Bedrock provider '{providerId}' uses the AWS SDK credential chain and regional endpoint; " +
                                  "do not set Endpoint, AuthMode, CredentialReference or ApiVersion.");
                }

                if (!RegionEndpoint.EnumerableAllRegions.Any(region =>
                    StringComparer.Ordinal.Equals(region.SystemName, provider.Region)))
                {
                    throw Invalid($"Bedrock provider '{providerId}' requires an AWS Region known to the installed SDK.");
                }

                if (provider.MaxOutputTokens is not >= 1 or > BedrockProvider.MaximumOutputTokens)
                {
                    throw Invalid($"Bedrock provider '{providerId}' MaxOutputTokens must be between 1 and " +
                                  $"{BedrockProvider.MaximumOutputTokens}.");
                }
            }
            else if (kind == ModelProviderKind.WindowsMl)
            {
                if (provider.Endpoint is not null || provider.AuthMode is not null ||
                    provider.CredentialReference is not null || provider.ApiVersion is not null ||
                    provider.Region is not null)
                {
                    throw Invalid($"Windows ML provider '{providerId}' does not accept connection or authentication settings.");
                }

                if (provider.MaxOutputTokens is not >= 1 or > 1024 || provider.Models is not { Count: 1 })
                {
                    throw Invalid($"Windows ML provider '{providerId}' requires one model and MaxOutputTokens between 1 and 1024.");
                }
            }
            else if (kind == ModelProviderKind.Anthropic)
            {
                if (provider.AuthMode is not null || provider.Region is not null)
                {
                    throw Invalid($"Anthropic provider '{providerId}' sends its credential as x-api-key and does not accept AuthMode or Region.");
                }

                _ = AnthropicProvider.MessagesEndpoint(provider.Endpoint) ?? throw Invalid(
                    $"Anthropic provider '{providerId}' Endpoint must be an HTTPS API base URL (for example " +
                    "https://api.anthropic.com) without user information, query, fragment or a /v1 path.");
                credentialReference = CredentialReference(provider.CredentialReference, providerId);
                if (provider.ApiVersion is not null && !AnthropicProvider.IsValidApiVersion(provider.ApiVersion))
                {
                    throw Invalid($"Anthropic provider '{providerId}' ApiVersion must be a dated anthropic-version such as " +
                                  $"{AnthropicProvider.DefaultApiVersion}.");
                }

                if (provider.MaxOutputTokens is not >= 1 or > AnthropicProvider.MaximumOutputTokens)
                {
                    throw Invalid($"Anthropic provider '{providerId}' MaxOutputTokens must be between 1 and " +
                                  $"{AnthropicProvider.MaximumOutputTokens}.");
                }

                endpoint = new Uri(provider.Endpoint!);
            }
            else
            {
                if (provider.Region is not null)
                {
                    throw Invalid($"Provider '{providerId}' does not accept Region.");
                }

                if (provider.MaxOutputTokens is not null &&
                    provider.MaxOutputTokens is not >= 1 or > OpenAiCompatibleProvider.MaximumOutputTokens)
                {
                    throw Invalid($"Provider '{providerId}' MaxOutputTokens must be between 1 and " +
                                  $"{OpenAiCompatibleProvider.MaximumOutputTokens}.");
                }

                if (provider.MaxOutputTokensParameter is not null &&
                    (provider.MaxOutputTokens is null ||
                     !OpenAiCompatibleProvider.IsSupportedMaxOutputTokensParameter(provider.MaxOutputTokensParameter)))
                {
                    throw Invalid($"Provider '{providerId}' MaxOutputTokensParameter must be " +
                                  $"'{OpenAiCompatibleProvider.MaxCompletionTokensParameter}' or " +
                                  $"'{OpenAiCompatibleProvider.MaxTokensParameter}' and requires MaxOutputTokens.");
                }

                authMode = ParseEnum<ModelProviderAuthMode>(provider.AuthMode, $"provider '{providerId}' AuthMode");
                endpoint = Endpoint(provider.Endpoint, providerId, kind);
                if (kind != ModelProviderKind.Local && authMode == ModelProviderAuthMode.None)
                {
                    throw Invalid($"{kind} provider '{providerId}' requires Bearer, ApiKeyHeader or EntraId authentication.");
                }

                if (authMode == ModelProviderAuthMode.EntraId)
                {
                    if (kind != ModelProviderKind.Foundry)
                    {
                        throw Invalid($"Provider '{providerId}' can use EntraId only with Kind Foundry.");
                    }

                    if (!string.IsNullOrEmpty(provider.CredentialReference))
                    {
                        throw Invalid($"Entra ID provider '{providerId}' obtains tokens from Azure.Identity and must not set CredentialReference.");
                    }

                    if (!AzureAiTokenScopes.IsSupportedEndpoint(endpoint))
                    {
                        throw Invalid($"Entra ID provider '{providerId}' must use an HTTPS *.openai.azure.com, " +
                                      "*.services.ai.azure.com or *.cognitiveservices.azure.com endpoint on the default port.");
                    }

                    tokenScope = AzureAiTokenScopes.Resolve(endpoint, provider.TokenScope) ?? throw Invalid(
                        $"Entra ID provider '{providerId}' needs TokenScope '{AzureAiTokenScopes.Foundry}' or " +
                        $"'{AzureAiTokenScopes.CognitiveServices}' when the endpoint path does not identify one.");
                    if (provider.ManagedIdentityClientId is not null &&
                        !Guid.TryParseExact(provider.ManagedIdentityClientId, "D", out _))
                    {
                        throw Invalid($"Entra ID provider '{providerId}' ManagedIdentityClientId must be a client ID GUID.");
                    }
                }
                else if (authMode == ModelProviderAuthMode.None)
                {
                    if (!string.IsNullOrEmpty(provider.CredentialReference))
                    {
                        throw Invalid($"Provider '{providerId}' uses no authentication and must not set CredentialReference.");
                    }
                }
                else
                {
                    credentialReference = CredentialReference(provider.CredentialReference, providerId);
                }

                if (provider.ApiVersion is not null &&
                    (provider.ApiVersion.Length is 0 or > 64 ||
                     !provider.ApiVersion.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '.')))
                {
                    throw Invalid($"Provider '{providerId}' has an invalid ApiVersion.");
                }
            }

            if (provider.MaxOutputTokensParameter is not null &&
                kind is not (ModelProviderKind.Local or ModelProviderKind.Foundry or ModelProviderKind.OpenAiCompatible))
            {
                throw Invalid($"Provider '{providerId}' MaxOutputTokensParameter applies only to OpenAI-compatible kinds.");
            }

            var recoveryLookup = provider.RecoveryLookup is null
                ? ProviderRecoveryLookup.None
                : ParseEnum<ProviderRecoveryLookup>(provider.RecoveryLookup, $"provider '{providerId}' RecoveryLookup");
            string? recoveryNamespace = null;
            if (recoveryLookup == ProviderRecoveryLookup.None)
            {
                if (provider.RecoveryNamespace is not null)
                {
                    throw Invalid($"Provider '{providerId}' sets RecoveryNamespace without a RecoveryLookup.");
                }
            }
            else
            {
                if (kind is not (ModelProviderKind.OpenAiCompatible or ModelProviderKind.Foundry) ||
                    endpoint is null || provider.ApiVersion is not null ||
                    !OpenAiCompatibleProvider.SupportsStoredCompletionLookup(endpoint))
                {
                    throw Invalid($"Provider '{providerId}' can use StoredCompletions recovery only as an OpenAiCompatible or " +
                                  "Foundry provider with an OpenAI v1 '/v1/chat/completions' endpoint and no ApiVersion.");
                }

                recoveryNamespace = Identifier(provider.RecoveryNamespace,
                    $"provider '{providerId}' RecoveryNamespace (a non-secret label for the account, project or deployment)",
                    128, allowSlash: false);
            }

            var timeout = provider.TimeoutSeconds ?? 90;
            if (timeout is < 1 or > 600)
            {
                throw Invalid($"Provider '{providerId}' TimeoutSeconds must be between 1 and 600.");
            }

            var modelOptions = provider.Models ?? [];
            if (modelOptions.Count == 0)
            {
                throw Invalid($"Provider '{providerId}' must list at least one model.");
            }

            var modelIds = new List<string>();
            foreach (var model in modelOptions)
            {
                var parsed = Model(model, providerId, kind, roleNames);
                if (!models.TryAdd(parsed.RouteId, parsed))
                {
                    throw Invalid($"Model '{parsed.RouteId}' is configured more than once.");
                }

                modelIds.Add(parsed.ModelId);
            }

            providers.Add(new ModelRosterProvider(
                providerId,
                kind,
                endpoint,
                authMode,
                credentialReference,
                provider.ApiVersion,
                timeout,
                modelIds.AsReadOnly(),
                provider.Region,
                provider.MaxOutputTokens,
                tokenScope,
                provider.ManagedIdentityClientId,
                recoveryLookup,
                recoveryNamespace,
                provider.MaxOutputTokens is null
                    ? null
                    : provider.MaxOutputTokensParameter ?? (kind is ModelProviderKind.Local or ModelProviderKind.Foundry
                        or ModelProviderKind.OpenAiCompatible ? OpenAiCompatibleProvider.MaxCompletionTokensParameter : null))
            {
                Models = modelIds.Select(id => models[$"{providerId}/{id}"]).ToList().AsReadOnly()
            });
        }

        if (models.Count > MaximumModels)
        {
            throw Invalid($"The roster must configure no more than {MaximumModels} models.");
        }

        var roles = new Dictionary<string, ModelRosterRole>(StringComparer.Ordinal);
        foreach (var role in roleOptions)
        {
            var name = role!.Name!;
            var priority = role.Priority ?? [];
            if (priority.Count is 0 or > MaximumRoutesPerRole)
            {
                throw Invalid($"Role '{name}' must list between 1 and {MaximumRoutesPerRole} prioritised routes.");
            }

            var ordered = new List<ModelRosterModel>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var routeId in priority)
            {
                if (routeId is null || !models.TryGetValue(routeId, out var model))
                {
                    throw Invalid($"Role '{name}' prioritises an unknown route '{routeId}'. Use 'providerId/modelId'.");
                }

                if (!seen.Add(routeId))
                {
                    throw Invalid($"Role '{name}' lists route '{routeId}' more than once.");
                }

                if (!model.Roles.Contains(name, StringComparer.Ordinal))
                {
                    throw Invalid($"Role '{name}' prioritises route '{routeId}', which does not declare that role.");
                }

                ordered.Add(model);
            }

            var unprioritised = models.Values.FirstOrDefault(model =>
                model.Roles.Contains(name, StringComparer.Ordinal) && !seen.Contains(model.RouteId));
            if (unprioritised is not null)
            {
                throw Invalid($"Route '{unprioritised.RouteId}' declares role '{name}' but is missing from its priority list.");
            }

            roles.Add(name, new ModelRosterRole(name, ordered.AsReadOnly()));
        }

        return new ModelRoster(
            providers.AsReadOnly(),
            models.Values.ToArray().AsReadOnly(),
            new ReadOnlyDictionary<string, ModelRosterRole>(roles));
    }

    /// <summary>Role names are lowercase operator-defined identifiers such as <c>planning</c> or <c>code</c>.</summary>
    public static bool IsValidRoleName(string? value) =>
        value is { Length: > 0 and <= 64 } &&
        char.IsAsciiLetterLower(value[0]) &&
        value.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) ||
                               character is '-' or '_' or '.');

    private static ModelRosterModel Model(
        ModelRosterModelOptions? model,
        string providerId,
        ModelProviderKind providerKind,
        IReadOnlySet<string> roleNames)
    {
        if (model is null)
        {
            throw Invalid($"Provider '{providerId}' cannot list empty model entries.");
        }

        var modelId = Identifier(model.Id, $"model Id under provider '{providerId}'", 191, allowSlash: true);
        var routeId = $"{providerId}/{modelId}";
        var devices = (model.Devices ?? (providerKind is ModelProviderKind.Local or ModelProviderKind.WindowsMl
                ? ["Cpu"] : []))
            .Select(device => ParseEnum<LocalComputeDevice>(device, $"model '{routeId}' Devices")).ToArray();
        var variants = new Dictionary<LocalComputeDevice, string>();
        foreach (var pair in model.DeviceModelIds ?? [])
        {
            var device = ParseEnum<LocalComputeDevice>(pair.Key, $"model '{routeId}' DeviceModelIds");
            var variant = Identifier(pair.Value, $"model '{routeId}' {device} variant", 191, allowSlash: false);
            if (!devices.Contains(device) || !variants.TryAdd(device, variant))
            {
                throw Invalid($"Model '{routeId}' must map each configured device at most once.");
            }
            var separator = variant.LastIndexOf(':');
            if (separator <= 0 || !int.TryParse(variant.AsSpan(separator + 1), out var version) || version <= 0 ||
                !variant.AsSpan(0, separator).EndsWith($"-{device}", StringComparison.OrdinalIgnoreCase))
            {
                throw Invalid($"Model '{routeId}' requires an exact Foundry Local variant ID ending in '-{device.ToString().ToLowerInvariant()}:<version>'.");
            }
        }

        if (devices.Distinct().Count() != devices.Length ||
            (providerKind is ModelProviderKind.Local or ModelProviderKind.WindowsMl ? devices.Length == 0 : devices.Length != 0) ||
            providerKind != ModelProviderKind.Local && variants.Count != 0 ||
            providerKind == ModelProviderKind.Local && (variants.Count != 0 || devices.Any(device => device != LocalComputeDevice.Cpu)) &&
            (variants.Count != devices.Length || variants.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != variants.Count))
        {
            throw Invalid($"Model '{routeId}' must have a valid device order and unique local model variants for each device when using DeviceModelIds.");
        }
        if (providerKind is ModelProviderKind.WindowsMl or ModelProviderKind.Anthropic && model.SupportsTools is true)
        {
            throw Invalid($"{providerKind} model '{routeId}' does not support tools.");
        }

        if (providerKind == ModelProviderKind.Bedrock &&
            (model.SupportsTools is true ||
             (modelId.StartsWith("arn:", StringComparison.Ordinal) && modelId.Contains(":prompt/", StringComparison.Ordinal))))
        {
            throw Invalid($"Bedrock model '{routeId}' must be an ordinary text model; tools and managed prompt ARNs are not supported.");
        }

        var roles = new List<string>();
        foreach (var role in model.Roles ?? [])
        {
            var name = RoleName(role, $"model '{routeId}' Roles");
            if (!roleNames.Contains(name))
            {
                throw Invalid($"Model '{routeId}' declares unknown role '{name}'.");
            }

            if (roles.Contains(name, StringComparer.Ordinal))
            {
                throw Invalid($"Model '{routeId}' declares role '{name}' more than once.");
            }

            roles.Add(name);
        }

        if (roles.Count == 0)
        {
            throw Invalid($"Model '{routeId}' must declare at least one role.");
        }

        if (model.Description is { Length: > 256 } || model.Description?.Any(char.IsControl) == true)
        {
            throw Invalid($"Model '{routeId}' Description must be at most 256 characters without control characters.");
        }

        // Missing classification fails closed to the lowest ceiling.
        var classification = model.MaximumDataClassification is null
            ? DataClassification.Public
            : ParseEnum<DataClassification>(model.MaximumDataClassification, $"model '{routeId}' MaximumDataClassification");
        if (classification == DataClassification.Unknown)
        {
            throw Invalid($"Model '{routeId}' MaximumDataClassification cannot be Unknown.");
        }

        var historyBudget = model.HistoryBudgetCharacters ?? DefaultHistoryBudgetCharacters;
        if (historyBudget is < 0 or > MaximumHistoryBudgetCharacters)
        {
            throw Invalid($"Model '{routeId}' HistoryBudgetCharacters must be between 0 and {MaximumHistoryBudgetCharacters}.");
        }

        var family = model.Family is null
            ? ModelFamily.Other
            : ParseEnum<ModelFamily>(model.Family, $"model '{routeId}' Family");
        ModelCapability capability;
        ModelCostQuote? cost;
        ModelCostQuote? costCap;
        try
        {
            cost = Cost(model.Cost, routeId, "Cost");
            costCap = Cost(model.CostCap, routeId, "CostCap");
            capability = new ModelCapability(
                providerId,
                modelId,
                family,
                cost,
                model.LatencyMilliseconds,
                model.ContextWindowTokens,
                model.ReasoningQuality,
                providerKind is ModelProviderKind.Bedrock or ModelProviderKind.WindowsMl or ModelProviderKind.Anthropic
                    ? false
                    : model.SupportsTools,
                model.CodeGenerationQuality,
                model.EvidenceSource,
                model.EvidenceObservedAt);
        }
        catch (ArgumentException exception)
        {
            throw Invalid($"Model '{routeId}' has an invalid capability fact: {exception.Message}");
        }

        return new ModelRosterModel(
            providerId,
            modelId,
            roles.AsReadOnly(),
            model.Description,
            classification,
            capability,
            costCap,
            historyBudget)
        {
            Devices = Array.AsReadOnly(devices),
            DeviceModelIds = new ReadOnlyDictionary<LocalComputeDevice, string>(variants)
        };
    }

    private static ModelCostQuote? Cost(ModelRosterCostOptions? cost, string routeId, string name)
    {
        if (cost is null || (cost.Amount is null && cost.Currency is null && cost.Unit is null))
        {
            return null;
        }

        if (cost.Amount is null || cost.Currency is null || cost.Unit is null)
        {
            throw Invalid($"Model '{routeId}' {name} requires Amount, Currency and Unit together.");
        }

        return new ModelCostQuote(cost.Amount.Value, cost.Currency, cost.Unit);
    }

    private static Uri Endpoint(string? value, string providerId, ModelProviderKind kind)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme is not ("https" or "http") ||
            !string.IsNullOrEmpty(endpoint.UserInfo) ||
            !string.IsNullOrEmpty(endpoint.Query) ||
            !string.IsNullOrEmpty(endpoint.Fragment))
        {
            throw Invalid(
                $"Provider '{providerId}' Endpoint must be an absolute HTTP(S) URL without user information, " +
                "query string or fragment (use ApiVersion for api-version).");
        }

        if (kind == ModelProviderKind.Local && !endpoint.IsLoopback)
        {
            throw Invalid($"Local provider '{providerId}' must use a loopback endpoint.");
        }

        if (kind != ModelProviderKind.Local && endpoint.Scheme != "https")
        {
            throw Invalid($"{kind} provider '{providerId}' must use HTTPS.");
        }

        return endpoint;
    }

    private static string CredentialReference(string? value, string providerId)
    {
        if (value is not { Length: > 0 and <= 256 } ||
            !value.All(character => char.IsAsciiLetterOrDigit(character) || character is ':' or '_' or '.' or '-'))
        {
            throw Invalid(
                $"Provider '{providerId}' requires a CredentialReference naming a configuration key " +
                "(letters, digits, ':', '_', '.', '-'), not a secret value.");
        }

        return value;
    }

    private static string RoleName(string? value, string location) =>
        IsValidRoleName(value)
            ? value!
            : throw Invalid(
                $"Invalid role name in {location}: use 1-64 lowercase letters, digits, '-', '_' or '.', starting with a letter.");

    private static string Identifier(string? value, string location, int maximumLength, bool allowSlash)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > maximumLength ||
            value.Any(character =>
                !(char.IsAsciiLetterOrDigit(character) ||
                  character is '.' or '_' or '-' or ':' ||
                  allowSlash && character == '/')))
        {
            throw Invalid($"Invalid {location}.");
        }

        return value;
    }

    private static TEnum ParseEnum<TEnum>(string? value, string location)
        where TEnum : struct, Enum
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !char.IsAsciiLetter(value[0]) ||
            !value.All(char.IsAsciiLetterOrDigit) ||
            !Enum.TryParse<TEnum>(value, ignoreCase: true, out var parsed))
        {
            throw Invalid($"Invalid {location}: expected one of {string.Join(", ", Enum.GetNames<TEnum>())}.");
        }

        return parsed;
    }

    private static ModelRosterValidationException Invalid(string message) => new(message);
}

public static class ModelDataClassification
{
    /// <summary>
    /// A route may receive a request only when the request's classification is at or below the route's ceiling.
    /// An <see cref="DataClassification.Unknown"/> request is treated as <see cref="DataClassification.Restricted"/>.
    /// </summary>
    public static bool Permits(DataClassification routeMaximum, DataClassification request) =>
        Rank(routeMaximum) is { } maximum && Rank(Effective(request)) is { } requested && requested <= maximum;

    public static DataClassification Effective(DataClassification request) =>
        request == DataClassification.Unknown || !Enum.IsDefined(request) ? DataClassification.Restricted : request;

    public static DataClassification Higher(DataClassification left, DataClassification right) =>
        Rank(Effective(left)) >= Rank(Effective(right)) ? Effective(left) : Effective(right);

    private static int? Rank(DataClassification classification) =>
        classification switch
        {
            DataClassification.Public => 0,
            DataClassification.Internal => 1,
            DataClassification.Confidential => 2,
            DataClassification.Restricted => 3,
            _ => null
        };
}
