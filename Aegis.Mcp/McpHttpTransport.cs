using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace Aegis.Mcp;

/// <summary>
/// Streamable HTTP transport for explicitly registered MCP servers. Requests are only ever sent to the
/// registered endpoint through the hardened handler from <see cref="McpEndpointPolicy"/>. Credentials are
/// resolved per request from an external reference and are never placed in the URL. Responses are read
/// with a hard size limit; redirects are rejected, and failures use fixed codes that contain no payload,
/// response text or credential material.
/// </summary>
public sealed class McpHttpTransport : IMcpTransport, IDisposable
{
    public const int MaximumServerSentEvents = 1_024;
    private const int MaximumSessionIdLength = 512;

    private static readonly MediaTypeWithQualityHeaderValue JsonMediaType = new("application/json");
    private static readonly MediaTypeWithQualityHeaderValue EventStreamMediaType = new("text/event-stream");

    private readonly Dictionary<string, Server> _servers;
    private readonly Func<string, string?> _resolveCredential;

    public McpHttpTransport(
        IEnumerable<McpRemoteServerRegistration> registrations,
        IMcpCredentialResolver credentialResolver,
        Func<McpRemoteServerRegistration, HttpMessageHandler>? handlerFactory = null)
        : this(
            registrations,
            (credentialResolver ?? throw new ArgumentNullException(nameof(credentialResolver))).Resolve,
            handlerFactory)
    {
    }

    public McpHttpTransport(
        IEnumerable<McpRemoteServerRegistration> registrations,
        Func<string, string?> resolveCredential,
        Func<McpRemoteServerRegistration, HttpMessageHandler>? handlerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        _resolveCredential = resolveCredential ?? throw new ArgumentNullException(nameof(resolveCredential));
        handlerFactory ??= registration => McpEndpointPolicy.CreateHandler(registration);
        _servers = new Dictionary<string, Server>(StringComparer.Ordinal);
        foreach (var registration in registrations)
        {
            ArgumentNullException.ThrowIfNull(registration);
            if (_servers.ContainsKey(registration.ServerId))
            {
                throw new ArgumentException("Remote MCP server identifiers must be unique.", nameof(registrations));
            }

            var client = new HttpClient(handlerFactory(registration), disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan,
                MaxResponseContentBufferSize = registration.MaximumResponseBytes
            };
            _servers.Add(registration.ServerId, new Server(registration, client));
        }
    }

    public async ValueTask<McpTransportResponse> SendAsync(
        McpTransportRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_servers.TryGetValue(request.ServerId, out var server))
        {
            throw new McpTransportException(McpTransportFailure.NotSent, "ServerNotRegistered");
        }

        using var message = CreateRequest(server.Registration, request);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(server.Registration.Timeout);
        HttpResponseMessage response;
        try
        {
            response = await server.Client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            throw new McpTransportException(McpTransportFailure.Unavailable, "Timeout", exception);
        }
        catch (HttpRequestException exception)
        {
            throw MapRequestFailure(exception);
        }

        using (response)
        {
            try
            {
                return await ReadResponseAsync(server.Registration, request, response, timeout.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException exception)
            {
                throw new McpTransportException(McpTransportFailure.Unavailable, "Timeout", exception);
            }
            catch (HttpRequestException exception)
            {
                throw new McpTransportException(McpTransportFailure.Unavailable, "ResponseInterrupted", exception);
            }
            catch (IOException exception)
            {
                throw new McpTransportException(McpTransportFailure.Unavailable, "ResponseInterrupted", exception);
            }
        }
    }

    public void Dispose()
    {
        foreach (var server in _servers.Values)
        {
            server.Client.Dispose();
        }
    }

    private HttpRequestMessage CreateRequest(McpRemoteServerRegistration registration, McpTransportRequest request)
    {
        HttpRequestMessage message;
        switch (request.Operation)
        {
            case McpTransportOperation.Send:
                message = new HttpRequestMessage(HttpMethod.Post, registration.Endpoint)
                {
                    Content = new ReadOnlyMemoryContent(request.Body)
                };
                message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                message.Headers.Accept.Add(JsonMediaType);
                message.Headers.Accept.Add(EventStreamMediaType);
                break;
            case McpTransportOperation.CloseSession when request.SessionId is not null:
                message = new HttpRequestMessage(HttpMethod.Delete, registration.Endpoint);
                break;
            default:
                throw new McpTransportException(McpTransportFailure.NotSent, "OperationNotSupported");
        }

        try
        {
            foreach (var (name, value) in request.Metadata)
            {
                if (!IsPermittedMetadataHeader(name) || !IsHeaderValue(value))
                {
                    throw new McpTransportException(McpTransportFailure.NotSent, "MetadataRejected");
                }

                message.Headers.TryAddWithoutValidation(name, value);
            }

            if (request.SessionId is not null)
            {
                if (!IsSessionId(request.SessionId))
                {
                    throw new McpTransportException(McpTransportFailure.NotSent, "SessionIdRejected");
                }

                message.Headers.TryAddWithoutValidation("Mcp-Session-Id", request.SessionId);
            }

            AddCredential(registration, message);
            return message;
        }
        catch
        {
            message.Dispose();
            throw;
        }
    }

    private void AddCredential(McpRemoteServerRegistration registration, HttpRequestMessage message)
    {
        if (registration.AuthMode == McpRemoteAuthMode.None)
        {
            return;
        }

        string? credential;
        try
        {
            credential = _resolveCredential(registration.CredentialReference!);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new McpTransportException(McpTransportFailure.NotSent, "CredentialUnresolved", exception);
        }

        if (string.IsNullOrEmpty(credential))
        {
            throw new McpTransportException(McpTransportFailure.NotSent, "CredentialUnresolved");
        }

        if (!IsHeaderValue(credential) || credential.Length > 8_192)
        {
            throw new McpTransportException(McpTransportFailure.NotSent, "CredentialRejected");
        }

        if (registration.AuthMode == McpRemoteAuthMode.Bearer)
        {
            message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + credential);
        }
        else
        {
            message.Headers.TryAddWithoutValidation(registration.CredentialHeaderName!, credential);
        }
    }

    private static async Task<McpTransportResponse> ReadResponseAsync(
        McpRemoteServerRegistration registration,
        McpTransportRequest request,
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        if (status is >= 300 and < 400)
        {
            throw new McpTransportException(McpTransportFailure.Rejected, "RedirectRejected");
        }

        if (status is >= 400 and < 500)
        {
            throw new McpTransportException(McpTransportFailure.Rejected, $"Http{status}");
        }

        if (status >= 500 || status < 200)
        {
            throw new McpTransportException(McpTransportFailure.Unavailable, $"Http{status}");
        }

        string? sessionId = null;
        if (response.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues))
        {
            var values = sessionValues.ToArray();
            if (values.Length != 1 || !IsSessionId(values[0]))
            {
                throw new McpTransportException(McpTransportFailure.InvalidResponse, "SessionIdInvalid");
            }

            sessionId = values[0];
        }

        if (request.Operation == McpTransportOperation.CloseSession ||
            response.StatusCode == HttpStatusCode.Accepted)
        {
            return new McpTransportResponse([], sessionId);
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (response.Content.Headers.ContentLength > registration.MaximumResponseBytes)
        {
            throw new McpTransportException(McpTransportFailure.InvalidResponse, "ResponseTooLarge");
        }

        if (response.Content.Headers.ContentEncoding.Count > 0)
        {
            throw new McpTransportException(McpTransportFailure.InvalidResponse, "ContentEncodingRejected");
        }

        var body = await ReadBoundedAsync(response.Content, registration.MaximumResponseBytes, cancellationToken);
        if (StringComparer.OrdinalIgnoreCase.Equals(mediaType, "application/json"))
        {
            return new McpTransportResponse([body], sessionId);
        }

        if (StringComparer.OrdinalIgnoreCase.Equals(mediaType, "text/event-stream"))
        {
            return new McpTransportResponse(ParseServerSentEvents(body), sessionId);
        }

        throw new McpTransportException(McpTransportFailure.InvalidResponse, "ContentTypeRejected");
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int maximumBytes, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[16_384];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            if (buffer.Length + read > maximumBytes)
            {
                throw new McpTransportException(McpTransportFailure.InvalidResponse, "ResponseTooLarge");
            }

            buffer.Write(chunk, 0, read);
        }
    }

    /// <summary>
    /// Parses a complete <c>text/event-stream</c> body. Only <c>data</c> fields contribute to an event;
    /// comments, <c>event</c>, <c>id</c> and <c>retry</c> are ignored; events with no data are dropped; a
    /// trailing event without its terminating blank line is discarded, as the HTML specification requires.
    /// </summary>
    internal static IReadOnlyList<ReadOnlyMemory<byte>> ParseServerSentEvents(ReadOnlySpan<byte> body)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(body);
        }
        catch (DecoderFallbackException exception)
        {
            throw new McpTransportException(McpTransportFailure.InvalidResponse, "EventStreamInvalid", exception);
        }

        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }

        var events = new List<ReadOnlyMemory<byte>>();
        var data = new StringBuilder();
        var hasData = false;
        var position = 0;
        while (position < text.Length)
        {
            var end = text.IndexOfAny(['\r', '\n'], position);
            if (end < 0)
            {
                break;
            }

            var line = text.AsSpan(position, end - position);
            position = end + (text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n' ? 2 : 1);
            if (line.IsEmpty)
            {
                if (hasData)
                {
                    if (events.Count >= MaximumServerSentEvents)
                    {
                        throw new McpTransportException(McpTransportFailure.InvalidResponse, "EventStreamTooLong");
                    }

                    events.Add(Encoding.UTF8.GetBytes(data.ToString()));
                }

                data.Clear();
                hasData = false;
                continue;
            }

            if (line[0] == ':')
            {
                continue;
            }

            var colon = line.IndexOf(':');
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? ReadOnlySpan<char>.Empty : line[(colon + 1)..];
            if (!value.IsEmpty && value[0] == ' ')
            {
                value = value[1..];
            }

            if (field.SequenceEqual("data"))
            {
                if (hasData)
                {
                    data.Append('\n');
                }

                data.Append(value);
                hasData = true;
            }
        }

        return events;
    }

    private static McpTransportException MapRequestFailure(HttpRequestException exception)
    {
        for (Exception? inner = exception; inner is not null; inner = inner.InnerException)
        {
            if (inner is McpEndpointRejectedException rejected)
            {
                return new McpTransportException(McpTransportFailure.NotSent, rejected.Code, exception);
            }
        }

        return exception.HttpRequestError switch
        {
            HttpRequestError.NameResolutionError => new(McpTransportFailure.NotSent, "NameResolutionFailed", exception),
            HttpRequestError.ConnectionError => new(McpTransportFailure.NotSent, "ConnectionFailed", exception),
            HttpRequestError.SecureConnectionError => new(McpTransportFailure.NotSent, "TlsFailed", exception),
            _ => new(McpTransportFailure.Unavailable, "RequestFailed", exception)
        };
    }

    private static bool IsPermittedMetadataHeader(string name) =>
        name is "MCP-Protocol-Version" or "Mcp-Method" or "Mcp-Name" ||
        (name.StartsWith("Mcp-Param-", StringComparison.Ordinal) && name.Length is > 10 and <= 74 &&
         name.AsSpan(10).ContainsAnyExcept(McpInputSchema.HeaderTokenCharacters) is false);

    private static bool IsHeaderValue(string value) =>
        value.Length <= 8_192 && value.All(character => character is >= ' ' and <= '~');

    private static bool IsSessionId(string value) =>
        value.Length is > 0 and <= MaximumSessionIdLength && value.All(character => character is >= '!' and <= '~');

    private sealed record Server(McpRemoteServerRegistration Registration, HttpClient Client);
}
