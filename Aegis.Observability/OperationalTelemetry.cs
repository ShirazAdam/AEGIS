using System.Diagnostics;

namespace Aegis.Observability;

public sealed class OperationalTelemetry : IDisposable
{
    private static readonly System.Diagnostics.Metrics.Counter<long> Operations =
        AegisTelemetry.Meter.CreateCounter<long>("aegis.operations.count", "{operation}");
    private static readonly System.Diagnostics.Metrics.Histogram<double> Duration =
        AegisTelemetry.Meter.CreateHistogram<double>("aegis.operations.duration", "ms");
    private static readonly System.Diagnostics.Metrics.Counter<long> Records =
        AegisTelemetry.Meter.CreateCounter<long>("aegis.operations.records", "{record}");

    private readonly string _name;
    private readonly Activity? _activity;
    private readonly long _started = Stopwatch.GetTimestamp();
    private string _outcome = "failed";
    private long? _records;

    private OperationalTelemetry(string name)
    {
        _name = name;
        _activity = AegisTelemetry.ActivitySource.StartActivity(name);
    }

    // Callers supply fixed operation and outcome labels, never request, entity or credential values.
    public static OperationalTelemetry Start(string name) => new(name);

    public void Complete(string outcome, long? records = null)
    {
        _outcome = outcome;
        _records = records;
    }

    public void Dispose()
    {
        var tags = new TagList { { "aegis.operation", _name }, { "aegis.outcome", _outcome } };
        Operations.Add(1, tags);
        Duration.Record(Stopwatch.GetElapsedTime(_started).TotalMilliseconds, tags);
        if (_records is { } records)
        {
            Records.Add(records, tags);
            _activity?.SetTag("aegis.records", records);
        }
        _activity?.SetTag("aegis.outcome", _outcome);
        if (_outcome == "failed")
        {
            _activity?.SetStatus(ActivityStatusCode.Error);
        }
        _activity?.Dispose();
    }
}
