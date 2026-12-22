using System.Security.Cryptography;
using System.Text.Json;
using Aegis.Governance;
using Aegis.Mcp;
using Microsoft.Extensions.AI;

namespace Aegis.Providers;

/// <summary>
/// Operator approval to expose one registered MCP tool to an Agent Framework agent as a function.
/// The function name, description and input schema are pinned by the operator; nothing is taken from
/// the MCP server or the model. The mapping names a registered server and tool, never an endpoint or
/// credential, and every call is dispatched only through <see cref="IMcpRegistry"/>.
/// </summary>
public sealed record AgentFrameworkMcpToolMapping
{
    public const int MaximumFunctionNameLength = 64;
    public const int MaximumDescriptionLength = 1_024;

    public AgentFrameworkMcpToolMapping(
        string functionName,
        string serverId,
        string toolId,
        string description,
        string inputSchemaJson)
    {
        if (string.IsNullOrEmpty(functionName) || functionName.Length > MaximumFunctionNameLength ||
            functionName.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '_' and not '-'))
        {
            throw new ArgumentException(
                $"MCP function names must be 1-{MaximumFunctionNameLength} ASCII letters, digits, '_' or '-'.",
                nameof(functionName));
        }

        Identifier(serverId, nameof(serverId), 64);
        Identifier(toolId, nameof(toolId), 128);
        if (string.IsNullOrWhiteSpace(description) || description.Length > MaximumDescriptionLength ||
            description.Any(char.IsControl))
        {
            throw new ArgumentException("MCP function descriptions must be bounded and contain no control characters.", nameof(description));
        }

        FunctionName = functionName;
        ServerId = serverId;
        ToolId = toolId;
        Description = description;
        InputSchema = McpInputSchema.Parse(inputSchemaJson);
    }

    public string FunctionName { get; }
    public string ServerId { get; }
    public string ToolId { get; }
    public string Description { get; }
    public McpInputSchema InputSchema { get; }

    private static void Identifier(string value, string parameterName, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximumLength ||
            value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '_' and not '-'))
        {
            throw new ArgumentException("MCP identifiers must be bounded and use letters, digits, '.', '_' or '-'.", parameterName);
        }
    }
}

/// <summary>
/// An Agent Framework function backed by an approved MCP mapping. Each call re-reads the trusted
/// ambient execution scope and agent identity, refuses missing or mismatched scope, validates the
/// arguments against the operator-pinned schema and then calls <see cref="IMcpRegistry"/>, which applies
/// agent, server and tool authorisation, audit and graph provenance. Results are returned in a bounded
/// envelope marked untrusted; failures are fixed codes, and uncertain calls are never replayed.
/// </summary>
internal sealed class AgentFrameworkMcpFunction : AIFunction
{
    public const int MaximumArgumentBytes = 65_536;
    public const int MaximumResultBytes = 32_768;
    public const int MaximumCallsPerInvocation = 32;

    private readonly AgentFrameworkMcpToolMapping _mapping;
    private readonly string _agentId;
    private readonly IMcpRegistry _registry;
    private readonly ICurrentExecutionScopeAccessor _scopeAccessor;
    private readonly JsonElement _schema;

    public AgentFrameworkMcpFunction(
        AgentFrameworkMcpToolMapping mapping,
        string agentId,
        IMcpRegistry registry,
        ICurrentExecutionScopeAccessor scopeAccessor)
    {
        _mapping = mapping;
        _agentId = agentId;
        _registry = registry;
        _scopeAccessor = scopeAccessor;
        using var schema = JsonDocument.Parse(mapping.InputSchema.Json);
        _schema = schema.RootElement.Clone();
    }

    public override string Name => _mapping.FunctionName;

    public override string Description => _mapping.Description;

    public override JsonElement JsonSchema => _schema;

    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var ambientScope = AgentFrameworkExecutionScope.Current;
        var ambientAgent = AgentFrameworkExecutionScope.CurrentAgentIdentity;
        var runState = AgentFrameworkExecutionScope.CurrentMcpRunState;
        if (ambientScope is null || ambientAgent is null || runState is null)
        {
            return Refusal("rejected", "ScopeUnavailable");
        }

        var currentScope = await _scopeAccessor.GetCurrentScopeAsync(cancellationToken);
        if (currentScope is null ||
            !currentScope.IsAuthenticated ||
            !ambientScope.IsAuthenticated ||
            currentScope.Id != ambientScope.Id ||
            currentScope.TenantId != ambientScope.TenantId ||
            currentScope.ExecutionId != ambientScope.ExecutionId ||
            !StringComparer.Ordinal.Equals(currentScope.SubjectId, ambientScope.SubjectId) ||
            ambientAgent.TenantId != ambientScope.TenantId ||
            !StringComparer.Ordinal.Equals(ambientAgent.SubjectId, ambientScope.SubjectId) ||
            !StringComparer.Ordinal.Equals(ambientAgent.AgentId, _agentId))
        {
            return Refusal("rejected", "ScopeMismatch");
        }

        byte[] serialised;
        JsonElement argumentElement;
        try
        {
            serialised = JsonSerializer.SerializeToUtf8Bytes(
                new Dictionary<string, object?>(arguments, StringComparer.Ordinal),
                AIJsonUtilities.DefaultOptions);
            if (serialised.Length > MaximumArgumentBytes)
            {
                return Refusal("rejected", "ArgumentsTooLarge");
            }

            using var document = JsonDocument.Parse(serialised, new JsonDocumentOptions { MaxDepth = 64 });
            argumentElement = document.RootElement.Clone();
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or ArgumentException)
        {
            return Refusal("rejected", "ArgumentsRejected");
        }

        if (!_mapping.InputSchema.TryValidate(argumentElement, out var reason))
        {
            return Refusal("rejected", "ArgumentsRejected" + (reason is null ? string.Empty : "." + reason));
        }

        var callKey = _mapping.FunctionName + ":" + Convert.ToHexString(SHA256.HashData(serialised));
        switch (runState.TryBegin(callKey))
        {
            case McpRunAdmission.LimitReached:
                return Refusal("rejected", "CallLimitReached");
            case McpRunAdmission.PreviousOutcomeUncertain:
                return Refusal("rejected", "PreviousOutcomeUncertain");
        }

        JsonElement result;
        try
        {
            result = await _registry.InvokeToolAsync(
                _mapping.ServerId,
                _mapping.ToolId,
                argumentElement,
                Guid.NewGuid(),
                cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            runState.MarkUncertain(callKey);
            throw;
        }
        catch (AuthorisationDeniedException)
        {
            return Refusal("denied", "AuthorisationDenied");
        }
        catch (McpToolInvocationException failure)
        {
            if (failure.Outcome == McpToolOutcome.Failed)
            {
                return Refusal("failed", failure.ErrorCode);
            }

            runState.MarkUncertain(callKey);
            return Refusal("uncertain", failure.ErrorCode);
        }
        catch (KeyNotFoundException)
        {
            return Refusal("failed", "ToolNotRegistered");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The registry may have dispatched before failing, so the outcome is treated as unknown.
            runState.MarkUncertain(callKey);
            return Refusal("uncertain", "InvocationFailed");
        }

        return Completed(result);
    }

    private JsonElement Completed(JsonElement result)
    {
        var serialisedResult = JsonSerializer.SerializeToUtf8Bytes(result);
        return Envelope(writer =>
        {
            writer.WriteString("status", "completed");
            if (serialisedResult.Length > MaximumResultBytes)
            {
                writer.WriteString("resultOmitted", "TooLarge");
                writer.WriteNumber("resultBytes", serialisedResult.Length);
            }
            else
            {
                writer.WritePropertyName("result");
                result.WriteTo(writer);
            }
        });
    }

    private JsonElement Refusal(string status, string code) =>
        Envelope(writer =>
        {
            writer.WriteString("status", status);
            writer.WriteString("code", code);
            writer.WriteBoolean("retry", false);
        });

    private JsonElement Envelope(Action<Utf8JsonWriter> writeBody)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("trust", "untrusted");
            writer.WriteString("source", "mcp");
            writer.WriteString("function", _mapping.FunctionName);
            writer.WriteString("serverId", _mapping.ServerId);
            writer.WriteString("toolId", _mapping.ToolId);
            writeBody(writer);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }
}

internal enum McpRunAdmission
{
    Admitted,
    LimitReached,
    PreviousOutcomeUncertain
}

/// <summary>Per agent invocation MCP call accounting; it is never shared between invocations.</summary>
internal sealed class McpRunState
{
    private readonly object _gate = new();
    private readonly HashSet<string> _uncertain = new(StringComparer.Ordinal);
    private int _calls;

    public McpRunAdmission TryBegin(string callKey)
    {
        lock (_gate)
        {
            if (_uncertain.Contains(callKey))
            {
                return McpRunAdmission.PreviousOutcomeUncertain;
            }

            if (_calls >= AgentFrameworkMcpFunction.MaximumCallsPerInvocation)
            {
                return McpRunAdmission.LimitReached;
            }

            _calls++;
            return McpRunAdmission.Admitted;
        }
    }

    public void MarkUncertain(string callKey)
    {
        lock (_gate)
        {
            _uncertain.Add(callKey);
        }
    }
}
