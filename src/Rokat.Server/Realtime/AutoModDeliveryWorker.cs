using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Media;
using Rokat.Domain.Moderation;
using Rokat.Infrastructure.Moderation;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Diagnostics;
using Permission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Realtime;

/// <summary>Delivers bounded moderation work with notification expiry, retry fairness and generation-safe required effects.</summary>
public sealed class AutoModDeliveryWorker(
    IServiceScopeFactory scopes,
    ILogger<AutoModDeliveryWorker> logger,
    StorageCleanupDiagnostics diagnostics)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            try
            {
                diagnostics.Started("moderation-expiry");
                await using var scope = scopes.CreateAsyncScope();
                var services = scope.ServiceProvider;
                var db = services.GetRequiredService<RokatDbContext>();
                var clock = services.GetRequiredService<TimeProvider>();
                var now = clock.GetUtcNow();
                var expired = await AutoModDeliveryQueue.ExpireNotificationsAsync(db, now, stoppingToken);
                diagnostics.Succeeded("moderation-expiry", expired);
                diagnostics.Started("moderation-delivery");
                var failed = false;
                var removed = 0;
                var deliveries = await db.AutoModDeliveries.AsNoTracking()
                    .Where(x => x.CompletedAt == null && x.NextAttemptAt <= now)
                    .OrderBy(x => x.NextAttemptAt).ThenBy(x => x.CreatedAt).ThenBy(x => x.Id)
                    .Take(50).ToArrayAsync(stoppingToken);
                foreach (var delivery in deliveries)
                    try
                    {
                        // Network and media work never hold a database writer or the profile mutation lock.
                        await DeliverAsync(services, db, delivery, clock, stoppingToken);
                        if (await AutoModDeliveryQueue.CompleteAsync(db, delivery.Id, delivery.UserId,
                                delivery.Generation, clock.GetUtcNow(), stoppingToken))
                            removed++;
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        failed = true;
                        var seconds = delivery.Attempts >= 9 ? 300 : Math.Min(300, 1 << delivery.Attempts);
                        var retryAt = clock.GetUtcNow().AddSeconds(seconds);
                        await AutoModDeliveryQueue.DeferAsync(db, delivery.Id, delivery.UserId,
                            delivery.Generation, retryAt, stoppingToken);
                        SafeWorkerFailure.Write(logger, exception, "AutoModDelivery",
                            failureCode: "AutoModDeliveryDeferred",
                            context: new SafeWorkerFailureContext
                            {
                                DeliveryId = delivery.Id,
                                DeliveryKind = delivery.Kind,
                                Attempt = delivery.Attempts + 1,
                                RetryAt = retryAt
                            });
                    }

                diagnostics.Succeeded("moderation-delivery", removed);
                if (failed) diagnostics.Failed("moderation-delivery", "ModerationDeliveryFailed");
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                diagnostics.Failed("moderation-expiry", "ModerationQueueFailed");
                // Only the exception type is diagnostic; content and matches never enter structured logs.
                SafeWorkerFailure.Write(logger, exception, "AutoModQueue",
                    failureCode: "AutoModQueueFailed");
            }
    }

    private static async Task DeliverAsync(IServiceProvider services, RokatDbContext db, AutoModDelivery delivery,
        TimeProvider clock, CancellationToken ct)
    {
        if (delivery is { Kind: "Event", EventId: { } eventId })
            await EfAutoModAlertPublisher.PublishAsync(db, eventId, clock, ct);
        if (delivery.Kind == "Timeout")
            await services.GetRequiredService<IMediaSessionStore>().ReconcileAsync(ct);
        await NotifyAsync(services, db, delivery, clock, ct);
    }

    /// <summary>Reads fresh recipients and timeout state between transport sends.</summary>
    internal static async Task NotifyAsync(IServiceProvider services, RokatDbContext db, AutoModDelivery delivery,
        TimeProvider clock, CancellationToken ct)
    {
        var authorization = services.GetRequiredService<IChannelAuthorizationStore>();
        var connections = services.GetRequiredService<ChannelSubscriptionRegistry>().GetRegisteredConnections();
        var hub = services.GetRequiredService<IHubContext<AppHub>>();
        // Coalesce one user's connections only until the next transport await. A slow recipient must not
        // keep another user's old session, permissions or timeout snapshot alive for a later send.
        foreach (var userConnections in connections.GroupBy(connection => connection.UserId))
            foreach (var batch in userConnections.Chunk(128))
            {
                var sessionIds = batch.Select(connection => connection.SessionId).Distinct().ToArray();
                var sessions = await db.AuthSessions.AsNoTracking().Where(session =>
                        session.UserId == userConnections.Key && Enumerable.Contains(sessionIds, session.Id))
                    .ToArrayAsync(ct);
                var now = clock.GetUtcNow();
                var usableSessions = sessions.Where(session => session.IsUsable(now))
                    .Select(session => session.Id).ToHashSet();
                var recipients = batch.Where(connection => usableSessions.Contains(connection.SessionId))
                    .Select(connection => connection.ConnectionId).ToArray();
                if (recipients.Length == 0) continue;
                var permissions = await authorization.GetServerPermissionsAsync(userConnections.Key, ct);
                var allowed = delivery.Kind == "Timeout"
                    ? userConnections.Key == delivery.UserId || (permissions & Permission.ModerateMembers) != 0
                    : (permissions & Permission.ManageAutoMod) != 0;
                if (!allowed) continue;
                if (delivery.Kind == "Timeout")
                {
                    var timeout = await db.MemberTimeouts.AsNoTracking().SingleOrDefaultAsync(x =>
                        x.UserId == delivery.UserId, ct);
                    await hub.Clients.Clients(recipients).SendAsync("MemberTimeoutChanged",
                        EfAutoModStore.MapTimeout(delivery.UserId, timeout, now), ct);
                }
                else
                {
                    await hub.Clients.Clients(recipients).SendAsync("AutoModChanged", new
                    {
                        EventId = delivery.Id,
                        delivery.Kind,
                        RelatedId = delivery.EventId,
                        delivery.UserId,
                        ScopeId = Guid.Empty,
                        Sequence = delivery.CreatedAt.UtcTicks,
                        Version = 1L
                    }, ct);
                }
            }
    }
}
