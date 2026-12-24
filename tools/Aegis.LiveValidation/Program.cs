using System.Diagnostics;
using System.Globalization;
using Aegis.Agents;
using Aegis.LiveValidation;
using Aegis.Providers;
using Aegis.Providers.WindowsMl;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

// Opt-in live validation. Reads only environment variables and user secrets, sends one minimal request per
// configured provider, and prints the outcome classification, error code, latency and model ID. Responses,
// prompts and credentials are never printed or persisted.
var configuration = new ConfigurationBuilder()
    .AddUserSecrets(typeof(LiveValidationPlan).Assembly, optional: true)
    .AddEnvironmentVariables()
    .Build();

if (args.Contains("--devices", StringComparer.Ordinal))
{
    return await RunDevicesAsync(configuration, args);
}

IReadOnlyList<LiveCheck> checks;
OidcCheck oidc;
try
{
    checks = LiveValidationPlan.Build(configuration);
    oidc = LiveValidationPlan.BuildOidc(configuration);
}
catch (InvalidOperationException exception)
{
    Console.Error.WriteLine($"Configuration error: {exception.Message}");
    return 2;
}

var failures = 0;
var executed = 0;
foreach (var check in checks)
{
    if (!check.IsConfigured)
    {
        Console.WriteLine($"SKIP  {check.Name}: {check.SkipReason}");
        continue;
    }

    executed++;
    var (outcome, errorCode, latency) = await RunProviderAsync(check);
    if (outcome != nameof(ProviderExecutionOutcome.Completed))
    {
        failures++;
    }

    Console.WriteLine(LiveValidationPlan.Redact(
        $"{(outcome == nameof(ProviderExecutionOutcome.Completed) ? "PASS" : "FAIL")}  {check.Name}: outcome={outcome}" +
        $"{(errorCode is null ? string.Empty : $" code={errorCode}")} latencyMs={latency.ToString(CultureInfo.InvariantCulture)} model={check.ModelId}",
        check.Secrets));
}

if (!oidc.IsConfigured)
{
    Console.WriteLine($"SKIP  OIDC: {oidc.SkipReason}");
}
else
{
    executed++;
    var (passed, detail, latency) = await RunOidcAsync(oidc);
    if (!passed)
    {
        failures++;
    }

    Console.WriteLine(LiveValidationPlan.Redact(
        $"{(passed ? "PASS" : "FAIL")}  OIDC: {detail} latencyMs={latency.ToString(CultureInfo.InvariantCulture)}",
        oidc.Token is null ? [] : [oidc.Token]));
}

Console.WriteLine($"{executed} check(s) run, {failures} not completed, {checks.Count + 1 - executed} skipped.");
return failures == 0 ? 0 : 1;

static async Task<int> RunDevicesAsync(IConfiguration configuration, string[] args)
{
    try
    {
        if (args.Any(arg => arg is not ("--devices" or "--register-installed-eps" or "--download-eps")) ||
            args.Contains("--register-installed-eps") && args.Contains("--download-eps"))
        {
            Console.Error.WriteLine("Use --devices with at most one of --register-installed-eps or --download-eps.");
            return 2;
        }

        var checks = LiveValidationPlan.BuildDevices(configuration);
        var catalogue = new WindowsMlDeviceCatalogue();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        if (args.Contains("--register-installed-eps") || args.Contains("--download-eps"))
        {
            await WindowsMlDeviceCatalogue.RegisterAsync(args.Contains("--download-eps"), timeout.Token);
        }

        var available = catalogue.Enumerate();
        foreach (var device in Enum.GetValues<LocalComputeDevice>())
        {
            var providers = available.Where(entry => entry.Device == device).Select(entry => entry.ExecutionProvider).ToArray();
            Console.WriteLine($"Windows ML {device}: registered={string.Join(", ", providers.DefaultIfEmpty("none"))}");
        }

        var usable = 0;
        var failed = 0;
        foreach (var check in checks)
        {
            var settings = new ConfigurationBuilder().AddInMemoryCollection(check.Configuration).Build();
            var services = new ServiceCollection();
            var roster = services.AddAegisModelRoster(settings, provider => _ => new WindowsMlProvider(provider,
                device => new OnnxWindowsMlTextGenerator(check.WindowsMlModelDirectory!, device), catalogue));
            await using var container = services.BuildServiceProvider();
            var probe = new LocalDeviceChecks(roster, container.GetServices<ILocalDeviceRuntime>());
            foreach (var model in await probe.RefreshAsync(true, timeout.Token))
            foreach (var device in model.Devices)
            {
                Console.WriteLine($"{check.Name} {model.ModelId} {device.Device}: {device.Status} " +
                    $"ep={device.ExecutionProvider ?? "unknown"} latencyMs={device.LatencyMilliseconds} reason={device.Reason ?? "none"}");
                if (device.Status == LocalDeviceStatus.Usable) usable++;
                if (device.Status == LocalDeviceStatus.Failed) failed++;
            }
        }

        Console.WriteLine($"{usable} usable device/model combination(s), {failed} failed.");
        return failed > 0 || checks.Count > 0 && usable == 0 ? 1 : 0;
    }
    catch (ModelRosterValidationException exception)
    {
        Console.Error.WriteLine($"Device configuration error: {exception.Message}");
        return 2;
    }
    catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException or
        System.Runtime.InteropServices.COMException or DllNotFoundException or TypeInitializationException or
        Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
    {
        Console.Error.WriteLine($"Device validation stopped: {exception.GetType().Name}.");
        return 1;
    }
}

static async Task<(string Outcome, string? ErrorCode, long LatencyMs)> RunProviderAsync(LiveCheck check)
{
    var stopwatch = Stopwatch.StartNew();
    try
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(check.Configuration).Build();
        var services = new ServiceCollection();
        services.AddAegisModelRoster(configuration, provider =>
        {
            var generator = new OnnxWindowsMlTextGenerator(check.WindowsMlModelDirectory!);
            return _ => new WindowsMlProvider(provider, generator);
        });
        await using var serviceProvider = services.BuildServiceProvider();
        var provider = serviceProvider.GetServices<IExecutionProvider>().Single();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        stopwatch.Restart();
        var response = await provider.ExecuteAsync(new ProviderExecutionRequest(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), check.ProviderId, check.ModelId, "aegis-live-validation",
            AegisAgentRole.Conversation, "You are a connectivity check. Reply with the single word OK.", "Reply with OK."),
            timeout.Token);
        return (response.Outcome.ToString(), response.ErrorCode, stopwatch.ElapsedMilliseconds);
    }
    catch (Exception exception)
    {
        // Only the exception type is reported: messages from SDKs may echo request details.
        return ("Error", exception.GetType().Name, stopwatch.ElapsedMilliseconds);
    }
}

static async Task<(bool Passed, string Detail, long LatencyMs)> RunOidcAsync(OidcCheck check)
{
    var stopwatch = Stopwatch.StartNew();
    try
    {
        var metadata = check.Issuer.TrimEnd('/') + "/.well-known/openid-configuration";
        var manager = new ConfigurationManager<OpenIdConnectConfiguration>(
            metadata, new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever { RequireHttps = true });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var document = await manager.GetConfigurationAsync(timeout.Token);
        var issuerMatches = string.Equals(document.Issuer.TrimEnd('/'), check.Issuer.TrimEnd('/'), StringComparison.Ordinal);
        var keyCount = document.SigningKeys.Count;
        if (!issuerMatches || keyCount == 0)
        {
            return (false, $"discovery issuerMatches={issuerMatches} signingKeys={keyCount}", stopwatch.ElapsedMilliseconds);
        }

        if (check.Token is null)
        {
            return (true, $"discovery issuerMatches=True signingKeys={keyCount} token=not-supplied", stopwatch.ElapsedMilliseconds);
        }

        var result = await new JsonWebTokenHandler().ValidateTokenAsync(check.Token, new TokenValidationParameters
        {
            ValidIssuer = document.Issuer,
            ValidAudience = check.Audience,
            IssuerSigningKeys = document.SigningKeys,
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            RequireSignedTokens = true,
            RequireExpirationTime = true
        });
        return (result.IsValid,
            $"discovery issuerMatches=True signingKeys={keyCount} tokenValid={result.IsValid}" +
            (result.IsValid ? string.Empty : $" reason={result.Exception?.GetType().Name ?? "Unknown"}"),
            stopwatch.ElapsedMilliseconds);
    }
    catch (Exception exception)
    {
        return (false, $"error={exception.GetType().Name}", stopwatch.ElapsedMilliseconds);
    }
}
