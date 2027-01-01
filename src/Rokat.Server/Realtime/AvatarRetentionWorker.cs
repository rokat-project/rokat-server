using Rokat.Application.Security;
using Rokat.Server.Configuration;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Realtime;

/// <summary>Removes inactive profile images without removing local profiles or exposing storage paths in logs.</summary>
public sealed class AvatarRetentionWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<AvatarRetentionWorker> logger,
    TimeProvider timeProvider,
    FileStorageOptions options,
    StorageCleanupDiagnostics diagnostics) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), timeProvider);
        do
        {
            try
            {
                await CleanupAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                diagnostics.Failed("profiles", "ProfileCleanupFailed");
                SafeWorkerFailure.Write(logger, exception, "AvatarRetention");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private DateTimeOffset? _nextOrphanCleanup;

    internal async Task CleanupAsync(CancellationToken stoppingToken)
    {
        diagnostics.Started("profiles");
        await using var scope = scopeFactory.CreateAsyncScope();
        var profiles = scope.ServiceProvider.GetRequiredService<IProfileStore>();
        var removed = await profiles.PurgeInactiveAsync(stoppingToken);
        var now = timeProvider.GetUtcNow();
        if (_nextOrphanCleanup is null || now >= _nextOrphanCleanup)
        {
            await profiles.PurgeOrphanFilesAsync(stoppingToken);
            _nextOrphanCleanup = now.AddMinutes(options.TemporaryCleanupIntervalMinutes);
        }

        diagnostics.Succeeded("profiles", removed);
    }
}
