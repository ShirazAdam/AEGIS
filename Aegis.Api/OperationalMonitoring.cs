using System.Data;
using System.Diagnostics.Metrics;
using Aegis.Observability;
using Aegis.Persistence;
using Aegis.Providers;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Orleans.Runtime;

namespace Aegis.Api;

internal static class OperationalMonitoring
{
    public static void AddOperationalMonitoring(this WebApplicationBuilder builder, string? connectionString)
    {
        var timeout = TimeSpan.FromSeconds(5);
        var checks = builder.Services.AddHealthChecks();
        checks.AddCheck("sql", new SqlReadyCheck(connectionString, false), tags: ["ready"], timeout: timeout);
        checks.AddCheck("schema", new SqlReadyCheck(connectionString, true), tags: ["ready"], timeout: timeout);
        checks.AddCheck<OrleansReadyCheck>("orleans", tags: ["ready"], timeout: timeout);
        if (DeviceChecksEnabled(builder.Configuration))
        {
            checks.AddCheck<LocalComputeHealthCheck>("local-devices", tags: ["local-devices"],
                timeout: TimeSpan.FromMinutes(2));
        }

        if (builder.Configuration.GetValue<bool>("Aegis:Telemetry:SnapshotsEnabled"))
        {
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException("Set ConnectionStrings:ExecutionGraph before enabling telemetry snapshots.");
            }
            var tenants = builder.Configuration.GetSection("Aegis:GraphOutbox:TenantIds").Exists()
                ? GraphOutboxBackgroundService.ReadTenantAllowlist(builder.Configuration) : [];
            var seconds = builder.Configuration.GetValue("Aegis:Telemetry:SnapshotIntervalSeconds", 30);
            if (seconds is < 15 or > 300)
            {
                throw new InvalidOperationException("Telemetry snapshot interval must be between 15 and 300 seconds.");
            }
            builder.Services.AddHostedService(services => new SqlOperationalSnapshots(connectionString, tenants,
                TimeSpan.FromSeconds(seconds), services.GetRequiredService<ILogger<SqlOperationalSnapshots>>()));
        }
        if (builder.Configuration.GetValue<bool>("Aegis:Telemetry:ConsoleExporterEnabled"))
        {
            builder.Services.AddOpenTelemetry()
                .WithMetrics(metrics => metrics.AddMeter(AegisTelemetry.InstrumentationName).AddConsoleExporter())
                .WithTracing(tracing => tracing.AddSource(AegisTelemetry.InstrumentationName).AddConsoleExporter());
        }
    }

    public static void MapOperationalMonitoring(this WebApplication app)
    {
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains("ready")
        });
        if (DeviceChecksEnabled(app.Configuration))
        {
            app.MapHealthChecks("/health/local-devices", new HealthCheckOptions
            {
                Predicate = check => check.Tags.Contains("local-devices"),
                ResponseWriter = (context, report) => context.Response.WriteAsJsonAsync(
                    report.Entries["local-devices"].Data, context.RequestAborted)
            }).RequireAuthorization();
        }
    }

    private static bool DeviceChecksEnabled(IConfiguration configuration) =>
        configuration.GetSection(ModelRoster.ConfigurationSectionPath).Exists() &&
        configuration.GetValue<bool>("Aegis:LocalDevices:HealthProbeEnabled");
}

internal sealed class LocalComputeHealthCheck(LocalDeviceChecks checks) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var reports = await checks.RefreshAsync(true, cancellationToken);
        var data = new Dictionary<string, object> { ["models"] = reports };
        return reports.Any(report => report.Devices.Any(device => device.Status == LocalDeviceStatus.Failed))
            ? HealthCheckResult.Degraded("Some local model device probes failed.", data: data)
            : HealthCheckResult.Healthy("Local model device checks completed.", data);
    }
}
internal sealed class SqlReadyCheck(string? connectionString, bool checkSchema) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return HealthCheckResult.Unhealthy("SQL is not configured.");
        }
        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new SqlCommand(checkSchema
                ? "SELECT MigrationId FROM dbo.AegisSchemaMigrations;"
                : "SELECT 1;", connection) { CommandTimeout = 5 };
            if (!checkSchema)
            {
                return await command.ExecuteScalarAsync(cancellationToken) is 1
                    ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("SQL did not confirm connectivity.");
            }
            var actual = new HashSet<string>(StringComparer.Ordinal);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                actual.Add(reader.GetString(0));
            }
            return actual.SetEquals(SqlServerExecutionGraphMigrator.ExpectedMigrationIds)
                ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("Migration history does not match this API version.");
        }
        catch (Exception exception) when (exception is SqlException or InvalidOperationException or ArgumentException)
        {
            return HealthCheckResult.Unhealthy(checkSchema ? "Migration history is not available." : "SQL is not reachable.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HealthCheckResult.Unhealthy("SQL health check did not complete.");
        }
    }
}

internal sealed class OrleansReadyCheck(IServiceProvider services) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var membership = services.GetService<IClusterMembershipService>();
        var local = services.GetService<ILocalSiloDetails>();
        return Task.FromResult(membership is not null && local is not null &&
            membership.CurrentSnapshot.GetSiloStatus(local.SiloAddress) == SiloStatus.Active
            ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("The local Orleans silo is not active."));
    }
}

internal sealed class SqlOperationalSnapshots : BackgroundService
{
    private static readonly string[] GoalStates =
        ["Pending", "Leased", "Dispatching", "Completed", "Failed", "Uncertain", "ReconciliationPending"];
    private static readonly string[] ProviderStates = ["NotStarted", "Dispatching", "Completed", "Rejected", "Uncertain", "Resolved"];
    private static readonly string[] OutboxStates = ["Pending", "Leased", "Acknowledged", "DeadLetter"];
    private readonly string _connectionString;
    private readonly Guid[] _tenants;
    private readonly TimeSpan _interval;
    private readonly ILogger<SqlOperationalSnapshots> _logger;
    private readonly Meter _meter = new(AegisTelemetry.InstrumentationName);
    private Snapshot? _snapshot;

    public SqlOperationalSnapshots(string connectionString, Guid[] tenants, TimeSpan interval, ILogger<SqlOperationalSnapshots> logger)
    {
        _connectionString = connectionString;
        _tenants = tenants;
        _interval = interval;
        _logger = logger;
        _meter.CreateObservableGauge<long>("aegis.goal.queue.rows", () => ReadSnapshot()?.Goals ?? [], "{row}");
        _meter.CreateObservableGauge<long>("aegis.provider.ledger.rows", () => ReadSnapshot()?.Providers ?? [], "{row}");
        _meter.CreateObservableGauge<long>("aegis.outbox.rows", () => ReadSnapshot()?.Outbox ?? [], "{row}");
    }

    private Snapshot? ReadSnapshot()
    {
        var snapshot = Volatile.Read(ref _snapshot);
        return snapshot is not null && DateTimeOffset.UtcNow - snapshot.SampledAt <= _interval + _interval ? snapshot : null;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_interval);
        do
        {
            using var observation = OperationalTelemetry.Start("ops.snapshot");
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                Volatile.Write(ref _snapshot, await SampleAsync(deadline.Token));
                observation.Complete("sampled");
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                observation.Complete("stopped");
                return;
            }
            catch (Exception exception) when (exception is SqlException or OperationCanceledException or InvalidOperationException)
            {
                Volatile.Write(ref _snapshot, null);
                _logger.LogWarning("Operational SQL snapshot could not be collected.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task<Snapshot> SampleAsync(CancellationToken token)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var command = new SqlCommand("""
            SELECT s.State, COUNT_BIG(*) FROM dbo.ExecutionWorkItems w
            CROSS APPLY (VALUES (CASE WHEN Status = 'Pending' AND ProviderRecoveryOnly = 1
                                      THEN 'ReconciliationPending' ELSE Status END)) s(State)
            GROUP BY s.State;

            SELECT s.State, COUNT_BIG(*) FROM dbo.ProviderExecutions p
            LEFT JOIN dbo.ProviderOperationSeals r ON r.TenantId = p.TenantId
                AND r.ExecutionId = p.ExecutionId AND r.OperationId = p.OperationId
            CROSS APPLY (VALUES (CASE WHEN r.OperationId IS NULL THEN p.Status ELSE 'Resolved' END)) s(State)
            GROUP BY s.State;
            """, connection) { CommandTimeout = 5 };
        if (_tenants.Length > 0)
        {
            var parameters = new string[_tenants.Length];
            for (var index = 0; index < _tenants.Length; index++)
            {
                parameters[index] = $"@Tenant{index}";
                command.Parameters.Add(parameters[index], SqlDbType.UniqueIdentifier).Value = _tenants[index];
            }
            command.CommandText += $$"""

                SELECT s.State, COUNT_BIG(*) FROM dbo.ExecutionGraphOutbox
                CROSS APPLY (VALUES (CASE WHEN DeadLetteredAt IS NOT NULL THEN 'DeadLetter'
                    WHEN DeliveredAt IS NOT NULL THEN 'Acknowledged'
                    WHEN LeaseUntil > SYSUTCDATETIME() THEN 'Leased' ELSE 'Pending' END)) s(State)
                WHERE TenantId IN ({{string.Join(", ", parameters)}}) GROUP BY s.State;
                """;
        }
        await using var reader = await command.ExecuteReaderAsync(token);
        var goals = await ReadStatesAsync(reader, GoalStates, token);
        await reader.NextResultAsync(token);
        var providers = await ReadStatesAsync(reader, ProviderStates, token);
        var outbox = await reader.NextResultAsync(token) ? await ReadStatesAsync(reader, OutboxStates, token) : [];
        return new(goals, providers, outbox, DateTimeOffset.UtcNow);
    }

    private static async Task<Measurement<long>[]> ReadStatesAsync(SqlDataReader reader, string[] knownStates, CancellationToken token)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        while (await reader.ReadAsync(token))
        {
            counts.Add(reader.GetString(0), reader.GetInt64(1));
        }
        return knownStates.Select(state => new Measurement<long>(counts.GetValueOrDefault(state),
            new KeyValuePair<string, object?>("aegis.state", state))).ToArray();
    }

    public override void Dispose()
    {
        base.Dispose();
        _meter.Dispose();
    }

    private sealed record Snapshot(Measurement<long>[] Goals, Measurement<long>[] Providers,
        Measurement<long>[] Outbox, DateTimeOffset SampledAt);
}
