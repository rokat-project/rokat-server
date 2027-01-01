using Rokat.Application.Channels;
using Rokat.Infrastructure.Channels;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Realtime;

/// <summary>Drains expired text records in short scopes, yielding between busy cleanup rounds.</summary>
public sealed class TextRetentionWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<TextRetentionWorker> logger,
    TimeProvider clock,
    StorageCleanupDiagnostics diagnostics)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var budgetReached = false;
            try
            {
                diagnostics.Started("event-queue");
                await using var scope = scopeFactory.CreateAsyncScope();
                var store = new WorkerRetentionStore(
                    ActivatorUtilities.CreateInstance<SqliteTextRetentionStore>(scope.ServiceProvider));
                budgetReached = await new TextRetentionService(store, clock).DrainAsync(stoppingToken);
                diagnostics.Succeeded("event-queue", store.ExpiredEvents);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                diagnostics.Failed("event-queue", "EventQueueRetentionFailed");
                SafeWorkerFailure.Write(logger, exception, "TextRetention", LogLevel.Error);
            }

            try
            {
                await Task.Delay(budgetReached ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromMinutes(1),
                    stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    /// <summary>Includes stuck notifications in the same bounded cleanup as expired messages.</summary>
    private sealed class WorkerRetentionStore(SqliteTextRetentionStore store) : ITextRetentionStore
    {
        public int ExpiredEvents { get; private set; }

        public async Task<int> PurgeAsync(DateTimeOffset now, int batchSize, CancellationToken cancellationToken = default)
        {
            var result = await store.PurgeForWorkerAsync(now, batchSize, cancellationToken);
            ExpiredEvents += result.ExpiredEvents;
            return result.DeletedMessages + result.ExpiredEvents;
        }
    }
}
