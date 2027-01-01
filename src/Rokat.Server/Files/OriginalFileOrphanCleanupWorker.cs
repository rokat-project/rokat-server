using Rokat.Infrastructure.Files;
using Rokat.Server.Configuration;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Files;

/// <summary>Reconciles originals in bounded passes at startup and on the configured server cleanup schedule.</summary>
public sealed class OriginalFileOrphanCleanupWorker(
    IServiceScopeFactory scopes,
    FileStorageOptions options,
    TimeProvider clock,
    StorageCleanupDiagnostics diagnostics,
    ILogger<OriginalFileOrphanCleanupWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var more = false;
            diagnostics.Started("orphan-originals");
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var result = await scope.ServiceProvider.GetRequiredService<OrphanFileObjectReconciler>()
                    .PollAsync(clock.GetUtcNow(), stoppingToken);
                more = result.MoreWork;
                if (result.UnavailableObjects > 0)
                {
                    diagnostics.Failed("orphan-originals", "OrphanOriginalFileUnavailable");
                    logger.LogWarning("Orphan original cleanup deferred {UnavailableCount} unavailable objects.",
                        result.UnavailableObjects);
                }
                else
                {
                    diagnostics.Succeeded("orphan-originals", result.DeletedOriginals);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                diagnostics.Failed("orphan-originals", "OrphanOriginalCleanupFailed");
                SafeWorkerFailure.Write(logger, exception, "OrphanOriginalCleanup");
            }

            try
            {
                await Task.Delay(more
                    ? TimeSpan.FromMilliseconds(100)
                    : TimeSpan.FromMinutes(options.TemporaryCleanupIntervalMinutes), clock, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
