namespace Rokat.Application.Channels;

/// <summary>Deletes expired message text and event-log entries in bounded transactions.</summary>
public interface ITextRetentionStore
{
    Task<int> PurgeAsync(DateTimeOffset now, int batchSize, CancellationToken cancellationToken = default);
}

/// <summary>Runs retention cleanup without blocking request processing.</summary>
public sealed class TextRetentionService(ITextRetentionStore store, TimeProvider timeProvider)
{
    private const int BatchSize = 100;
    private const int MaximumBatches = 8;
    private static readonly TimeSpan DrainBudget = TimeSpan.FromMilliseconds(100);

    /// <summary>Returns true when cleanup reaches its batch or time limit and should resume promptly.</summary>
    public async Task<bool> DrainAsync(CancellationToken cancellationToken = default)
    {
        var started = timeProvider.GetTimestamp();
        for (var batches = 1; ; batches++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = await store.PurgeAsync(timeProvider.GetUtcNow(), BatchSize, cancellationToken);
            if (count == 0) return false;
            if (batches >= MaximumBatches || timeProvider.GetElapsedTime(started) >= DrainBudget)
                return true;
            await Task.Yield();
        }
    }
}
