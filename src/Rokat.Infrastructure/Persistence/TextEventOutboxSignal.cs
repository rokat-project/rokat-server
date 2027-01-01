namespace Rokat.Infrastructure.Persistence;

/// <summary>Coalesces committed outbox writes into one bounded wake-up without replacing durable retry polling.</summary>
public sealed class TextEventOutboxSignal : IDisposable
{
    private readonly SemaphoreSlim _pending = new(0, 1);
    private readonly Lock _notifyGate = new();

    public void Notify()
    {
        lock (_notifyGate)
        {
            if (_pending.CurrentCount == 0) _pending.Release();
        }
    }

    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        return _pending.WaitAsync(timeout, cancellationToken);
    }

    public void Dispose()
    {
        _pending.Dispose();
    }
}
