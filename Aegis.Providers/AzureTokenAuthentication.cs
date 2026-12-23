using Azure.Core;
using Azure.Identity;

namespace Aegis.Providers;

/// <summary>
/// Microsoft Entra ID token scopes accepted for Microsoft Foundry and Azure OpenAI endpoints. Tokens are bearer
/// credentials for every resource in their audience, so they are sent only to Azure AI hosts in the public cloud.
/// </summary>
public static class AzureAiTokenScopes
{
    /// <summary>Foundry and Azure OpenAI v1 (<c>/openai/v1/</c>) and Foundry project (<c>/api/projects/</c>) endpoints.</summary>
    public const string Foundry = "https://ai.azure.com/.default";

    /// <summary>Azure OpenAI deployment endpoints that use an <c>api-version</c> query (<c>/openai/deployments/</c>).</summary>
    public const string CognitiveServices = "https://cognitiveservices.azure.com/.default";

    private static readonly string[] HostSuffixes =
        [".openai.azure.com", ".services.ai.azure.com", ".cognitiveservices.azure.com"];

    public static bool IsSupportedScope(string? scope) =>
        StringComparer.Ordinal.Equals(scope, Foundry) || StringComparer.Ordinal.Equals(scope, CognitiveServices);

    /// <summary>Returns true only for HTTPS endpoints on public-cloud Foundry or Azure OpenAI hosts.</summary>
    public static bool IsSupportedEndpoint(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return endpoint.Scheme == Uri.UriSchemeHttps &&
               endpoint.IsDefaultPort &&
               string.IsNullOrEmpty(endpoint.UserInfo) &&
               HostSuffixes.Any(suffix =>
                   endpoint.IdnHost.Length > suffix.Length &&
                   endpoint.IdnHost.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Selects the documented scope for the endpoint path, or validates an explicit override. Returns null when the
    /// path is not recognised and no supported scope was configured.
    /// </summary>
    public static string? Resolve(Uri endpoint, string? configuredScope)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (configuredScope is not null)
        {
            return IsSupportedScope(configuredScope) ? configuredScope : null;
        }

        var path = endpoint.AbsolutePath;
        if (path.Contains("/openai/v1/", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("/api/projects/", StringComparison.OrdinalIgnoreCase))
        {
            return Foundry;
        }

        return path.Contains("/openai/deployments/", StringComparison.OrdinalIgnoreCase) ? CognitiveServices : null;
    }
}

/// <summary>
/// Creates the Azure.Identity credential for an Entra ID roster provider. Replace the registration to inject a
/// test credential or a host-specific credential chain.
/// </summary>
public interface IAzureTokenCredentialFactory
{
    TokenCredential Create(string providerId, string? managedIdentityClientId);
}

/// <summary>
/// Uses a user-assigned managed identity when a client ID is configured; otherwise <see cref="DefaultAzureCredential"/>
/// (environment, workload identity, managed identity and developer sign-in, without interactive browser prompts).
/// </summary>
public sealed class AzureIdentityTokenCredentialFactory : IAzureTokenCredentialFactory
{
    public TokenCredential Create(string providerId, string? managedIdentityClientId) =>
        managedIdentityClientId is null
            ? new DefaultAzureCredential()
            : new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(managedIdentityClientId));
}
