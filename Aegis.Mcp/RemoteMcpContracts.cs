namespace Aegis.Mcp;

public enum McpRemoteAuthMode
{
    None,
    Bearer,
    Header
}

public static class McpProtocolVersions
{
    /// <summary>Stateless revision: per-request <c>_meta</c> and request metadata headers, no sessions.</summary>
    public const string Current = "2026-07-28";

    /// <summary>Handshake revisions: <c>initialize</c>, optional <c>Mcp-Session-Id</c> and session termination.</summary>
    public const string Legacy20251125 = "2025-11-25";

    public const string Legacy20250618 = "2025-06-18";

    public static bool IsSupported(string? version) =>
        version is Current or Legacy20251125 or Legacy20250618;

    public static bool RequiresInitialisation(string version) => version is not Current;
}

/// <summary>
/// Operator declaration of one remote tool. The input schema is pinned by the operator and never
/// replaced by a schema advertised by the remote server; an opt-in drift check may only compare them.
/// </summary>
public sealed record McpRemoteToolDefinition(string ToolId, string Name, string Description, string InputSchemaJson);

public sealed record McpRemoteToolBinding(McpCapability Capability, McpInputSchema InputSchema);

/// <summary>
/// Explicit registration of one remote MCP server at a fixed HTTPS origin. Credentials are never part
/// of the registration: <see cref="CredentialReference"/> names an external configuration or secret key.
/// </summary>
public sealed record McpRemoteServerRegistration
{
    public const int DefaultTimeoutSeconds = 30;
    public const int DefaultMaximumResponseBytes = 1_048_576;
    public const int MaximumResponseBytesLimit = 4_194_304;
    public const int MaximumTools = 64;

    private static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Accept", "Authorization", "Connection", "Content-Length", "Content-Type", "Cookie", "Host",
        "Keep-Alive", "MCP-Protocol-Version", "Mcp-Method", "Mcp-Name", "Mcp-Session-Id", "Origin",
        "Proxy-Authorization", "TE", "Trailer", "Transfer-Encoding", "Upgrade"
    };

    public McpRemoteServerRegistration(
        McpServerDescriptor descriptor,
        Uri endpoint,
        IEnumerable<McpRemoteToolDefinition> tools,
        string protocolVersion = McpProtocolVersions.Current,
        McpRemoteAuthMode authMode = McpRemoteAuthMode.Bearer,
        string? credentialReference = null,
        string? credentialHeaderName = null,
        bool allowPrivateNetwork = false,
        int timeoutSeconds = DefaultTimeoutSeconds,
        int maximumResponseBytes = DefaultMaximumResponseBytes,
        bool verifyToolDefinitions = false,
        DateOnly? toolDefinitionsPinnedOn = null)
    {
        Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        Endpoint = McpEndpointPolicy.ValidateEndpoint(endpoint, allowPrivateNetwork);
        if (!McpProtocolVersions.IsSupported(protocolVersion))
        {
            throw new ArgumentException("The MCP protocol version is not supported.", nameof(protocolVersion));
        }

        if (!Enum.IsDefined(authMode))
        {
            throw new ArgumentOutOfRangeException(nameof(authMode));
        }

        if (authMode == McpRemoteAuthMode.None)
        {
            if (credentialReference is not null || credentialHeaderName is not null)
            {
                throw new ArgumentException("Unauthenticated MCP servers must not declare credentials.", nameof(credentialReference));
            }
        }
        else if (!IsConfigurationKey(credentialReference))
        {
            throw new ArgumentException(
                "Authenticated MCP servers require a CredentialReference naming a configuration key, not a credential value.",
                nameof(credentialReference));
        }

        if (authMode == McpRemoteAuthMode.Header)
        {
            if (string.IsNullOrEmpty(credentialHeaderName) || credentialHeaderName.Length > 64 ||
                credentialHeaderName.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-') ||
                ReservedHeaders.Contains(credentialHeaderName) ||
                credentialHeaderName.StartsWith("Mcp-", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("The credential header name must be a non-reserved HTTP token.", nameof(credentialHeaderName));
            }
        }
        else if (credentialHeaderName is not null)
        {
            throw new ArgumentException("A credential header name is used only with Header authentication.", nameof(credentialHeaderName));
        }

        if (timeoutSeconds is < 1 or > 300)
        {
            throw new ArgumentOutOfRangeException(nameof(timeoutSeconds), "Timeouts must be between 1 and 300 seconds.");
        }

        if (maximumResponseBytes is < 1_024 or > MaximumResponseBytesLimit)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumResponseBytes));
        }

        ArgumentNullException.ThrowIfNull(tools);
        var bindings = new Dictionary<string, McpRemoteToolBinding>(StringComparer.Ordinal);
        foreach (var tool in tools)
        {
            ArgumentNullException.ThrowIfNull(tool);
            var inputSchema = McpInputSchema.Parse(tool.InputSchemaJson);
            var capability = new McpCapability(descriptor.ServerId, tool.ToolId, tool.Name, tool.Description, tool.InputSchemaJson);
            if (!bindings.TryAdd(tool.ToolId, new McpRemoteToolBinding(capability, inputSchema)))
            {
                throw new ArgumentException("Remote MCP tool identifiers must be unique per server.", nameof(tools));
            }
        }

        if (bindings.Count is 0 or > MaximumTools)
        {
            throw new ArgumentException($"Declare between one and {MaximumTools} remote tools.", nameof(tools));
        }

        ProtocolVersion = protocolVersion;
        AuthMode = authMode;
        CredentialReference = credentialReference;
        CredentialHeaderName = credentialHeaderName;
        AllowPrivateNetwork = allowPrivateNetwork;
        Timeout = TimeSpan.FromSeconds(timeoutSeconds);
        MaximumResponseBytes = maximumResponseBytes;
        VerifyToolDefinitions = verifyToolDefinitions;
        ToolDefinitionsPinnedOn = toolDefinitionsPinnedOn;
        Tools = bindings;
    }

    public McpServerDescriptor Descriptor { get; }
    public string ServerId => Descriptor.ServerId;
    public Uri Endpoint { get; }
    public string ProtocolVersion { get; }
    public McpRemoteAuthMode AuthMode { get; }
    public string? CredentialReference { get; }
    public string? CredentialHeaderName { get; }
    public bool AllowPrivateNetwork { get; }
    public TimeSpan Timeout { get; }
    public int MaximumResponseBytes { get; }

    /// <summary>
    /// When true, each governed call first reads the server's advertised <c>tools/list</c> and refuses to
    /// call the tool unless exactly one advertised definition matches the pinned name and input schema.
    /// The advertised list is only compared, never imported.
    /// </summary>
    public bool VerifyToolDefinitions { get; }

    /// <summary>
    /// Optional operator record of when the pinned tool definitions were last confirmed against the server's
    /// documentation or advertised list. Informational only; it never relaxes drift checks.
    /// </summary>
    public DateOnly? ToolDefinitionsPinnedOn { get; }

    public IReadOnlyDictionary<string, McpRemoteToolBinding> Tools { get; }

    public static bool IsConfigurationKey(string? value) =>
        value is { Length: > 0 and <= 256 } &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is ':' or '_' or '.' or '-');
}

/// <summary>
/// Transport-neutral request. <see cref="Metadata"/> carries MCP request metadata (for example
/// <c>MCP-Protocol-Version</c>, <c>Mcp-Method</c> and <c>Mcp-Name</c>), which HTTP mirrors as headers.
/// </summary>
public sealed record McpTransportRequest(
    string ServerId,
    McpTransportOperation Operation,
    ReadOnlyMemory<byte> Body,
    IReadOnlyDictionary<string, string> Metadata,
    string? SessionId = null);

public enum McpTransportOperation
{
    Send,
    CloseSession
}

public sealed record McpTransportResponse(IReadOnlyList<ReadOnlyMemory<byte>> Messages, string? SessionId = null);

public enum McpTransportFailure
{
    /// <summary>The request was definitely not transmitted to the server.</summary>
    NotSent,

    /// <summary>The server refused the request without processing it (for example 4xx or a redirect).</summary>
    Rejected,

    /// <summary>The request may have been processed but no usable response arrived.</summary>
    Unavailable,

    /// <summary>A response arrived but violated the transport contract.</summary>
    InvalidResponse
}

/// <summary>
/// A fixed-code transport failure. Messages never contain endpoint credentials, payloads or response text.
/// </summary>
public sealed class McpTransportException : Exception
{
    public McpTransportException(McpTransportFailure failure, string code, Exception? innerException = null)
        : base($"The MCP transport failed: {failure} ({code}).", innerException)
    {
        if (!Enum.IsDefined(failure))
        {
            throw new ArgumentOutOfRangeException(nameof(failure));
        }

        McpValidation.Identifier(code, nameof(code), 64);
        Failure = failure;
        Code = code;
    }

    public McpTransportFailure Failure { get; }
    public string Code { get; }
}

public interface IMcpTransport
{
    ValueTask<McpTransportResponse> SendAsync(McpTransportRequest request, CancellationToken cancellationToken = default);
}
