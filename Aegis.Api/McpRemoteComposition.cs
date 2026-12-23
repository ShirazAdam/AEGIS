using Aegis.Mcp;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Aegis.Api;

/// <summary>
/// Opt-in composition of explicitly registered remote MCP servers from <c>Aegis:Mcp:RemoteServers</c>.
/// Nothing is registered when the section is absent. Registration is validated at startup without any
/// network access: endpoints must be fixed HTTPS origins, tool input schemas are pinned, unknown keys
/// (including inline credentials) are rejected, and credentials are only references to configuration or
/// secret-store keys that are resolved for each request. Invocation stays behind <see cref="IMcpRegistry"/>.
/// </summary>
public static class McpRemoteComposition
{
    public const string RemoteServersPath = "Aegis:Mcp:RemoteServers";
    public const int MaximumServers = 32;

    private static readonly HashSet<string> ServerKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ServerId", "Name", "Description", "Endpoint", "ProtocolVersion", "AuthMode", "CredentialReference",
        "CredentialHeaderName", "AllowPrivateNetwork", "TimeoutSeconds", "MaximumResponseBytes", "VerifyToolDefinitions",
        "Tools"
    };

    private static readonly HashSet<string> ToolKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ToolId", "Name", "Description", "InputSchema"
    };

    public static IServiceCollection AddAegisRemoteMcp(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(RemoteServersPath);
        if (!section.Exists())
        {
            return services;
        }

        var registrations = ReadRegistrations(configuration, section);
        if (registrations.Count == 0)
        {
            return services;
        }

        services.TryAddSingleton(_ => new McpHttpTransport(registrations, reference => configuration[reference]));
        services.TryAddSingleton<IMcpTransport>(provider => provider.GetRequiredService<McpHttpTransport>());
        foreach (var registration in registrations)
        {
            services.AddSingleton<IMcpServer>(provider =>
                new RemoteMcpServer(registration, provider.GetRequiredService<IMcpTransport>()));
        }

        return services;
    }

    private static List<McpRemoteServerRegistration> ReadRegistrations(
        IConfiguration configuration,
        IConfigurationSection section)
    {
        var servers = section.GetChildren().ToArray();
        if (servers.Length > MaximumServers)
        {
            throw new InvalidOperationException($"Configure at most {MaximumServers} remote MCP servers.");
        }

        var registrations = new List<McpRemoteServerRegistration>(servers.Length);
        var serverIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var server in servers)
        {
            RejectUnknownKeys(server, ServerKeys, $"Remote MCP server entry {server.Key}");
            var serverId = server["ServerId"] ?? string.Empty;
            var tools = new List<McpRemoteToolDefinition>();
            foreach (var tool in server.GetSection("Tools").GetChildren())
            {
                RejectUnknownKeys(tool, ToolKeys, $"Remote MCP server entry {server.Key} tool {tool.Key}");
                tools.Add(new McpRemoteToolDefinition(
                    tool["ToolId"] ?? string.Empty,
                    tool["Name"] ?? string.Empty,
                    tool["Description"] ?? string.Empty,
                    tool["InputSchema"] ?? string.Empty));
            }

            McpRemoteServerRegistration registration;
            try
            {
                registration = new McpRemoteServerRegistration(
                    new McpServerDescriptor(serverId, server["Name"] ?? string.Empty, server["Description"] ?? string.Empty),
                    ParseEndpoint(server["Endpoint"]),
                    tools,
                    server["ProtocolVersion"] ?? McpProtocolVersions.Current,
                    ParseAuthMode(server["AuthMode"]),
                    server["CredentialReference"],
                    server["CredentialHeaderName"],
                    server.GetValue("AllowPrivateNetwork", false),
                    server.GetValue("TimeoutSeconds", McpRemoteServerRegistration.DefaultTimeoutSeconds),
                    server.GetValue("MaximumResponseBytes", McpRemoteServerRegistration.DefaultMaximumResponseBytes),
                    server.GetValue("VerifyToolDefinitions", false));
            }
            catch (ArgumentException exception)
            {
                throw new InvalidOperationException(
                    $"Remote MCP server entry {server.Key} is invalid: {exception.Message}");
            }

            if (!serverIds.Add(registration.ServerId))
            {
                throw new InvalidOperationException($"Remote MCP server '{registration.ServerId}' is configured more than once.");
            }

            if (registration.CredentialReference is { } reference && string.IsNullOrWhiteSpace(configuration[reference]))
            {
                throw new InvalidOperationException(
                    $"Remote MCP server '{registration.ServerId}' credential reference '{reference}' did not resolve to a value. " +
                    "Supply it through an environment variable or secret store, not a committed file.");
            }

            registrations.Add(registration);
        }

        return registrations;
    }

    private static void RejectUnknownKeys(IConfigurationSection section, HashSet<string> allowed, string label)
    {
        var unknown = section.GetChildren().Select(child => child.Key).FirstOrDefault(key => !allowed.Contains(key));
        if (unknown is not null)
        {
            throw new InvalidOperationException(
                $"{label} contains the unsupported key '{unknown}'. Credentials must be supplied through CredentialReference.");
        }
    }

    private static Uri ParseEndpoint(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var endpoint)
            ? endpoint
            : throw new ArgumentException("Endpoint must be an absolute HTTPS URL.");

    private static McpRemoteAuthMode ParseAuthMode(string? value) =>
        value is null
            ? McpRemoteAuthMode.Bearer
            : Enum.TryParse<McpRemoteAuthMode>(value, ignoreCase: false, out var parsed) &&
              StringComparer.Ordinal.Equals(parsed.ToString(), value)
                ? parsed
                : throw new ArgumentException("AuthMode must be None, Bearer or Header.");
}
