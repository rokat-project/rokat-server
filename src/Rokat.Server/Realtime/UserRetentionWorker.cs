using Rokat.Infrastructure.Security;

namespace Rokat.Server.Realtime;

/// <summary>Removes expired inactive profiles and their files in periodic batches using current retention settings.</summary>
public sealed class UserRetentionWorker(
    IServiceScopeFactory scopeFactory,
    TimeProvider clock,
    ILogger<UserRetentionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<UserRetentionStore>().PurgeAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Diagnostics.SafeWorkerFailure.Write(logger, exception, "UserRetention");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
