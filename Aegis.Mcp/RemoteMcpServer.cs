using System.Text.Json;

namespace Aegis.Mcp;

/// <summary>
/// An explicitly registered remote MCP server. Tools are declared by the operator with pinned input
/// schemas; the remote server is never asked to enumerate tools, so a compromised or changed server
/// cannot add tools, rename them or relax their schemas. Invocations run only through
/// <see cref="McpRegistry"/>, which applies agent, server and per-tool authorisation, audit and provenance.
/// </summary>
public sealed class RemoteMcpServer : IMcpServer
{
    private readonly IReadOnlyList<IMcpTool> _tools;

    public RemoteMcpServer(McpRemoteServerRegistration registration, IMcpTransport transport)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(transport);
        Registration = registration;
        _tools = registration.Tools.Values
            .OrderBy(binding => binding.Capability.ToolId, StringComparer.Ordinal)
            .Select(binding => (IMcpTool)new RemoteMcpTool(registration, binding, transport))
            .ToArray();
    }

    public McpRemoteServerRegistration Registration { get; }

    public McpServerDescriptor Descriptor => Registration.Descriptor;

    public IReadOnlyList<IMcpTool> DiscoverTools() => _tools;
}

internal sealed class RemoteMcpTool(
    McpRemoteServerRegistration registration,
    McpRemoteToolBinding binding,
    IMcpTransport transport) : IMcpTool
{
    public const int MaximumProjectedContentItems = 256;
    private const long InitialiseRequestId = 1;
    private const long CallRequestId = 2;
    private const string ClientName = "Aegis";

    private static readonly string ClientVersion =
        typeof(RemoteMcpTool).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    private static readonly JsonDocumentOptions ResponseOptions = new() { MaxDepth = 64, AllowDuplicateProperties = false };

    public McpCapability Capability => binding.Capability;

    public async ValueTask<JsonElement> InvokeAsync(
        McpExecutionContext context,
        JsonElement arguments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!StringComparer.Ordinal.Equals(context.ServerId, registration.ServerId) ||
            !StringComparer.Ordinal.Equals(context.ToolId, binding.Capability.ToolId))
        {
            throw Failure(context, McpToolOutcome.Failed, "ContextMismatch", "The MCP execution context is bound to a different tool.");
        }

        string? reason = null;
        if (arguments.ValueKind != JsonValueKind.Object || !binding.InputSchema.TryValidate(arguments, out reason))
        {
            throw Failure(
                context,
                McpToolOutcome.Failed,
                "ArgumentsRejected" + (reason is null ? string.Empty : "." + reason),
                "The MCP tool arguments do not satisfy the registered input schema; nothing was sent.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return McpProtocolVersions.RequiresInitialisation(registration.ProtocolVersion)
            ? await InvokeWithSessionAsync(context, arguments, cancellationToken)
            : await InvokeStatelessAsync(context, arguments, cancellationToken);
    }

    private async ValueTask<JsonElement> InvokeStatelessAsync(
        McpExecutionContext context,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["MCP-Protocol-Version"] = registration.ProtocolVersion,
            ["Mcp-Method"] = "tools/call",
            ["Mcp-Name"] = binding.Capability.ToolId
        };
        foreach (var header in binding.InputSchema.HeaderParameters)
        {
            if (ReadHeaderValue(arguments, header.PropertyPath) is { } value)
            {
                metadata["Mcp-Param-" + header.HeaderName] = McpHeaderValue.Encode(value);
            }
        }

        var response = await SendCallAsync(context, CreateCallBody(arguments, includeMeta: true), metadata, null, cancellationToken);
        return ProjectResult(context, response);
    }

    private async ValueTask<JsonElement> InvokeWithSessionAsync(
        McpExecutionContext context,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        // Each call uses a fresh session so that no tenant, execution or agent ever shares server-side state.
        McpTransportResponse initialised;
        try
        {
            initialised = await transport.SendAsync(
                new McpTransportRequest(
                    registration.ServerId,
                    McpTransportOperation.Send,
                    CreateInitialiseBody(),
                    new Dictionary<string, string>(StringComparer.Ordinal)),
                cancellationToken);
        }
        catch (McpTransportException exception)
        {
            throw Failure(context, McpToolOutcome.Failed, exception.Code, "The MCP session could not be initialised; the tool was not called.", exception);
        }

        var sessionId = initialised.SessionId;
        try
        {
            using (var initialiseResult = ReadFinalResponse(context, initialised, InitialiseRequestId, McpToolOutcome.Failed))
            {
                var result = initialiseResult.RootElement.GetProperty("result");
                if (!result.TryGetProperty("protocolVersion", out var version) ||
                    version.ValueKind != JsonValueKind.String ||
                    !StringComparer.Ordinal.Equals(version.GetString(), registration.ProtocolVersion))
                {
                    throw Failure(
                        context,
                        McpToolOutcome.Failed,
                        "ProtocolVersionUnsupported",
                        "The MCP server negotiated a protocol version other than the registered one; the tool was not called.");
                }
            }

            var sessionMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["MCP-Protocol-Version"] = registration.ProtocolVersion
            };
            try
            {
                await transport.SendAsync(
                    new McpTransportRequest(
                        registration.ServerId,
                        McpTransportOperation.Send,
                        """{"jsonrpc":"2.0","method":"notifications/initialized"}"""u8.ToArray(),
                        sessionMetadata,
                        sessionId),
                    cancellationToken);
            }
            catch (McpTransportException exception)
            {
                throw Failure(context, McpToolOutcome.Failed, exception.Code, "The MCP session could not be initialised; the tool was not called.", exception);
            }

            var response = await SendCallAsync(context, CreateCallBody(arguments, includeMeta: false), sessionMetadata, sessionId, cancellationToken);
            return ProjectResult(context, response);
        }
        finally
        {
            if (sessionId is not null)
            {
                await CloseSessionAsync(sessionId);
            }
        }
    }

    private async ValueTask CloseSessionAsync(string sessionId)
    {
        try
        {
            await transport.SendAsync(
                new McpTransportRequest(
                    registration.ServerId,
                    McpTransportOperation.CloseSession,
                    ReadOnlyMemory<byte>.Empty,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["MCP-Protocol-Version"] = registration.ProtocolVersion
                    },
                    sessionId),
                CancellationToken.None);
        }
        catch (McpTransportException)
        {
            // Session termination is best effort; servers expire abandoned sessions.
        }
    }

    private async ValueTask<JsonDocument> SendCallAsync(
        McpExecutionContext context,
        byte[] body,
        IReadOnlyDictionary<string, string> metadata,
        string? sessionId,
        CancellationToken cancellationToken)
    {
        McpTransportResponse response;
        try
        {
            response = await transport.SendAsync(
                new McpTransportRequest(registration.ServerId, McpTransportOperation.Send, body, metadata, sessionId),
                cancellationToken);
        }
        catch (McpTransportException exception)
        {
            var outcome = exception.Failure is McpTransportFailure.NotSent or McpTransportFailure.Rejected
                ? McpToolOutcome.Failed
                : McpToolOutcome.Uncertain;
            throw Failure(
                context,
                outcome,
                exception.Code,
                outcome == McpToolOutcome.Failed
                    ? "The MCP request was not accepted by the server."
                    : "The MCP tool may have run, but no usable response arrived; do not retry automatically.",
                exception);
        }

        return ReadFinalResponse(context, response, CallRequestId, McpToolOutcome.Uncertain);
    }

    /// <summary>
    /// Selects the single JSON-RPC response for <paramref name="requestId"/>. Notifications are ignored;
    /// server-initiated requests, batches, mismatched identifiers and malformed envelopes are rejected.
    /// A JSON-RPC error is a definite failure; any other invalid response leaves the outcome as
    /// <paramref name="invalidOutcome"/>.
    /// </summary>
    private JsonDocument ReadFinalResponse(
        McpExecutionContext context,
        McpTransportResponse response,
        long requestId,
        McpToolOutcome invalidOutcome)
    {
        JsonDocument? final = null;
        try
        {
            foreach (var message in response.Messages)
            {
                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(message, ResponseOptions);
                }
                catch (JsonException exception)
                {
                    throw Failure(context, invalidOutcome, "ResponseRejected", InvalidResponseMessage, exception);
                }

                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("jsonrpc", out var version) ||
                    version.ValueKind != JsonValueKind.String ||
                    version.GetString() != "2.0")
                {
                    document.Dispose();
                    throw Failure(context, invalidOutcome, "ResponseRejected", InvalidResponseMessage);
                }

                var hasId = root.TryGetProperty("id", out var id);
                if (root.TryGetProperty("method", out _))
                {
                    document.Dispose();
                    if (hasId)
                    {
                        throw Failure(context, invalidOutcome, "ServerRequestRejected", InvalidResponseMessage);
                    }

                    continue;
                }

                var hasResult = root.TryGetProperty("result", out var result);
                var hasError = root.TryGetProperty("error", out var error);
                if (!hasId || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var responseId) ||
                    responseId != requestId || hasResult == hasError || final is not null)
                {
                    document.Dispose();
                    throw Failure(context, invalidOutcome, "ResponseRejected", InvalidResponseMessage);
                }

                if (hasError)
                {
                    var code = error.ValueKind == JsonValueKind.Object &&
                               error.TryGetProperty("code", out var errorCode) &&
                               errorCode.ValueKind == JsonValueKind.Number &&
                               errorCode.TryGetInt32(out var number)
                        ? "RemoteError" + number.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        : null;
                    document.Dispose();
                    throw code is null
                        ? Failure(context, invalidOutcome, "ResponseRejected", InvalidResponseMessage)
                        : Failure(context, McpToolOutcome.Failed, code, "The MCP server returned a protocol error.");
                }

                if (result.ValueKind != JsonValueKind.Object)
                {
                    document.Dispose();
                    throw Failure(context, invalidOutcome, "ResponseRejected", InvalidResponseMessage);
                }

                final = document;
            }

            return final ?? throw Failure(context, invalidOutcome, "ResponseMissing", InvalidResponseMessage);
        }
        catch
        {
            final?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Projects a <c>CallToolResult</c> into a bounded envelope marked untrusted. Only text content and
    /// object structured content are kept; images, audio, resources, links, annotations and <c>_meta</c>
    /// are dropped and counted, so remote output cannot smuggle instructions through side channels.
    /// </summary>
    private JsonElement ProjectResult(McpExecutionContext context, JsonDocument response)
    {
        using (response)
        {
            var result = response.RootElement.GetProperty("result");
            if (result.TryGetProperty("resultType", out var resultType) &&
                !(resultType.ValueKind == JsonValueKind.String && resultType.GetString() == "complete"))
            {
                throw Failure(
                    context,
                    McpToolOutcome.Uncertain,
                    "InputRequiredUnsupported",
                    "The MCP server requested further input, which Aegis does not supply; do not retry automatically.");
            }

            if (!result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            {
                throw Failure(context, McpToolOutcome.Uncertain, "ResponseRejected", InvalidResponseMessage);
            }

            var isError = false;
            if (result.TryGetProperty("isError", out var isErrorElement))
            {
                isError = isErrorElement.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => throw Failure(context, McpToolOutcome.Uncertain, "ResponseRejected", InvalidResponseMessage)
                };
            }

            var hasStructured = result.TryGetProperty("structuredContent", out var structured);
            if (hasStructured && structured.ValueKind != JsonValueKind.Object)
            {
                throw Failure(context, McpToolOutcome.Uncertain, "ResponseRejected", InvalidResponseMessage);
            }

            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("trust", "untrusted");
                writer.WriteString("serverId", context.ServerId);
                writer.WriteString("toolId", context.ToolId);
                writer.WriteBoolean("isError", isError);
                writer.WriteStartArray("content");
                var included = 0;
                var omitted = 0;
                foreach (var item in content.EnumerateArray())
                {
                    if (included < MaximumProjectedContentItems &&
                        item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                        type.GetString() == "text" &&
                        item.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("type", "text");
                        writer.WriteString("text", text.GetString());
                        writer.WriteEndObject();
                        included++;
                    }
                    else
                    {
                        omitted++;
                    }
                }

                writer.WriteEndArray();
                if (hasStructured)
                {
                    writer.WritePropertyName("structuredContent");
                    structured.WriteTo(writer);
                }

                writer.WriteNumber("omittedContentCount", omitted);
                writer.WriteEndObject();
            }

            using var projected = JsonDocument.Parse(buffer.ToArray());
            return projected.RootElement.Clone();
        }
    }

    private byte[] CreateCallBody(JsonElement arguments, bool includeMeta)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteNumber("id", CallRequestId);
            writer.WriteString("method", "tools/call");
            writer.WriteStartObject("params");
            writer.WriteString("name", binding.Capability.ToolId);
            writer.WritePropertyName("arguments");
            arguments.WriteTo(writer);
            if (includeMeta)
            {
                writer.WriteStartObject("_meta");
                writer.WriteString("io.modelcontextprotocol/protocolVersion", registration.ProtocolVersion);
                writer.WriteStartObject("io.modelcontextprotocol/clientCapabilities");
                writer.WriteEndObject();
                WriteClientInfo(writer, "io.modelcontextprotocol/clientInfo");
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private byte[] CreateInitialiseBody()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteNumber("id", InitialiseRequestId);
            writer.WriteString("method", "initialize");
            writer.WriteStartObject("params");
            writer.WriteString("protocolVersion", registration.ProtocolVersion);
            writer.WriteStartObject("capabilities");
            writer.WriteEndObject();
            WriteClientInfo(writer, "clientInfo");
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private static void WriteClientInfo(Utf8JsonWriter writer, string propertyName)
    {
        writer.WriteStartObject(propertyName);
        writer.WriteString("name", ClientName);
        writer.WriteString("version", ClientVersion);
        writer.WriteEndObject();
    }

    private static string? ReadHeaderValue(JsonElement arguments, IReadOnlyList<string> path)
    {
        var current = arguments;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
            {
                return null;
            }
        }

        return current.ValueKind switch
        {
            JsonValueKind.String => current.GetString(),
            JsonValueKind.Number => current.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null
        };
    }

    private const string InvalidResponseMessage =
        "The MCP server response was not a valid tool result; the tool may have run, so do not retry automatically.";

    private static McpToolInvocationException Failure(
        McpExecutionContext context,
        McpToolOutcome outcome,
        string code,
        string message,
        Exception? innerException = null) =>
        new(context.OperationId, context.ServerId, context.ToolId, outcome, code, message, innerException);
}
