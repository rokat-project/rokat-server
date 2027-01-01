using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Security;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Server.Realtime;

/// <summary>Expires game leases after disconnect, revoked membership or presence loss and retries invalidations.</summary>
public sealed class GameActivityWorker(
    GameActivityRegistry activities,
    ProfileActivityRegistry profileActivity,
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<GameActivityWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var leases = activities.CaptureLeases();
                if (leases.Count > 0)
                {
                    var audience = scope.ServiceProvider.GetRequiredService<RealtimeAudienceService>();
                    var admission = await audience.CheckAsync(
                        (RealtimeAudienceSession[])[.. leases.Select(x => new RealtimeAudienceSession(x.SessionId, x.UserId))], [],
                        stoppingToken);
                    var database = scope.ServiceProvider.GetRequiredService<RokatDbContext>();
                    var now = clock.GetUtcNow();
                    var cutoff = now - PresenceConstants.OnlineTimeToLive;
                    var ids = leases.Select(x => x.UserId).Distinct().ToArray();
                    var liveIds = ids.Where(userId => profileActivity.HasFreshObservation(userId, now)).ToArray();
                    var active = (await database.Users.AsNoTracking().Where(x => Enumerable.Contains(ids, x.Id) &&
                            ((x.LastSeenAt > cutoff && x.LastSeenAt <= now) || Enumerable.Contains(liveIds, x.Id)) &&
                            database.ProfileCredentials.Any(p => p.UserId == x.Id)).Select(x => x.Id)
                        .ToArrayAsync(stoppingToken)).ToHashSet();
                    activities.Expire(leases.Where(x =>
                            active.Contains(x.UserId) &&
                            admission.UsableSessions.Contains(new RealtimeAudienceSession(x.SessionId, x.UserId)))
                        .Select(x => x.ConnectionId).ToHashSet(StringComparer.Ordinal), leases);
                }

                var publisher = scope.ServiceProvider.GetRequiredService<ProfilePresencePublisher>();
                foreach (var change in activities.PendingChanges())
                {
                    await publisher.PublishAsync(change, stoppingToken);
                    activities.Acknowledge(change);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Diagnostics.SafeWorkerFailure.Write(logger, exception, "GameActivityPresence");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
