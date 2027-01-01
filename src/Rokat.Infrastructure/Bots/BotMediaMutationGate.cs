using System.Threading.RateLimiting;
using Rokat.Application.Channels;

namespace Rokat.Infrastructure.Bots;

/// <summary>Serializes each installation's media commands across their short database and external room-control phases.</summary>
public sealed class BotMediaMutationGate : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private bool _disposed;

    public async ValueTask<IDisposable> EnterAsync(Guid installationId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Entry entry;
        ValueTask<RateLimitLease> acquisition;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(installationId, out entry!))
            {
                if (_entries.Count >= 1024)
                    throw new TextChannelException("RateLimited", "The media mutation budget is exhausted.");
                _entries[installationId] = entry = new Entry();
            }

            // Register the waiter before releasing the dictionary lock so an idle entry cannot disappear underneath it.
            acquisition = entry.Limiter.AcquireAsync(1, ct);
        }

        RateLimitLease lease;
        try
        {
            lease = await acquisition.ConfigureAwait(false);
        }
        catch
        {
            Release(installationId, entry, null);
            throw;
        }

        if (lease.IsAcquired) return new Lease(this, installationId, entry, lease);

        Release(installationId, entry, lease);
        throw new TextChannelException("RateLimited", "The integration has too many pending media mutations.");
    }

    private void Release(Guid id, Entry entry, RateLimitLease? lease)
    {
        lock (_gate)
        {
            lease?.Dispose();
            if (_disposed || !_entries.TryGetValue(id, out var current) || current != entry) return;
            var state = entry.Limiter.GetStatistics()!;
            if (state is not { CurrentAvailablePermits: 1, CurrentQueuedCount: 0 }) return;

            _entries.Remove(id);
            entry.Limiter.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var entry in _entries.Values) entry.Limiter.Dispose();
            _entries.Clear();
        }
    }

    /// <summary>Owns one integration's serialized work and finite FIFO waiting queue.</summary>
    private sealed class Entry
    {
        public ConcurrencyLimiter Limiter { get; } = new(new ConcurrencyLimiterOptions
        {
            PermitLimit = 1,
            QueueLimit = 31,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        });
    }

    /// <summary>Releases a single installation mutation slot exactly once after all external work ends.</summary>
    private sealed class Lease(BotMediaMutationGate owner, Guid id, Entry entry, RateLimitLease lease) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Release(id, entry, lease);
        }
    }
}
