using Rokat.Application.Diagnostics;

namespace Rokat.Server.Diagnostics;

/// <summary>Counts completed application requests in bounded memory without retaining request data or identifiers.</summary>
public sealed class ServerActivityMetrics(ServerMetricsCollectionControl collection)
{
    private readonly Lock _gate = new();
    private long? _generation;
    private long _httpCompleted, _httpClientErrors, _httpServerErrors, _httpAborted;
    private long _hubCompleted, _hubFailed, _hubAborted;
    private double _httpElapsedMilliseconds;

    public void RecordHttp(double elapsedMilliseconds, int statusCode, bool aborted)
    {
        if (!collection.Enabled) return;
        lock (_gate)
        {
            if (!PrepareWindow()) return;
            if (aborted)
            {
                _httpAborted++;
                return;
            }

            _httpCompleted++;
            _httpElapsedMilliseconds += elapsedMilliseconds;
            switch (statusCode)
            {
                case >= 400 and < 500:
                    _httpClientErrors++;
                    break;
                case >= 500:
                    _httpServerErrors++;
                    break;
            }
        }
    }

    public void RecordHub(bool failed, bool aborted)
    {
        if (!collection.Enabled) return;
        lock (_gate)
        {
            if (!PrepareWindow()) return;
            if (aborted)
            {
                _hubAborted++;
                return;
            }

            _hubCompleted++;
            if (failed) _hubFailed++;
        }
    }

    public IReadOnlyList<MetricReading> ReadAndReset(DateTimeOffset now, long generation)
    {
        lock (_gate)
        {
            if (collection.EnabledGeneration != generation || !PrepareWindow()) return [];

            MetricReading[] result =
            [
                Count("http.requests.completed", _httpCompleted),
                Count("http.responses.client_errors", _httpClientErrors),
                Count("http.responses.server_errors", _httpServerErrors),
                Count("http.requests.aborted", _httpAborted),
                new("http.duration.mean_ms", "rokat.transport", "milliseconds",
                    _httpCompleted == 0 ? null : _httpElapsedMilliseconds / _httpCompleted,
                    _httpCompleted == 0 ? null : now,
                    _httpCompleted == 0 ? MetricAvailability.NotAvailable : MetricAvailability.Available),
                Count("signalr.commands.completed", _hubCompleted),
                Count("signalr.commands.failed", _hubFailed),
                Count("signalr.commands.aborted", _hubAborted)
            ];
            Reset();
            return result;

            MetricReading Count(string name, long value)
            {
                return new MetricReading(name, "rokat.transport", "count", value, now,
                    MetricAvailability.Available);
            }
        }
    }

    private bool PrepareWindow()
    {
        var generation = collection.EnabledGeneration;
        if (_generation == generation) return generation.HasValue;

        Reset();
        _generation = generation;
        return generation.HasValue;
    }

    private void Reset()
    {
        _httpCompleted = _httpClientErrors = _httpServerErrors = _httpAborted = 0;
        _hubCompleted = _hubFailed = _hubAborted = 0;
        _httpElapsedMilliseconds = 0;
    }
}
