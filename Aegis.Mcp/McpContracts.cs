using System.Text.Json;
using Aegis.Governance;

namespace Aegis.Mcp;

public sealed record McpCapability
{
    public string ServerId { get; }
    public string ToolId { get; }
    public string Name { get; }
    public string Description { get; }
    public string? InputSchemaJson { get; }

    public McpCapability(
        string serverId,
        string toolId,
        string name,
        string description,
        string? inputSchemaJson = null)
    {
        McpValidation.Identifier(serverId, nameof(serverId), 64);
        McpValidation.Identifier(toolId, nameof(toolId), 128);
        Name = McpValidation.DisplayText(name, nameof(name), 128);
        Description = McpValidation.DisplayText(description, nameof(description), 2_048);
        if (inputSchemaJson is { Length: > 65_536 } ||
            inputSchemaJson?.Any(char.IsControl) == true)
        {
            throw new ArgumentException("MCP input schemas must be bounded and contain no control characters.", nameof(inputSchemaJson));
        }

        if (inputSchemaJson is not null)
        {
            using var schema = JsonDocument.Parse(inputSchemaJson);
            if (schema.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("MCP input schemas must be JSON objects.", nameof(inputSchemaJson));
            }
        }

        ServerId = serverId;
        ToolId = toolId;
        InputSchemaJson = inputSchemaJson;
    }
}

public sealed record McpServerDescriptor
{
    public string ServerId { get; }
    public string Name { get; }
    public string Description { get; }

    public McpServerDescriptor(string serverId, string name, string description)
    {
        McpValidation.Identifier(serverId, nameof(serverId), 64);
        ServerId = serverId;
        Name = McpValidation.DisplayText(name, nameof(name), 128);
        Description = McpValidation.DisplayText(description, nameof(description), 2_048);
    }
}

public sealed class McpExecutionContext
{
    internal McpExecutionContext(
        ExecutionScope scope,
        AgentIdentity agentIdentity,
        string serverId,
        string toolId,
        Guid operationId)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(agentIdentity);
        if (!scope.IsAuthenticated ||
            scope.TenantId != agentIdentity.TenantId ||
            !StringComparer.Ordinal.Equals(scope.SubjectId, agentIdentity.SubjectId))
        {
            throw new InvalidOperationException("MCP execution identity must match the authenticated tenant and subject.");
        }

        McpValidation.Identifier(serverId, nameof(serverId), 64);
        McpValidation.Identifier(toolId, nameof(toolId), 128);
        if (operationId == Guid.Empty)
        {
            throw new ArgumentException("MCP execution requires an operation identifier.", nameof(operationId));
        }

        TenantId = scope.TenantId;
        ExecutionId = scope.ExecutionId;
        SubjectId = scope.SubjectId;
        AgentId = agentIdentity.AgentId;
        ServerId = serverId;
        ToolId = toolId;
        OperationId = operationId;
    }

    public Guid TenantId { get; }
    public Guid ExecutionId { get; }
    public string SubjectId { get; }
    public string AgentId { get; }
    public string ServerId { get; }
    public string ToolId { get; }
    public Guid OperationId { get; }
}

public enum McpToolOutcome
{
    Failed,
    Uncertain
}

public sealed class McpToolInvocationException : Exception
{
    public Guid OperationId { get; }
    public string ServerId { get; }
    public string ToolId { get; }
    public McpToolOutcome Outcome { get; }
    public string ErrorCode { get; }

    public McpToolInvocationException(
        Guid operationId,
        string serverId,
        string toolId,
        McpToolOutcome outcome,
        string errorCode,
        string message,
        Exception? innerException = null)
        : base(message, innerException)
    {
        if (operationId == Guid.Empty)
        {
            throw new ArgumentException("An MCP operation identifier is required.", nameof(operationId));
        }

        if (!Enum.IsDefined(outcome))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome));
        }

        McpValidation.Identifier(serverId, nameof(serverId), 64);
        McpValidation.Identifier(toolId, nameof(toolId), 128);
        McpValidation.Identifier(errorCode, nameof(errorCode), 128);
        OperationId = operationId;
        ServerId = serverId;
        ToolId = toolId;
        Outcome = outcome;
        ErrorCode = errorCode;
    }
}

public interface IMcpTool
{
    McpCapability Capability { get; }

    ValueTask<JsonElement> InvokeAsync(
        McpExecutionContext context,
        JsonElement arguments,
        CancellationToken cancellationToken = default);
}

public interface IMcpServer
{
    McpServerDescriptor Descriptor { get; }

    IReadOnlyList<IMcpTool> DiscoverTools();
}

public interface IMcpRegistry
{
    ValueTask<IReadOnlyList<McpServerDescriptor>> DiscoverServersAsync(
        CancellationToken cancellationToken = default);

    ValueTask<IReadOnlyList<McpCapability>> DiscoverToolsAsync(
        string? serverId = null,
        CancellationToken cancellationToken = default);

    ValueTask<JsonElement> InvokeToolAsync(
        string serverId,
        string toolId,
        JsonElement arguments,
        Guid? operationId = null,
        Guid? invokingNodeId = null,
        CancellationToken cancellationToken = default);
}

internal static class McpValidation
{
    public static void Identifier(string value, string parameterName, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > maximumLength ||
            value.Any(character =>
                !char.IsAsciiLetterOrDigit(character) &&
                character is not '.' and not '_' and not '-'))
        {
            throw new ArgumentException("MCP identifiers must be bounded and use letters, digits, '.', '_' or '-'.", parameterName);
        }
    }

    public static string DisplayText(string value, string parameterName, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > maximumLength ||
            value.Any(char.IsControl))
        {
            throw new ArgumentException("MCP descriptions must be bounded and contain no control characters.", parameterName);
        }

        return value;
    }
}
