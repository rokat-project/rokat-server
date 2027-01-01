using Rokat.Application.Media;

namespace Rokat.Server.Bots;

/// <summary>Prioritizes bot authorization loss and retries unconfirmed SFU removals without room-wide backoff.</summary>
public sealed class BotMediaAdmissionWorker(
    IServiceScopeFactory scopes,
    ILogger<BotMediaAdmissionWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IBotMediaAdmissionGuard>()
                    .ReconcileBotAdmissionsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Diagnostics.SafeWorkerFailure.Write(logger, exception, "BotMediaRevocation");
            }
    }
}
