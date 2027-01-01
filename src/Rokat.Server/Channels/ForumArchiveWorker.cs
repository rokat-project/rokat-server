using Rokat.Application.Channels;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Channels;

/// <summary>Archives inactive forum topics from durable UTC activity timestamps without changing pinned topics.</summary>
public sealed class ForumArchiveWorker(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<ForumArchiveWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<IForumStore>().ArchiveInactiveAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                SafeWorkerFailure.Write(logger, exception, "ForumArchive", LogLevel.Error);
            }
    }
}
