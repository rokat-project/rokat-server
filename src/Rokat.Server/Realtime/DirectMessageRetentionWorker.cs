using Rokat.Infrastructure.Persistence;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Realtime;

/// <summary>Erases expired private-message payloads and prunes receipts after their idempotency window ends.</summary>
public sealed class DirectMessageRetentionWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<DirectMessageRetentionWorker> logger,
    TimeProvider clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var removed = await scope.ServiceProvider.GetRequiredService<DirectMessageStore>()
                    .PurgeExpiredAsync(clock.GetUtcNow(), 200, stoppingToken);
                if (removed > 0) continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                SafeWorkerFailure.Write(logger, exception, "DirectMessageRetention", LogLevel.Error);
            }

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
