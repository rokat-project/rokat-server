using System.Threading.RateLimiting;

namespace Rokat.Server.Realtime;

/// <summary>Charges bounded connection work against a timer-free, monotonic framework token bucket.</summary>
internal sealed class ConnectionTokenBudget(int capacity, int tokensPerSecond) : IDisposable
{
    private readonly Lock _gate = new();

    private readonly TokenBucketRateLimiterOptions _options = new()
    {
        TokenLimit = capacity,
        TokensPerPeriod = capacity,
        ReplenishmentPeriod = TimeSpan.FromSeconds((double)capacity / tokensPerSecond),
        AutoReplenishment = false,
        QueueLimit = 0,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst
    };

    private TokenBucketRateLimiter? _limiter;
    private bool _disposed;

    internal bool TryAcquire(int cost = 1)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            if (_limiter is null)
            {
                _limiter = new TokenBucketRateLimiter(_options);
            }
            else
            {
                _limiter.TryReplenish();
                if (_limiter.IdleDuration.HasValue)
                {
                    // Full buckets keep their old refill timestamp. Renew it so idle credit cannot be spent twice.
                    _limiter.Dispose();
                    _limiter = new TokenBucketRateLimiter(_options);
                }
            }

            using var lease = _limiter.AttemptAcquire(cost);
            return lease.IsAcquired;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _limiter?.Dispose();
            _limiter = null;
        }
    }
}
