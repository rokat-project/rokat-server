using System.Diagnostics;
using Rokat.Infrastructure.Operations;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Realtime;

/// <summary>Runs bounded service-history retirement on startup and periodically with observable progress and failures.</summary>
public sealed class ServiceDataRetentionWorker(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    StorageCleanupDiagnostics diagnostics,
    ILogger<ServiceDataRetentionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        const string category = "ServiceData";
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        do
        {
            diagnostics.Started(category);
            try
            {
                var stopwatch = Stopwatch.StartNew();
                var removed = 0;
                for (var batch = 0; batch < 8; batch++)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var count = await scope.ServiceProvider.GetRequiredService<ServiceDataRetentionStore>()
                        .PurgeAsync(clock.GetUtcNow(), stoppingToken);
                    removed += count;
                    if (count == 0 || stopwatch.Elapsed > TimeSpan.FromMilliseconds(250)) break;
                }

                diagnostics.Succeeded(category, removed);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                diagnostics.Failed(category, "ServiceDataRetentionFailed");
                SafeWorkerFailure.Write(logger, exception, category);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
