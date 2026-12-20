using Aegis.ExecutionGraph;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aegis.Api;

public sealed class GraphOutboxBackgroundService : BackgroundService
{
    private readonly GraphOutboxPublisher _publisher;
    private readonly Guid[] _tenantIds;
    private readonly string _workerId;
    private readonly TimeSpan _leaseDuration;
    private readonly TimeSpan _retryDelay;
    private readonly TimeSpan _pollInterval;
    private readonly ILogger<GraphOutboxBackgroundService> _logger;

    public GraphOutboxBackgroundService(
        IGraphOutboxStore store,
        IGraphOutboxSink sink,
        IConfiguration configuration,
        ILogger<GraphOutboxBackgroundService> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(configuration);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _publisher = new GraphOutboxPublisher(store, sink);
        _tenantIds = configuration
            .GetSection("Aegis:GraphOutbox:TenantIds")
            .Get<string[]>()?
            .Select(ParseTenantId)
            .Distinct()
            .ToArray()
            ?? [];
        if (_tenantIds.Length == 0 || _tenantIds.Length > 128)
        {
            throw new InvalidOperationException(
                "Configure between 1 and 128 tenant IDs to enable graph outbox delivery.");
        }

        _workerId = configuration["Aegis:GraphOutbox:WorkerId"] ?? $"graph-outbox-{Guid.NewGuid():N}";
        if (string.IsNullOrWhiteSpace(_workerId) || _workerId.Length > 128 || _workerId.Any(char.IsControl))
        {
            throw new InvalidOperationException("The graph outbox worker ID is invalid.");
        }

        _leaseDuration = ReadBoundedSeconds(configuration, "LeaseSeconds", 120, 10, 600);
        _retryDelay = ReadBoundedSeconds(configuration, "RetryDelaySeconds", 30, 0, 604_800);
        _pollInterval = ReadBoundedSeconds(configuration, "PollIntervalSeconds", 2, 1, 300);
    }

    public async Task<int> PublishRoundAsync(CancellationToken cancellationToken = default)
    {
        var publishedCount = 0;
        foreach (var tenantId in _tenantIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await _publisher.PublishNextAsync(
                    tenantId,
                    _workerId,
                    _leaseDuration,
                    _retryDelay,
                    cancellationToken))
                {
                    publishedCount++;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogError(
                    exception,
                    "Graph outbox publication failed. TenantId={TenantId} ErrorType={ErrorType}",
                    tenantId,
                    exception.GetType().Name);
            }
        }

        return publishedCount;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (await PublishRoundAsync(stoppingToken) == 0)
            {
                await Task.Delay(_pollInterval, stoppingToken);
            }
        }
    }

    private static Guid ParseTenantId(string? value)
    {
        if (!Guid.TryParse(value, out var tenantId) || tenantId == Guid.Empty)
        {
            throw new InvalidOperationException("Graph outbox tenant IDs must be non-empty GUIDs.");
        }

        return tenantId;
    }

    private static TimeSpan ReadBoundedSeconds(
        IConfiguration configuration,
        string name,
        int defaultValue,
        int minimum,
        int maximum)
    {
        var value = configuration.GetValue(name, defaultValue);
        if (value < minimum || value > maximum)
        {
            throw new InvalidOperationException(
                $"Aegis:GraphOutbox:{name} must be between {minimum} and {maximum} seconds.");
        }

        return TimeSpan.FromSeconds(value);
    }
}
