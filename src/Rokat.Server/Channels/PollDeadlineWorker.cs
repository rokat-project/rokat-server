using Rokat.Application.Channels;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Channels;

/// <summary>Closes persisted expired polls after restarts and emits their transactional outbox invalidations.</summary>
public sealed class PollDeadlineWorker(IServiceScopeFactory scopes, ILogger<PollDeadlineWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            try
            {
                int completed;
                do
                {
                    await using var scope = scopes.CreateAsyncScope();
                    completed = await scope.ServiceProvider.GetRequiredService<IChatFeatureStore>()
                        .CloseExpiredAsync(stoppingToken);
                } while (completed > 0 && !stoppingToken.IsCancellationRequested);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                SafeWorkerFailure.Write(logger, exception, "PollDeadline",
                    failureCode: "PollDeadlineProcessingFailed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
