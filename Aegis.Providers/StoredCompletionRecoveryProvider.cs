using System.Security.Cryptography;
using System.Text.Json;
using Aegis.Agents;

namespace Aegis.Providers;

/// <summary>
/// Wraps an OpenAI-compatible adapter that stores completions with Aegis operation metadata and exposes a read-only,
/// operation-scoped lookup through <see cref="IProviderOperationReconciler"/>. Only this wrapper is a reconciler, so
/// providers without the opt-in keep their existing recovery namespace (none) and ledger fingerprints.
/// </summary>
public sealed class StoredCompletionRecoveryProvider : IExecutionProvider, IProviderOperationReconciler
{
    private readonly OpenAiCompatibleProvider _inner;

    public StoredCompletionRecoveryProvider(OpenAiCompatibleProvider inner, string recoveryNamespace)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        if (string.IsNullOrWhiteSpace(recoveryNamespace) || recoveryNamespace.Length > 256 ||
            recoveryNamespace.Any(char.IsControl))
        {
            throw new ArgumentException("A bounded, non-secret recovery namespace is required.", nameof(recoveryNamespace));
        }

        RecoveryNamespace = recoveryNamespace;
    }

    public string ProviderId => _inner.ProviderId;
    public ProviderCapabilities Capabilities => _inner.Capabilities;
    public string RecoveryNamespace { get; }

    public ValueTask<ProviderExecutionResponse> ExecuteAsync(
        ProviderExecutionRequest request, CancellationToken cancellationToken = default) =>
        _inner.ExecuteAsync(request, cancellationToken);

    public ValueTask<ProviderOperationResult?> RetrieveAsync(
        ProviderOperationKey key, string modelId, CancellationToken cancellationToken = default) =>
        _inner.RetrieveStoredCompletionAsync(key, modelId, cancellationToken);

    /// <summary>
    /// Derives the non-secret namespace from the operator-declared namespace and every configured element of the
    /// account, deployment and key domain that Aegis can see without reading a secret: provider ID, endpoint,
    /// authentication mode, credential reference name, token scope and managed identity client ID.
    /// </summary>
    public static string ComposeNamespace(ModelRosterProvider provider, string operatorNamespace)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var binding = JsonSerializer.SerializeToUtf8Bytes(new
        {
            operatorNamespace,
            provider.Id,
            endpoint = provider.Endpoint?.AbsoluteUri,
            authMode = provider.AuthMode?.ToString(),
            provider.CredentialReference,
            provider.TokenScope,
            provider.ManagedIdentityClientId
        });
        return "openai-stored-completions:v1:" + Convert.ToHexString(SHA256.HashData(binding));
    }
}
