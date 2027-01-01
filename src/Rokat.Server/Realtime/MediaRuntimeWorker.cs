using Rokat.Application.Media;
using Rokat.Server.Media.Sfu;

namespace Rokat.Server.Realtime;

/// <summary>Reconciles process-local rooms and validates current participant sources against server admission.</summary>
public sealed class MediaRuntimeWorker(
    IServiceScopeFactory scopeFactory,
    MediaOptions options,
    SfuGatewayOptions sfu,
    ILogger<MediaRuntimeWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!sfu.Enabled || !options.Enabled && string.IsNullOrWhiteSpace(options.ApiSecret)) return;
        var failed = false;
        var failures = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<MediaRuntimeReconciler>()
                    .RunOnceAsync(!options.Enabled, stoppingToken);
                if (failed) logger.LogInformation("Media reconciliation recovered");
                failed = false;
                failures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                if (!failed) Diagnostics.SafeWorkerFailure.Write(logger, exception, "MediaReconciliation");
                failed = true;
                failures = Math.Min(failures + 1, 5);
            }

            if (failures > 0)
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, failures))), stoppingToken);
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
