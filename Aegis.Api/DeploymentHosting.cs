using System.Globalization;
using System.Net;
using Azure.Core;
using Azure.Extensions.AspNetCore.Configuration.Secrets;
using Azure.Identity;
using Orleans.Configuration;

namespace Aegis.Api;

/// <summary>
/// Opt-in hosting settings used by the deployment artefacts. Without the relevant keys nothing changes:
/// no Key Vault provider is added and Orleans keeps its default endpoint selection.
/// </summary>
public static class DeploymentHosting
{
    public const string KeyVaultUriKey = "Aegis:KeyVault:Uri";
    public const string KeyVaultClientIdKey = "Aegis:KeyVault:ManagedIdentityClientId";
    public const string EndpointsSection = "Orleans:Endpoints";

    /// <summary>
    /// Adds Azure Key Vault as a configuration source when <c>Aegis:KeyVault:Uri</c> is set. Secrets are read with a
    /// managed identity (user-assigned when a client ID is configured, otherwise <c>DefaultAzureCredential</c>); a
    /// secret named <c>Aegis--Internal--ScopeTicketSigningKey</c> becomes <c>Aegis:Internal:ScopeTicketSigningKey</c>.
    /// </summary>
    public static void AddOptionalKeyVault(
        IConfigurationManager configuration,
        Func<string?, TokenCredential>? credentialFactory = null,
        Action<IConfigurationManager, Uri, TokenCredential>? addSource = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (ResolveKeyVaultUri(configuration) is not { } vaultUri)
        {
            return;
        }

        var clientId = configuration[KeyVaultClientIdKey];
        if (clientId is not null && !Guid.TryParseExact(clientId, "D", out _))
        {
            throw new InvalidOperationException($"{KeyVaultClientIdKey} must be a managed identity client ID GUID.");
        }

        var credential = (credentialFactory ?? DefaultCredential)(clientId);
        (addSource ?? AddKeyVaultSource)(configuration, vaultUri, credential);
    }

    public static Uri? ResolveKeyVaultUri(IConfiguration configuration)
    {
        var value = configuration[KeyVaultUriKey];
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
               uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) && uri.AbsolutePath == "/" &&
               string.IsNullOrEmpty(uri.Query) && uri.Host.EndsWith(".vault.azure.net", StringComparison.OrdinalIgnoreCase)
            ? uri
            : throw new InvalidOperationException($"{KeyVaultUriKey} must be an https://<name>.vault.azure.net/ URI.");
    }

    /// <summary>
    /// Silo endpoint settings. <c>Orleans:Endpoints:UseAppServicePrivateNetwork</c> reads App Service's
    /// <c>WEBSITE_PRIVATE_IP</c> and first two <c>WEBSITE_PRIVATE_PORTS</c> and listens on any address, as App Service
    /// requires. Otherwise <c>AdvertisedIPAddress</c>, <c>SiloPort</c>, <c>GatewayPort</c> and
    /// <c>ListenOnAnyHostAddress</c> are applied when set (for example the pod IP on AKS).
    /// Returns null when nothing is configured.
    /// </summary>
    public static SiloEndpointSettings? ResolveSiloEndpoints(IConfiguration configuration, Func<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        var section = configuration.GetSection(EndpointsSection);
        if (section.GetValue("UseAppServicePrivateNetwork", false))
        {
            if (!IPAddress.TryParse(environment("WEBSITE_PRIVATE_IP"), out var privateIp))
            {
                throw new InvalidOperationException(
                    "WEBSITE_PRIVATE_IP is not available; enable virtual network integration and private ports for this app.");
            }

            var ports = (environment("WEBSITE_PRIVATE_PORTS") ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(port => int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
                                parsed is > 0 and <= 65535 ? parsed : 0)
                .ToArray();
            if (ports.Length < 2 || ports.Take(2).Any(port => port == 0) || ports[0] == ports[1])
            {
                throw new InvalidOperationException(
                    "WEBSITE_PRIVATE_PORTS must provide at least two private ports (set vnetPrivatePortsCount to 2).");
            }

            return new SiloEndpointSettings(privateIp, ports[0], ports[1], ListenOnAnyHostAddress: true);
        }

        if (!section.Exists())
        {
            return null;
        }

        IPAddress? advertised = null;
        if (section["AdvertisedIPAddress"] is { Length: > 0 } address && !IPAddress.TryParse(address, out advertised))
        {
            throw new InvalidOperationException("Orleans:Endpoints:AdvertisedIPAddress must be an IP address.");
        }

        var siloPort = Port(section, "SiloPort", EndpointOptions.DEFAULT_SILO_PORT);
        var gatewayPort = Port(section, "GatewayPort", EndpointOptions.DEFAULT_GATEWAY_PORT);
        if (siloPort == gatewayPort)
        {
            throw new InvalidOperationException("Orleans silo and gateway ports must differ.");
        }

        return new SiloEndpointSettings(advertised, siloPort, gatewayPort, section.GetValue("ListenOnAnyHostAddress", false));
    }

    public static void ConfigureSiloEndpoints(ISiloBuilder siloBuilder, SiloEndpointSettings? settings)
    {
        if (settings is null)
        {
            return;
        }

        if (settings.AdvertisedIPAddress is { } address)
        {
            siloBuilder.ConfigureEndpoints(address, settings.SiloPort, settings.GatewayPort, settings.ListenOnAnyHostAddress);
        }
        else
        {
            siloBuilder.ConfigureEndpoints(settings.SiloPort, settings.GatewayPort,
                listenOnAnyHostAddress: settings.ListenOnAnyHostAddress);
        }
    }

    private static int Port(IConfigurationSection section, string key, int defaultValue)
    {
        var value = section[key];
        if (value is null)
        {
            return defaultValue;
        }

        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535
            ? port
            : throw new InvalidOperationException($"Orleans:Endpoints:{key} must be a TCP port.");
    }

    private static void AddKeyVaultSource(IConfigurationManager configuration, Uri vaultUri, TokenCredential credential) =>
        configuration.AddAzureKeyVault(vaultUri, credential, new AzureKeyVaultConfigurationOptions { ReloadInterval = null });

    private static TokenCredential DefaultCredential(string? clientId) =>
        clientId is null
            ? new DefaultAzureCredential()
            : new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(clientId));
}

public sealed record SiloEndpointSettings(IPAddress? AdvertisedIPAddress, int SiloPort, int GatewayPort, bool ListenOnAnyHostAddress);
