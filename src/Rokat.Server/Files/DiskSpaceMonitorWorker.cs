namespace Rokat.Server.Files;

/// <summary>Warns when the configured free-disk threshold blocks uploads and reports recovery once.</summary>
public sealed class DiskSpaceMonitorWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<DiskSpaceMonitorWorker> logger,
    TimeProvider timeProvider) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), timeProvider);
        var blocked = false;
        string? volumeFailure = null;
        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var status = await scope.ServiceProvider.GetRequiredService<DiskSpaceAdmission>()
                    .ReadAsync(stoppingToken);
                if (status.TotalBytes is null && status.VolumeFailureCode is { } failureCode && failureCode != volumeFailure)
                    logger.LogWarning("Storage volume capacity unavailable. Operation={Operation} FailureCode={FailureCode}",
                        "DiskSpaceMonitor", failureCode);
                else if (status.TotalBytes is not null && volumeFailure is not null && logger.IsEnabled(LogLevel.Information))
                    logger.LogInformation("Storage volume capacity is available again. Operation={Operation}",
                        "DiskSpaceMonitor");
                volumeFailure = status.TotalBytes is null ? status.VolumeFailureCode ?? "Unknown" : null;
                switch (blocked, status.UploadsBlocked)
                {
                    case (false, true):
                        logger.LogWarning(
                            "New uploads paused: disk has {AvailableBytes} of {TotalBytes} bytes free, below {MinimumFreePercent}%",
                            status.AvailableBytes, status.TotalBytes, status.MinimumFreePercent);
                        break;
                    case (true, false) when status.TotalBytes is not null:
                        if (logger.IsEnabled(LogLevel.Information))
                            logger.LogInformation("New uploads resumed: disk has {AvailableBytes} of {TotalBytes} bytes free",
                                status.AvailableBytes, status.TotalBytes);
                        break;
                }
                if (status.TotalBytes is not null) blocked = status.UploadsBlocked;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Diagnostics.SafeWorkerFailure.Write(logger, exception, "DiskSpaceMonitor");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
