using Rokat.Sfu.Rooms;

namespace Rokat.Sfu.Hosting;

/// <summary>Starts and stops the native Pion transport with the ASP.NET host.</summary>
internal sealed class SfuLifetimeService(SfuRoom room, IHostApplicationLifetime applicationLifetime,
    ILogger<SfuLifetimeService> logger) : IHostedService
{
    private Task? _healthMonitor;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!room.IsReady)
            throw new InvalidOperationException("The Pion packet reader is not running.");

        _healthMonitor = MonitorNativeReaderAsync(applicationLifetime.ApplicationStopping);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_healthMonitor is not null)
                await _healthMonitor.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await room.DisposeAsync().AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task MonitorNativeReaderAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                if (room.IsReady) continue;
                logger.LogCritical(room.NativeReaderFailure,
                    "The Pion packet reader stopped unexpectedly; stopping the SFU host.");
                Environment.ExitCode = 1;
                applicationLifetime.StopApplication();
                return;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
