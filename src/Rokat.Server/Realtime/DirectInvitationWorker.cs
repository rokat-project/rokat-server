using Microsoft.AspNetCore.SignalR;
using Rokat.Server.Diagnostics;

namespace Rokat.Server.Realtime;

/// <summary>Closes unanswered invitations once and removes short-lived decisions after the retry window.</summary>
public sealed class DirectInvitationWorker(DirectInvitationRegistry invitations, DirectMessageWatcherRegistry watchers,
    DeviceSyncWindows syncWindows,
    IHubContext<DirectMessagesHub> hub, TimeProvider clock, ILogger<DirectInvitationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            syncWindows.Expire();
            foreach (var update in invitations.Expire())
            {
                try
                {
                    await DirectMessagesHub.NotifyDecisionAsync(
                        hub.Clients.Clients(watchers.Connections(update.Participants)), update.Notice, stoppingToken);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    SafeWorkerFailure.Write(logger, exception, "DirectInvitationExpiry");
                }
            }
        }
    }
}
