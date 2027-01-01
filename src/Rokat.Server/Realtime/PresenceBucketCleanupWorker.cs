namespace Rokat.Server.Realtime;

/// <summary>Expires idle per-channel presence rate buckets independently of client traffic.</summary>
public sealed class PresenceBucketCleanupWorker(
    ChannelSubscriptionRegistry subscriptions,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(CleanupInterval, timeProvider ?? TimeProvider.System);
        while (await timer.WaitForNextTickAsync(stoppingToken)) subscriptions.CleanupExpiredPresenceBuckets();
    }
}
