using Rokat.Application.Bots;
using Rokat.Infrastructure.Bots;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Bots;

/// <summary>Resumes committed external installation requests after restart without performing network IO in database transactions.</summary>
public sealed class BotInstallationWorker(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<BotInstallationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var maintenanceAt = clock.GetUtcNow();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        do
        {
            try
            {
                // One bounded request per tick prevents an unavailable operator from starving other application workers.
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IBotInstallationService>()
                    .DispatchNextHandshakeAsync(stoppingToken);
                if (clock.GetUtcNow() < maintenanceAt) continue;

                await scope.ServiceProvider.GetRequiredService<BotRetentionStore>().PurgeAsync(stoppingToken);
                maintenanceAt = clock.GetUtcNow().AddMinutes(1);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                SafeWorkerFailure.Write(logger, exception, "BotInstallation");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
