using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Aegis.Mcp;

namespace Aegis.UnitTests;

public sealed class McpHttpTransportTests
{
    private const string ServerId = "remote-one";
    private const string Endpoint = "https://mcp.example.test/mcp";
    private const string Schema = """{"type":"object"}""";

    [Theory]
    [InlineData("8.8.8.8", McpAddressClass.Public)]
    [InlineData("172.32.0.1", McpAddressClass.Public)]
    [InlineData("2606:4700:4700::1111", McpAddressClass.Public)]
    [InlineData("::ffff:8.8.8.8", McpAddressClass.Public)]
    [InlineData("10.1.2.3", McpAddressClass.Private)]
    [InlineData("172.16.0.1", McpAddressClass.Private)]
    [InlineData("192.168.1.1", McpAddressClass.Private)]
    [InlineData("100.64.0.1", McpAddressClass.Private)]
    [InlineData("fc00::1", McpAddressClass.Private)]
    [InlineData("0.0.0.0", McpAddressClass.Denied)]
    [InlineData("127.0.0.1", McpAddressClass.Denied)]
    [InlineData("169.254.169.254", McpAddressClass.Denied)]
    [InlineData("100.100.100.200", McpAddressClass.Denied)]
    [InlineData("192.0.0.192", McpAddressClass.Denied)]
    [InlineData("192.0.2.10", McpAddressClass.Denied)]
    [InlineData("198.18.0.1", McpAddressClass.Denied)]
    [InlineData("224.0.0.1", McpAddressClass.Denied)]
    [InlineData("255.255.255.255", McpAddressClass.Denied)]
    [InlineData("::", McpAddressClass.Denied)]
    [InlineData("::1", McpAddressClass.Denied)]
    [InlineData("::127.0.0.1", McpAddressClass.Denied)]
    [InlineData("::ffff:127.0.0.1", McpAddressClass.Denied)]
    [InlineData("::ffff:169.254.169.254", McpAddressClass.Denied)]
    [InlineData("fe80::1", McpAddressClass.Denied)]
    [InlineData("fd00:ec2::254", McpAddressClass.Denied)]
    [InlineData("ff02::1", McpAddressClass.Denied)]
    [InlineData("2001:db8::1", McpAddressClass.Denied)]
    [InlineData("2001:0:4136:e378::1", McpAddressClass.Denied)]
    [InlineData("2002:7f00:1::", McpAddressClass.Denied)]
    [InlineData("64:ff9b::7f00:1", McpAddressClass.Denied)]
    public void AddressClassificationDeniesInternalAndSpecialPurposeRanges(string address, McpAddressClass expected)
    {
        Assert.Equal(expected, McpEndpointPolicy.Classify(IPAddress.Parse(address)));
    }

    [Fact]
    public async Task EveryResolvedAddressMustBePermitted()
    {
        McpEndpointPolicy.HostResolver mixed = (_, _) =>
            ValueTask.FromResult(new[] { IPAddress.Parse("8.8.8.8"), IPAddress.Parse("10.0.0.1") });

        var denied = await Assert.ThrowsAsync<McpEndpointRejectedException>(() =>
            McpEndpointPolicy.ResolvePermittedAddressesAsync("mcp.example.test", false, mixed).AsTask());
        Assert.Equal("AddressNotPermitted", denied.Code);
        Assert.Equal(2, (await McpEndpointPolicy.ResolvePermittedAddressesAsync("mcp.example.test", true, mixed)).Length);
        var empty = await Assert.ThrowsAsync<McpEndpointRejectedException>(() =>
            McpEndpointPolicy.ResolvePermittedAddressesAsync(
                "mcp.example.test",
                true,
                (_, _) => ValueTask.FromResult(Array.Empty<IPAddress>())).AsTask());
        Assert.Equal("NameResolutionEmpty", empty.Code);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("10.0.0.5")]
    [InlineData("::1")]
    [InlineData("fd00:ec2::254")]
    public async Task HardenedHandlerRejectsInternalResolutionBeforeConnecting(string resolvedAddress)
    {
        var registration = Registration();
        var resolutions = 0;
        var handler = McpEndpointPolicy.CreateHandler(registration, (host, _) =>
        {
            resolutions++;
            Assert.Equal("mcp.example.test", host);
            return ValueTask.FromResult(new[] { IPAddress.Parse(resolvedAddress) });
        });
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.False(handler.UseCookies);
        Assert.False(handler.PreAuthenticate);
        Assert.Equal(DecompressionMethods.None, handler.AutomaticDecompression);
        Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
        Assert.NotNull(handler.ConnectCallback);
        using var transport = new McpHttpTransport([registration], _ => null, _ => handler);

        var failure = await Assert.ThrowsAsync<McpTransportException>(() => transport.SendAsync(Send()).AsTask());

        Assert.Equal(McpTransportFailure.NotSent, failure.Failure);
        Assert.Equal("AddressNotPermitted", failure.Code);
        Assert.Equal(1, resolutions);
    }

    [Fact]
    public async Task RequestsUseTheRegisteredEndpointAndStreamableHttpHeaders()
    {
        var stub = new StubHandler((_, _) => Response(HttpStatusCode.OK, """{"jsonrpc":"2.0","id":2,"result":{}}"""));
        using var transport = Transport(Registration(), stub);

        var response = await transport.SendAsync(Send(new Dictionary<string, string>
        {
            ["MCP-Protocol-Version"] = McpProtocolVersions.Current,
            ["Mcp-Method"] = "tools/call",
            ["Mcp-Name"] = "search",
            ["Mcp-Param-Query"] = "value"
        }));

        Assert.Single(response.Messages);
        var request = Assert.Single(stub.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(new Uri(Endpoint), request.Uri);
        Assert.Equal("application/json", request.ContentType);
        Assert.Contains("application/json", request.Headers["Accept"]);
        Assert.Contains("text/event-stream", request.Headers["Accept"]);
        Assert.Equal(McpProtocolVersions.Current, request.Headers["MCP-Protocol-Version"]);
        Assert.Equal("value", request.Headers["Mcp-Param-Query"]);
        Assert.False(request.Headers.ContainsKey("Authorization"));

        await transport.SendAsync(new McpTransportRequest(
            ServerId,
            McpTransportOperation.CloseSession,
            ReadOnlyMemory<byte>.Empty,
            new Dictionary<string, string>(),
            "session-1"));
        Assert.Equal(HttpMethod.Delete, stub.Requests[1].Method);
        Assert.Equal("session-1", stub.Requests[1].Headers["Mcp-Session-Id"]);
    }

    [Fact]
    public async Task RedirectsAreRejectedAndNeverFollowed()
    {
        var stub = new StubHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            response.Headers.Location = new Uri("https://169.254.169.254/latest/meta-data");
            return Task.FromResult(response);
        });
        using var transport = Transport(Registration(), stub);

        var failure = await Assert.ThrowsAsync<McpTransportException>(() => transport.SendAsync(Send()).AsTask());

        Assert.Equal(McpTransportFailure.Rejected, failure.Failure);
        Assert.Equal("RedirectRejected", failure.Code);
        Assert.Single(stub.Requests);
    }

    [Fact]
    public async Task CredentialsAreResolvedPerRequestAndSentOnlyAsHeaders()
    {
        var credential = "credential-one";
        var stub = new StubHandler((_, _) => Response(HttpStatusCode.Accepted, null));
        using var bearer = new McpHttpTransport(
            [Registration(authMode: McpRemoteAuthMode.Bearer, credentialReference: "McpSecrets:Remote")],
            reference => reference == "McpSecrets:Remote" ? credential : null,
            _ => stub);

        await bearer.SendAsync(Send());
        credential = "credential-two";
        await bearer.SendAsync(Send());

        Assert.Equal("Bearer credential-one", stub.Requests[0].Headers["Authorization"]);
        Assert.Equal("Bearer credential-two", stub.Requests[1].Headers["Authorization"]);
        Assert.All(stub.Requests, request =>
            Assert.DoesNotContain("credential", request.Uri.ToString(), StringComparison.Ordinal));

        var headerStub = new StubHandler((_, _) => Response(HttpStatusCode.Accepted, null));
        using var header = new McpHttpTransport(
            [Registration(McpRemoteAuthMode.Header, "McpSecrets:Remote", "X-Api-Key")],
            _ => "header-credential",
            _ => headerStub);
        await header.SendAsync(Send());
        Assert.Equal("header-credential", Assert.Single(headerStub.Requests).Headers["X-Api-Key"]);
        Assert.False(headerStub.Requests[0].Headers.ContainsKey("Authorization"));
    }

    [Theory]
    [InlineData(null, "CredentialUnresolved")]
    [InlineData("", "CredentialUnresolved")]
    [InlineData("credential-marker\r\nX-Injected: yes", "CredentialRejected")]
    [InlineData("credential-marker\u00e9", "CredentialRejected")]
    public async Task UnresolvedOrUnsafeCredentialsAreNeverSent(string? credential, string code)
    {
        var stub = new StubHandler((_, _) => Response(HttpStatusCode.OK, "{}"));
        using var transport = new McpHttpTransport(
            [Registration(authMode: McpRemoteAuthMode.Bearer, credentialReference: "McpSecrets:Remote")],
            _ => credential,
            _ => stub);

        var failure = await Assert.ThrowsAsync<McpTransportException>(() => transport.SendAsync(Send()).AsTask());

        Assert.Equal(McpTransportFailure.NotSent, failure.Failure);
        Assert.Equal(code, failure.Code);
        Assert.Empty(stub.Requests);
        Assert.DoesNotContain("credential-marker", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CredentialResolverFailuresAreNotSent()
    {
        var stub = new StubHandler((_, _) => Response(HttpStatusCode.OK, "{}"));
        using var transport = new McpHttpTransport(
            [Registration(authMode: McpRemoteAuthMode.Bearer, credentialReference: "McpSecrets:Remote")],
            _ => throw new InvalidOperationException("The secret store is unavailable."),
            _ => stub);

        var failure = await Assert.ThrowsAsync<McpTransportException>(() => transport.SendAsync(Send()).AsTask());

        Assert.Equal("CredentialUnresolved", failure.Code);
        Assert.Empty(stub.Requests);
    }

    [Fact]
    public async Task ServerSentEventsAreParsedStrictly()
    {
        const string stream =
            ": keep-alive comment\r\n\r\n" +
            "event: message\nid: 1\ndata: {\"a\":1}\n\n" +
            "data: {\"b\":\ndata: 2}\n\n" +
            "event: empty\n\n" +
            "data: {\"partial\":true}";
        var stub = new StubHandler((_, _) => Response(HttpStatusCode.OK, stream, "text/event-stream"));
        using var transport = Transport(Registration(), stub);

        var response = await transport.SendAsync(Send());

        Assert.Equal(
            ["{\"a\":1}", "{\"b\":\n2}"],
            response.Messages.Select(message => Encoding.UTF8.GetString(message.Span)));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, McpTransportFailure.Rejected, "Http401")]
    [InlineData(HttpStatusCode.NotFound, McpTransportFailure.Rejected, "Http404")]
    [InlineData(HttpStatusCode.InternalServerError, McpTransportFailure.Unavailable, "Http500")]
    [InlineData(HttpStatusCode.ServiceUnavailable, McpTransportFailure.Unavailable, "Http503")]
    public async Task ErrorStatusesMapToFixedCodesWithoutResponseText(
        HttpStatusCode status,
        McpTransportFailure expected,
        string code)
    {
        var stub = new StubHandler((_, _) => Response(status, "response-body-marker"));
        using var transport = Transport(Registration(), stub);

        var failure = await Assert.ThrowsAsync<McpTransportException>(() => transport.SendAsync(Send()).AsTask());

        Assert.Equal(expected, failure.Failure);
        Assert.Equal(code, failure.Code);
        Assert.DoesNotContain("response-body-marker", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResponsesAreBoundedTypedAndSessionChecked()
    {
        var registration = Registration(maximumResponseBytes: 1_024);
        await AssertInvalid(registration, () => Response(HttpStatusCode.OK, new string('a', 1_025)), "ResponseTooLarge");
        await AssertInvalid(
            registration,
            () => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new UnknownLengthContent(2_048) }),
            "ResponseTooLarge");
        await AssertInvalid(registration, () => Response(HttpStatusCode.OK, "<html></html>", "text/html"), "ContentTypeRejected");
        await AssertInvalid(
            registration,
            async () =>
            {
                var response = await Response(HttpStatusCode.OK, "{}");
                response.Content.Headers.ContentEncoding.Add("gzip");
                return response;
            },
            "ContentEncodingRejected");
        await AssertInvalid(
            registration,
            async () =>
            {
                var response = await Response(HttpStatusCode.OK, "{}");
                response.Headers.TryAddWithoutValidation("Mcp-Session-Id", "bad session");
                return response;
            },
            "SessionIdInvalid");

        var accepted = new StubHandler((_, _) => Response(HttpStatusCode.Accepted, null));
        using (var transport = Transport(registration, accepted))
        {
            Assert.Empty((await transport.SendAsync(Send())).Messages);
        }

        var withSession = new StubHandler(async (_, _) =>
        {
            var response = await Response(HttpStatusCode.OK, "{}");
            response.Headers.TryAddWithoutValidation("Mcp-Session-Id", "session-abc");
            return response;
        });
        using (var transport = Transport(registration, withSession))
        {
            Assert.Equal("session-abc", (await transport.SendAsync(Send())).SessionId);
        }
    }

    [Fact]
    public async Task TimeoutsAreUncertainAndCallerCancellationPropagates()
    {
        var stub = new StubHandler(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var transport = Transport(Registration(timeoutSeconds: 1), stub);

        var failure = await Assert.ThrowsAsync<McpTransportException>(() => transport.SendAsync(Send()).AsTask());
        Assert.Equal(McpTransportFailure.Unavailable, failure.Failure);
        Assert.Equal("Timeout", failure.Code);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            transport.SendAsync(Send(), cancellation.Token).AsTask());
    }

    [Theory]
    [InlineData(HttpRequestError.ConnectionError, McpTransportFailure.NotSent, "ConnectionFailed")]
    [InlineData(HttpRequestError.NameResolutionError, McpTransportFailure.NotSent, "NameResolutionFailed")]
    [InlineData(HttpRequestError.SecureConnectionError, McpTransportFailure.NotSent, "TlsFailed")]
    [InlineData(HttpRequestError.ResponseEnded, McpTransportFailure.Unavailable, "RequestFailed")]
    public async Task ConnectionErrorsAreClassified(HttpRequestError error, McpTransportFailure expected, string code)
    {
        var stub = new StubHandler((_, _) => throw new HttpRequestException(error, "connection-detail"));
        using var transport = Transport(Registration(), stub);

        var failure = await Assert.ThrowsAsync<McpTransportException>(() => transport.SendAsync(Send()).AsTask());

        Assert.Equal(expected, failure.Failure);
        Assert.Equal(code, failure.Code);
    }

    [Fact]
    public async Task UnregisteredServersAndUnexpectedMetadataAreNeverSent()
    {
        var stub = new StubHandler((_, _) => Response(HttpStatusCode.OK, "{}"));
        using var transport = Transport(Registration(), stub);

        var unknown = await Assert.ThrowsAsync<McpTransportException>(() =>
            transport.SendAsync(Send() with { ServerId = "other-server" }).AsTask());
        Assert.Equal("ServerNotRegistered", unknown.Code);
        foreach (var metadata in new[]
                 {
                     new Dictionary<string, string> { ["X-Forwarded-Host"] = "internal" },
                     new Dictionary<string, string> { ["Mcp-Param-Bad Name"] = "value" },
                     new Dictionary<string, string> { ["Mcp-Name"] = "value\r\nInjected: yes" }
                 })
        {
            var rejected = await Assert.ThrowsAsync<McpTransportException>(() => transport.SendAsync(Send(metadata)).AsTask());
            Assert.Equal("MetadataRejected", rejected.Code);
        }

        var badSession = await Assert.ThrowsAsync<McpTransportException>(() =>
            transport.SendAsync(Send() with { SessionId = "bad session" }).AsTask());
        Assert.Equal("SessionIdRejected", badSession.Code);
        Assert.Empty(stub.Requests);
        Assert.Throws<ArgumentException>(() =>
            new McpHttpTransport([Registration(), Registration()], _ => null, _ => new StubHandler((_, _) => Response(HttpStatusCode.OK, "{}"))));
    }

    private static async Task AssertInvalid(
        McpRemoteServerRegistration registration,
        Func<Task<HttpResponseMessage>> respond,
        string code)
    {
        using var transport = Transport(registration, new StubHandler((_, _) => respond()));
        var failure = await Assert.ThrowsAsync<McpTransportException>(() => transport.SendAsync(Send()).AsTask());
        Assert.Equal(McpTransportFailure.InvalidResponse, failure.Failure);
        Assert.Equal(code, failure.Code);
    }

    private static McpRemoteServerRegistration Registration(
        McpRemoteAuthMode authMode = McpRemoteAuthMode.None,
        string? credentialReference = null,
        string? credentialHeaderName = null,
        int timeoutSeconds = McpRemoteServerRegistration.DefaultTimeoutSeconds,
        int maximumResponseBytes = McpRemoteServerRegistration.DefaultMaximumResponseBytes) =>
        new(
            new McpServerDescriptor(ServerId, "Remote MCP", "Untrusted remote server description."),
            new Uri(Endpoint),
            [new McpRemoteToolDefinition("search", "Search", "Untrusted remote tool description.", Schema)],
            McpProtocolVersions.Current,
            authMode,
            credentialReference,
            credentialHeaderName,
            timeoutSeconds: timeoutSeconds,
            maximumResponseBytes: maximumResponseBytes);

    private static McpHttpTransport Transport(McpRemoteServerRegistration registration, StubHandler handler) =>
        new([registration], _ => null, _ => handler);

    private static McpTransportRequest Send(IReadOnlyDictionary<string, string>? metadata = null) =>
        new(
            ServerId,
            McpTransportOperation.Send,
            Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"search","arguments":{}}}"""),
            metadata ?? new Dictionary<string, string>());

    private static Task<HttpResponseMessage> Response(HttpStatusCode status, string? body, string mediaType = "application/json")
    {
        var response = new HttpResponseMessage(status);
        if (body is not null)
        {
            response.Content = new StringContent(body, Encoding.UTF8, mediaType);
        }

        return Task.FromResult(response);
    }

    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri Uri,
        IReadOnlyDictionary<string, string> Headers,
        string? ContentType);

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri!,
                request.Headers.ToDictionary(header => header.Key, header => string.Join(", ", header.Value), StringComparer.OrdinalIgnoreCase),
                request.Content?.Headers.ContentType?.MediaType));
            return respond(request, cancellationToken);
        }
    }

    private sealed class UnknownLengthContent : HttpContent
    {
        private readonly int _length;

        public UnknownLengthContent(int length)
        {
            _length = length;
            Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(Encoding.UTF8.GetBytes(new string('a', _length))).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
