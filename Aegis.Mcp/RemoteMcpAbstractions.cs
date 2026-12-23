namespace Aegis.Mcp;

/// <summary>
/// Resolves a remote MCP <see cref="McpRemoteServerRegistration.CredentialReference"/> to its secret value
/// for a single request. Implementations read an external configuration or secret store; the value is never
/// cached in a registration, logged or placed in a URL. Returning <see langword="null"/> or an empty value
/// means the credential is unavailable and the request is not sent.
/// </summary>
public interface IMcpCredentialResolver
{
    string? Resolve(string credentialReference);
}

/// <summary>Adapts a delegate, such as a configuration indexer, to <see cref="IMcpCredentialResolver"/>.</summary>
public sealed class DelegateMcpCredentialResolver(Func<string, string?> resolve) : IMcpCredentialResolver
{
    private readonly Func<string, string?> _resolve = resolve ?? throw new ArgumentNullException(nameof(resolve));

    public string? Resolve(string credentialReference) => _resolve(credentialReference);
}

/// <summary>
/// Supplies the validated remote MCP server registrations, including each server's descriptor, endpoint,
/// transport settings, credential reference and operator-pinned tool schemas. The default source reads
/// <c>Aegis:Mcp:RemoteServers</c>; replacing a server is a change to that source, not to its consumers.
/// </summary>
public interface IMcpServerRegistrationSource
{
    IReadOnlyList<McpRemoteServerRegistration> GetRegistrations();
}

/// <summary>A fixed, already-validated set of registrations.</summary>
public sealed class StaticMcpServerRegistrationSource : IMcpServerRegistrationSource
{
    private readonly IReadOnlyList<McpRemoteServerRegistration> _registrations;

    public StaticMcpServerRegistrationSource(IEnumerable<McpRemoteServerRegistration> registrations)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        var list = registrations.ToArray();
        if (list.Any(registration => registration is null))
        {
            throw new ArgumentException("Registrations cannot contain null entries.", nameof(registrations));
        }

        if (list.Select(registration => registration.ServerId).Distinct(StringComparer.Ordinal).Count() != list.Length)
        {
            throw new ArgumentException("Remote MCP server identifiers must be unique.", nameof(registrations));
        }

        _registrations = list;
    }

    public IReadOnlyList<McpRemoteServerRegistration> GetRegistrations() => _registrations;
}
