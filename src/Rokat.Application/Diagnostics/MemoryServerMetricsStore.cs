namespace Rokat.Application.Diagnostics;

/// <summary>Retains only the bounded diagnostic window of this process and detects expired or foreign cursors.</summary>
public sealed class MemoryServerMetricsStore : IServerMetricsStore
{
    private readonly Lock _gate = new();
    private readonly Queue<ServerMetricsSnapshot> _samples = new();
    private long _sequence;
    private Guid _processId;
    private ServerMetricsSnapshot? _latest;
    private DateTimeOffset? _minimumCollectedAt;
    private bool _chronological = true;

    public Task<ServerMetricsSnapshot> AppendAsync(ServerMetricsSnapshot snapshot, DateTimeOffset retainFrom,
        int maximumSamples, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumSamples, 1);
        if (snapshot.Metrics.Count > 1024) throw new ArgumentException("The diagnostic snapshot is too large.");
        lock (_gate)
        {
            if (_processId != snapshot.ProcessInstanceId)
            {
                _samples.Clear();
                _sequence = 0;
                _processId = snapshot.ProcessInstanceId;
                _latest = null;
                _minimumCollectedAt = null;
                _chronological = true;
            }

            snapshot = snapshot with { Sequence = ++_sequence, Metrics = (MetricReading[])[.. snapshot.Metrics] };
            if (_latest is not null && snapshot.CollectedAt < _latest.CollectedAt) _chronological = false;
            _latest = snapshot;
            if (_minimumCollectedAt is null || snapshot.CollectedAt < _minimumCollectedAt)
                _minimumCollectedAt = snapshot.CollectedAt;
            _samples.Enqueue(snapshot);
            while (_samples.Count > maximumSamples) _samples.Dequeue();
            if (_chronological)
            {
                while (_samples.TryPeek(out var oldest) && oldest.CollectedAt < retainFrom) _samples.Dequeue();
                _minimumCollectedAt = _samples.TryPeek(out var first) ? first.CollectedAt : null;
                if (_samples.Count == 0) _latest = null;
            }
            else if (_minimumCollectedAt < retainFrom)
            {
                // A clock adjustment may put expired samples inside the queue. Only
                // scan when the cached lower bound can actually violate retention.
                var retainedCount = _samples.Count;
                _latest = null;
                _minimumCollectedAt = null;
                _chronological = true;
                for (var index = 0; index < retainedCount; index++)
                {
                    var retained = _samples.Dequeue();
                    if (retained.CollectedAt < retainFrom) continue;
                    if (_latest is not null && retained.CollectedAt < _latest.CollectedAt) _chronological = false;
                    _latest = retained;
                    if (_minimumCollectedAt is null || retained.CollectedAt < _minimumCollectedAt)
                        _minimumCollectedAt = retained.CollectedAt;
                    _samples.Enqueue(retained);
                }
            }

            return Task.FromResult(snapshot);
        }
    }

    public Task<ServerMetricsSnapshot?> ReadLatestAsync(DateTimeOffset notBefore,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult(_latest is not null && _latest.CollectedAt >= notBefore ? _latest :
                _chronological ? null : _samples.LastOrDefault(x => x.CollectedAt >= notBefore));
        }
    }

    public Task<ServerMetricsPage> ReadPageAsync(long after, int limit, DateTimeOffset notBefore,
        Guid? processInstanceId = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        if (limit is < 1 or > ServerMetricsOptions.MaximumPageSize)
            throw new ArgumentOutOfRangeException(nameof(limit));
        lock (_gate)
        {
            var reset = after > 0 && (processInstanceId != _processId || after > _sequence);
            if (reset) after = 0;
            var selected = new List<ServerMetricsSnapshot>(Math.Min(limit, _samples.Count));
            var foundAvailable = false;
            var hasMore = false;
            foreach (var sample in _samples.Where(sample => sample.CollectedAt >= notBefore))
            {
                if (!foundAvailable)
                {
                    foundAvailable = true;
                    if (after > 0 && after < sample.Sequence - 1)
                    {
                        reset = true;
                        after = 0;
                    }
                }

                if (sample.Sequence <= after) continue;
                if (selected.Count == limit)
                {
                    hasMore = true;
                    break;
                }

                selected.Add(sample);
            }

            var cursor = selected.Count == 0 ? after : selected[^1].Sequence;
            return Task.FromResult(new ServerMetricsPage(selected, foundAvailable ? cursor : 0,
                hasMore, _processId, reset || (!foundAvailable && after > 0)));
        }
    }
}
