namespace Rokat.Server.Realtime;

/// <summary>Flushes participant lease changes in short windows and retries failed private delivery without losing renewals.</summary>
public sealed class ChannelPresenceWorker(
    IServiceScopeFactory scopes,
    ILogger<ChannelPresenceWorker> logger,
    TimeProvider clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
            try
            {
                var dispatchedChannels = new HashSet<Guid>();
                for (var batch = 0; batch < 8; batch++)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var dispatcher = scope.ServiceProvider.GetRequiredService<ChannelPresenceDispatcher>();
                    if (await dispatcher.DispatchAsync(dispatchedChannels, stoppingToken) == 0) break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Diagnostics.SafeWorkerFailure.Write(logger, exception, "ChannelParticipantPresence");
            }
    }
}
