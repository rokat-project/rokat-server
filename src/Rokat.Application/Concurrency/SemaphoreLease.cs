namespace Rokat.Application.Concurrency;

/// <summary>Acquires an existing semaphore and releases its permit exactly once after the operation finishes.</summary>
internal static class SemaphoreLease
{
    internal static async ValueTask<IDisposable> EnterAsync(SemaphoreSlim semaphore,
        CancellationToken cancellationToken)
    {
        await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Lease(semaphore);
    }

    /// <summary>Returns an acquired permit once, including when callers dispose it repeatedly.</summary>
    private sealed class Lease(SemaphoreSlim semaphore) : IDisposable
    {
        private SemaphoreSlim? _remaining = semaphore;

        public void Dispose()
        {
            Interlocked.Exchange(ref _remaining, null)?.Release();
        }
    }
}
