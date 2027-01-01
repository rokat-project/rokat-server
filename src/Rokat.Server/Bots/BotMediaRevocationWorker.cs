using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Rokat.Application.Media;
using Rokat.Infrastructure.Media;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Bots;

/// <summary>Removes retired bot participants with independent database scopes so an SFU outage cannot block lease checks.</summary>
public sealed class BotMediaRevocationWorker(
    IServiceScopeFactory scopes,
    BotMediaRevocationQueue queue,
    ILogger<BotMediaRevocationWorker>? logger = null)
    : BackgroundService
{
    private static readonly long FailureLogInterval = Stopwatch.Frequency * 60;
    private readonly ILogger<BotMediaRevocationWorker> _logger =
        logger ?? NullLogger<BotMediaRevocationWorker>.Instance;
    private long _nextFailureLogAt;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        return Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RunAsync(stoppingToken)));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        await foreach (var admissionId in queue.ReadAsync(ct))
        {
            var retry = false;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IBotMediaAdmissionGuard>()
                    .ConfirmBotRevocationAsync(admissionId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                LogFailureWhenDue(exception, admissionId);
                await Task.Delay(TimeSpan.FromSeconds(1 + Random.Shared.NextDouble()), ct);
                retry = true;
            }
            finally
            {
                queue.Complete(admissionId);
            }

            if (retry) queue.Schedule(admissionId);
        }
    }

    private void LogFailureWhenDue(Exception exception, Guid admissionId)
    {
        var now = Stopwatch.GetTimestamp();
        while (true)
        {
            var next = Volatile.Read(ref _nextFailureLogAt);
            if (now < next) return;
            if (Interlocked.CompareExchange(ref _nextFailureLogAt, now + FailureLogInterval, next) == next) break;
        }

        SafeWorkerFailure.Write(_logger, exception, "BotMediaRevocation",
            failureCode: "BotMediaRevocationDeferred",
            context: new SafeWorkerFailureContext(AdmissionId: admissionId));
    }
}
