using Rokat.Infrastructure.Security;

namespace Rokat.Server.Realtime;

/// <summary>Drains expired credential history in short batches without expiring profiles or live refresh families.</summary>
public sealed class SecurityHistoryRetentionWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<SecurityHistoryRetentionWorker> logger,
    TimeProvider timeProvider) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), timeProvider);
        do
        {
            try
            {
                for (var batch = 0; batch < 8; batch++)
                {
                    await using var scope = scopeFactory.CreateAsyncScope();
                    var removed = await scope.ServiceProvider.GetRequiredService<SecurityHistoryRetentionStore>()
                        .PurgeAsync(timeProvider.GetUtcNow(), cancellationToken: stoppingToken);
                    if (removed == 0) break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Diagnostics.SafeWorkerFailure.Write(logger, exception, "SecurityHistoryRetention");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
