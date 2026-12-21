using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace Aegis.Mcp;

public enum McpAddressClass
{
    Public,
    Private,
    Denied
}

public sealed class McpEndpointRejectedException(string code)
    : Exception($"The MCP endpoint was rejected: {code}.")
{
    public string Code { get; } = code;
}

/// <summary>
/// Server-side request forgery controls for remote MCP endpoints. Registration accepts only a fixed
/// HTTPS origin without user information, query or fragment. Every new connection is checked again:
/// the host and port must equal the registered endpoint, and every resolved address must be public
/// (or private, when explicitly allowed). Loopback, link-local, multicast, documentation, translation
/// and other special-purpose ranges are always denied, including through IPv4-mapped IPv6 forms.
/// </summary>
public static class McpEndpointPolicy
{
    public delegate ValueTask<IPAddress[]> HostResolver(string host, CancellationToken cancellationToken);

    public static Uri ValidateEndpoint(Uri endpoint, bool allowPrivateNetwork)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri ||
            !StringComparer.Ordinal.Equals(endpoint.Scheme, Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(endpoint.UserInfo) ||
            !string.IsNullOrEmpty(endpoint.Query) ||
            !string.IsNullOrEmpty(endpoint.Fragment) ||
            string.IsNullOrEmpty(endpoint.IdnHost) ||
            endpoint.OriginalString.Length > 2_048)
        {
            throw new ArgumentException(
                "MCP endpoints must be absolute HTTPS URLs without user information, query string or fragment.",
                nameof(endpoint));
        }

        var host = HostName(endpoint);
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("MCP endpoints must not target loopback names.", nameof(endpoint));
        }

        if (IPAddress.TryParse(host, out var literal) && !IsPermitted(literal, allowPrivateNetwork))
        {
            throw new ArgumentException("The MCP endpoint address is not permitted.", nameof(endpoint));
        }

        return endpoint;
    }

    public static bool IsPermitted(IPAddress address, bool allowPrivateNetwork) =>
        Classify(address) switch
        {
            McpAddressClass.Public => true,
            McpAddressClass.Private => allowPrivateNetwork,
            _ => false
        };

    public static McpAddressClass Classify(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var bytes = address.GetAddressBytes();
        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => ClassifyIPv4(bytes),
            AddressFamily.InterNetworkV6 => ClassifyIPv6(bytes),
            _ => McpAddressClass.Denied
        };
    }

    /// <summary>
    /// Resolves the host and returns its addresses only when every address is permitted, so a
    /// mixture of public and internal answers cannot be used to reach an internal service.
    /// </summary>
    public static async ValueTask<IPAddress[]> ResolvePermittedAddressesAsync(
        string host,
        bool allowPrivateNetwork,
        HostResolver? resolver = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        var addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : resolver is null
                ? await Dns.GetHostAddressesAsync(host, cancellationToken)
                : await resolver(host, cancellationToken);
        if (addresses is not { Length: > 0 })
        {
            throw new McpEndpointRejectedException("NameResolutionEmpty");
        }

        if (addresses.Any(address => !IsPermitted(address, allowPrivateNetwork)))
        {
            throw new McpEndpointRejectedException("AddressNotPermitted");
        }

        return addresses;
    }

    /// <summary>
    /// Creates the hardened handler for one registered server: no redirects, proxy, cookies or
    /// automatic decompression, default TLS certificate validation, and the connect-time address check.
    /// </summary>
    public static SocketsHttpHandler CreateHandler(McpRemoteServerRegistration registration, HostResolver? resolver = null)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var expectedHost = HostName(registration.Endpoint);
        var expectedPort = registration.Endpoint.Port;
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            PreAuthenticate = false,
            Credentials = null,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxResponseHeadersLength = 64,
            ConnectCallback = async (context, cancellationToken) =>
            {
                var target = context.DnsEndPoint;
                if (!StringComparer.OrdinalIgnoreCase.Equals(target.Host.Trim('[', ']'), expectedHost) ||
                    target.Port != expectedPort)
                {
                    throw new McpEndpointRejectedException("EndpointMismatch");
                }

                var addresses = await ResolvePermittedAddressesAsync(
                    expectedHost,
                    registration.AllowPrivateNetwork,
                    resolver,
                    cancellationToken);
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(addresses, expectedPort, cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
    }

    internal static string HostName(Uri endpoint) => endpoint.IdnHost.Trim('[', ']');

    private static McpAddressClass ClassifyIPv4(byte[] b) => (b[0], b[1], b[2], b[3]) switch
    {
        (0, _, _, _) or (127, _, _, _) => McpAddressClass.Denied,
        (169, 254, _, _) => McpAddressClass.Denied,
        (192, 0, 0, _) or (192, 0, 2, _) or (192, 88, 99, _) => McpAddressClass.Denied,
        (198, 18 or 19, _, _) or (198, 51, 100, _) or (203, 0, 113, _) => McpAddressClass.Denied,
        (>= 224, _, _, _) => McpAddressClass.Denied,
        // Cloud metadata services inside otherwise private ranges are never reachable, even with opt-in.
        (100, 100, 100, 200) => McpAddressClass.Denied,
        (10, _, _, _) or (192, 168, _, _) => McpAddressClass.Private,
        (172, >= 16 and <= 31, _, _) => McpAddressClass.Private,
        (100, >= 64 and <= 127, _, _) => McpAddressClass.Private,
        _ => McpAddressClass.Public
    };

    private static readonly IPAddress AwsMetadataIPv6 = IPAddress.Parse("fd00:ec2::254");

    private static McpAddressClass ClassifyIPv6(byte[] b)
    {
        if ((b[0] & 0xFE) == 0xFC)
        {
            return new IPAddress(b).Equals(AwsMetadataIPv6) ? McpAddressClass.Denied : McpAddressClass.Private;
        }

        // Only global unicast (2000::/3) can be public; within it, deny special-purpose ranges that
        // embed IPv4 addresses (Teredo, 6to4, NAT64 is outside 2000::/3) or are reserved for documentation.
        if ((b[0] & 0xE0) != 0x20)
        {
            return McpAddressClass.Denied;
        }

        return (b[0], b[1], b[2], b[3]) switch
        {
            (0x20, 0x01, 0x00 or 0x01, _) => McpAddressClass.Denied,
            (0x20, 0x01, 0x0D, 0xB8) => McpAddressClass.Denied,
            (0x20, 0x02, _, _) => McpAddressClass.Denied,
            (0x3F, 0xFF, < 0x10, _) => McpAddressClass.Denied,
            _ => McpAddressClass.Public
        };
    }
}
