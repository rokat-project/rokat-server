using Rokat.Application.Network;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Network;

/// <summary>Reclaims expired Network payloads in small transactions even when participation is paused.</summary>
internal sealed class NetworkExpiryWorker(IServiceScopeFactory scopes, ILogger<NetworkExpiryWorker> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var clock = timeProvider ?? TimeProvider.System;
        const int batchSize = 100;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<INetworkStore>();
                if (await store.PurgeExpiredProfilesAsync(clock.GetUtcNow(), batchSize, stoppingToken) == batchSize)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), clock, stoppingToken);
                    continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                SafeWorkerFailure.Write(logger, error, "NetworkExpiry", failureCode: "NetworkExpiryFailed");
            }

            await Task.Delay(TimeSpan.FromMinutes(10), clock, stoppingToken);
        }
    }
}
