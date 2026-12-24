using Aegis.Agents;
using Aegis.Governance;
using Amazon;
using Amazon.BedrockRuntime;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Aegis.Providers;

public static class ModelRosterServiceCollectionExtensions
{
    public const string HttpClientNamePrefix = "Aegis.ModelRoster.";

    public static string HttpClientName(string providerId) => HttpClientNamePrefix + providerId;

    /// <summary>
    /// Validates <c>Aegis:ModelRoster</c>, resolves HTTP provider credential references from configuration
    /// and registers one adapter per provider, the roster,
    /// the capability router over the roster's operator-supplied facts and the role router/executor.
    /// Configuration errors, including unresolved credentials, fail at registration.
    /// </summary>
    public static ModelRoster AddAegisModelRoster(this IServiceCollection services, IConfiguration configuration) =>
        services.AddAegisModelRoster(configuration, null);

    public static ModelRoster AddAegisModelRoster(this IServiceCollection services, IConfiguration configuration,
        Func<ModelRosterProvider, Func<IServiceProvider, IExecutionProvider>>? windowsMlFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var roster = ModelRoster.FromConfiguration(configuration);
        foreach (var provider in roster.Providers)
        {
            if (provider.Kind == ModelProviderKind.WindowsMl)
            {
                if (windowsMlFactory is null)
                {
                    throw new ModelRosterValidationException(
                        $"Windows ML provider '{provider.Id}' requires explicit host registration.");
                }

                services.AddSingleton(windowsMlFactory(provider));
                services.AddSingleton<ILocalDeviceRuntime>(serviceProvider =>
                    new DeviceRuntimeRegistration(provider.Id, serviceProvider));
                continue;
            }

            if (provider.Kind == ModelProviderKind.Bedrock)
            {
                services.AddKeyedSingleton<IAmazonBedrockRuntime>(provider.Id, (_, _) =>
                    new AmazonBedrockRuntimeClient(new AmazonBedrockRuntimeConfig
                    {
                        RegionEndpoint = RegionEndpoint.GetBySystemName(provider.Region!),
                        AuthSchemePreference = ["sigv4"],
                        IgnoreConfiguredEndpointUrls = true,
                        AllowAutoRedirect = false,
                        MaxErrorRetry = 0,
                        MaxStaleConnectionRetries = 0,
                        DisableClockSkewCorrection = true,
                        DisableLogging = true
                    }));
                services.AddSingleton<IExecutionProvider>(serviceProvider => new BedrockProvider(
                    serviceProvider.GetRequiredKeyedService<IAmazonBedrockRuntime>(provider.Id),
                    provider.Id,
                    provider.ModelIds,
                    provider.MaxOutputTokens!.Value,
                    provider.TimeoutSeconds));
                continue;
            }

            var credential = ResolveCredential(provider, configuration);
            services.AddHttpClient(HttpClientName(provider.Id))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
            if (provider.AuthMode == ModelProviderAuthMode.EntraId)
            {
                services.TryAddSingleton<IAzureTokenCredentialFactory, AzureIdentityTokenCredentialFactory>();
            }

            services.AddSingleton<IExecutionProvider>(serviceProvider => CreateAdapter(
                provider,
                credential,
                serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName(provider.Id)),
                provider.AuthMode == ModelProviderAuthMode.EntraId
                    ? serviceProvider.GetRequiredService<IAzureTokenCredentialFactory>()
                        .Create(provider.Id, provider.ManagedIdentityClientId)
                    : null));
            if (provider.Kind == ModelProviderKind.Local && provider.Models.Any(model => model.DeviceModelIds.Count != 0))
            {
                services.AddSingleton<ILocalDeviceRuntime>(serviceProvider =>
                    new DeviceRuntimeRegistration(provider.Id, serviceProvider));
            }
        }

        services.AddSingleton(roster);
        services.AddAegisModelRouting(roster.Models.Select(model => model.Capability));
        services.TryAddSingleton<IModelAuthorisation>(serviceProvider =>
            new OperationAuthorisation(serviceProvider.GetRequiredService<IAuthorisationService>()));
        services.TryAddSingleton<RoleModelRouter>();
        services.TryAddSingleton<RoleRoutedModelExecutor>();
        return roster;
    }

    private sealed class DeviceRuntimeRegistration(string providerId, IServiceProvider services) : ILocalDeviceRuntime
    {
        public string ProviderId => providerId;

        public ValueTask<IReadOnlyList<LocalDeviceCheck>> InspectAsync(ModelRosterModel model, bool infer, CancellationToken token) =>
            services.GetServices<IExecutionProvider>().First(provider => provider.ProviderId == providerId) is ILocalDeviceRuntime runtime
                ? runtime.InspectAsync(model, infer, token)
                : ValueTask.FromResult<IReadOnlyList<LocalDeviceCheck>>(LocalDeviceChecks.Unreported());
    }

    private static string? ResolveCredential(ModelRosterProvider provider, IConfiguration configuration)
    {
        if (provider.AuthMode is ModelProviderAuthMode.None or ModelProviderAuthMode.EntraId)
        {
            return null;
        }

        var credential = configuration[provider.CredentialReference!];
        if (string.IsNullOrWhiteSpace(credential))
        {
            throw new ModelRosterValidationException(
                $"Provider '{provider.Id}' credential reference '{provider.CredentialReference}' did not resolve to a value. " +
                "Supply it through an environment variable or secret store, not a committed file.");
        }

        return credential;
    }

    private static IExecutionProvider CreateAdapter(
        ModelRosterProvider provider,
        string? credential,
        HttpClient httpClient,
        Azure.Core.TokenCredential? tokenCredential) =>
        provider.Kind switch
        {
            ModelProviderKind.Local or ModelProviderKind.Foundry or ModelProviderKind.OpenAiCompatible =>
                OpenAiCompatible(provider, credential, httpClient, tokenCredential),
            ModelProviderKind.Anthropic => new AnthropicProvider(
                httpClient,
                Options.Create(new AnthropicProviderOptions
                {
                    ProviderId = provider.Id,
                    BaseUrl = provider.Endpoint!.AbsoluteUri,
                    ApiKey = credential!,
                    ApiVersion = provider.ApiVersion ?? AnthropicProvider.DefaultApiVersion,
                    MaxOutputTokens = provider.MaxOutputTokens!.Value,
                    ModelIds = provider.ModelIds.ToArray(),
                    TimeoutSeconds = provider.TimeoutSeconds
                })),
            _ => throw new ModelRosterValidationException($"Provider kind '{provider.Kind}' has no adapter.")
        };

    private static IExecutionProvider OpenAiCompatible(
        ModelRosterProvider provider,
        string? credential,
        HttpClient httpClient,
        Azure.Core.TokenCredential? tokenCredential)
    {
        var lookup = provider.RecoveryLookup == ProviderRecoveryLookup.StoredCompletions;
        var adapter = new OpenAiCompatibleProvider(
            httpClient,
            Options.Create(new OpenAiCompatibleProviderOptions
            {
                ProviderId = provider.Id,
                Endpoint = provider.Endpoint!.AbsoluteUri,
                ApiKey = credential ?? string.Empty,
                AuthMode = provider.AuthMode!.Value,
                ApiVersion = provider.ApiVersion,
                ModelIds = provider.ModelIds.ToArray(),
                TimeoutSeconds = provider.TimeoutSeconds,
                TokenScope = provider.TokenScope,
                StoreCompletionsForRecovery = lookup,
                MaxOutputTokens = provider.MaxOutputTokens,
                MaxOutputTokensParameter = provider.MaxOutputTokensParameter ?? OpenAiCompatibleProvider.MaxCompletionTokensParameter
            }),
            tokenCredential);
        if (lookup)
        {
            return new StoredCompletionRecoveryProvider(adapter,
                StoredCompletionRecoveryProvider.ComposeNamespace(provider, provider.RecoveryNamespace!));
        }

        return provider.Kind == ModelProviderKind.Local &&
            provider.Models.Any(model => model.DeviceModelIds.Count != 0)
            ? new FoundryLocalDeviceProvider(provider, adapter, httpClient)
            : adapter;
    }
}
