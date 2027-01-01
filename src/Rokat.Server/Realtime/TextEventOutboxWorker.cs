using Rokat.Application.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Server.Realtime;

/// <summary>Continuously dispatches durable text events from scoped application services.</summary>
public sealed class TextEventOutboxWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<TextEventOutboxWorker> logger,
    TextEventOutboxSignal signal) : BackgroundService
{
    private readonly TextEventOutboxCursor _cursor = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var budgetReached = false;
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var dispatcher = scope.ServiceProvider.GetRequiredService<TextEventOutboxDispatcher>();
                budgetReached = await dispatcher.DispatchDrainAsync(_cursor, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                Diagnostics.SafeWorkerFailure.Write(logger, exception, "TextEventOutbox", LogLevel.Error);
            }

            if (budgetReached)
            {
                await Task.Yield();
                continue;
            }

            try
            {
                // Committed writes wake delivery immediately; polling still discovers retries and externally written rows.
                await signal.WaitAsync(TimeSpan.FromSeconds(1), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
