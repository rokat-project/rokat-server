namespace Rokat.Application.Concurrency;

/// <summary>Serializes operations for one identity and releases idle gates after their last caller or waiter leaves.</summary>
public sealed class KeyedOperationGate<TKey> where TKey : notnull
{
    private readonly Lock _sync = new();
    private readonly Dictionary<TKey, Entry> _entries = new();

    /// <summary>Reports active or queued operations for deferrable cleanup, without acquiring the gate.</summary>
    internal bool IsInUse(TKey key)
    {
        lock (_sync) return _entries.ContainsKey(key);
    }

    /// <summary>Acquires an idle identity without waiting for an existing operation or waiter.</summary>
    public bool TryEnter(TKey key, out IDisposable? lease)
    {
        lock (_sync)
        {
            if (_entries.ContainsKey(key))
            {
                lease = null;
                return false;
            }

            var entry = new Entry { References = 1 };
            entry.Semaphore.Wait();
            _entries.Add(key, entry);
            lease = new Lease(() => Release(key, entry, true));
            return true;
        }
    }

    public async ValueTask<IDisposable> EnterAsync(TKey key, CancellationToken cancellationToken = default)
    {
        Entry entry;
        lock (_sync)
        {
            if (!_entries.TryGetValue(key, out entry!)) _entries.Add(key, entry = new Entry());
            entry.References++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new Lease(() => Release(key, entry, true));
        }
        catch
        {
            Release(key, entry, false);
            throw;
        }
    }

    private void Release(TKey key, Entry entry, bool acquired)
    {
        lock (_sync)
        {
            if (acquired) entry.Semaphore.Release();
            if (--entry.References != 0) return;
            _entries.Remove(key);
            entry.Semaphore.Dispose();
        }
    }

    /// <summary>Counts active operations and waiters sharing one identity.</summary>
    private sealed class Entry
    {
        internal SemaphoreSlim Semaphore { get; } = new(1, 1);
        internal int References;
    }

    /// <summary>Releases an acquired operation exactly once.</summary>
    private sealed class Lease(Action release) : IDisposable
    {
        private Action? _remaining = release;

        public void Dispose()
        {
            Interlocked.Exchange(ref _remaining, null)?.Invoke();
        }
    }
}
