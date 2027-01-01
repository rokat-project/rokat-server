using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Bots;
using Rokat.Application.Channels;
using Rokat.Infrastructure.Bots;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Diagnostics;
using Rokat.Server.Realtime;
using Permission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Bots;

/// <summary>Expires command deadlines and socket leases and publishes committed interaction changes to human clients.</summary>
public sealed class BotRuntimeWorker(
    IServiceScopeFactory scopes,
    BotRuntimeConnections connections,
    IHubContext<AppHub> humans,
    ChannelSubscriptionRegistry humanConnections,
    TimeProvider clock,
    ILogger<BotRuntimeWorker> logger,
    BotUpdateSignal updates,
    BotEphemeralTypingState typing) : BackgroundService
{
    private long _revision = -1;

    private (DateTimeOffset CreatedAt, long Sequence, Guid EventId)? _afterFailure;
    private DateTimeOffset? _retryAt;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        return Task.WhenAll(RunAsync(ExpireLeasesAsync, stoppingToken), RunAsync(MaintainAsync, stoppingToken),
            RunAsync(NotifyHumansAsync, stoppingToken));
    }

    private async Task RunAsync(Func<CancellationToken, Task> tick, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500), clock);
        while (await timer.WaitForNextTickAsync(ct))
            try
            {
                await tick(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                SafeWorkerFailure.Write(logger, exception, "bot-runtime");
            }
    }

    private Task ExpireLeasesAsync(CancellationToken ct)
    {
        typing.Prune();
        var leases = new List<(string Id, string Token, DateTimeOffset ExpiresAt)>();
        connections.AppendLeaseSnapshotsTo(leases);
        foreach (var connection in leases)
        {
            var now = clock.GetUtcNow();
            if (connection.ExpiresAt <= now)
                connections.TerminateIfExpired(connection.Id, connection.Token, now);
        }
        return Task.CompletedTask;
    }

    private async Task MaintainAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IBotInteractionService>().ExpirePendingAsync(ct);
    }

    internal async Task NotifyHumansAsync(CancellationToken ct)
    {
        var revision = updates.Revision;
        var retry = clock.GetUtcNow() >= _retryAt;
        if (_revision == revision && !retry) return;
        if (retry)
        {
            _revision = -1;
            _afterFailure = null;
            _retryAt = null;
        }
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<RokatDbContext>();
        var now = clock.GetUtcNow();
        var pending = db.BotInteractionEvents.AsNoTracking().Where(x => x.NotifiedAt == null && x.ExpiresAt > now);
        if (_afterFailure is { } last)
            pending = pending.Where(x => x.CreatedAt > last.CreatedAt ||
                x.CreatedAt == last.CreatedAt && (x.Sequence > last.Sequence ||
                    x.Sequence == last.Sequence && x.EventId.CompareTo(last.EventId) > 0));
        var rows = await pending.OrderBy(x => x.CreatedAt).ThenBy(x => x.Sequence).ThenBy(x => x.EventId)
            .Select(x => new { x.EventId, x.CreatedAt, x.Sequence, x.UserId, x.ChannelId, x.InteractionId })
            .Take(100).ToArrayAsync(ct);
        var registered = humanConnections.GetRegisteredConnections();
        var delivered = new List<Guid>(rows.Length);
        foreach (var row in rows)
            try
            {
                // The event is committed. Wait for its volatile result to be published before invalidating clients.
                var temporary = services.GetRequiredService<BotPrivateMessageStore>();
                await temporary.Mutation.WaitAsync(ct);
                temporary.Mutation.Release();
                var candidates = registered.Where(x => x.UserId == row.UserId).ToArray();
                if (candidates.Length > 0)
                {
                    var admission = await services.GetRequiredService<RealtimeAudienceService>().CheckAsync(
                        (RealtimeAudienceSession[])[.. candidates.Select(x => new RealtimeAudienceSession(x.SessionId, x.UserId))],
                        [row.ChannelId], ct);
                    var recipients = candidates.Where(x =>
                            admission.UsableSessions.Contains(new RealtimeAudienceSession(x.SessionId, x.UserId)) &&
                            admission.GetPermissions(x.UserId, row.ChannelId).Has(Permission.ViewChannel))
                        .Select(x => x.ConnectionId).ToArray();
                    if (recipients.Length > 0)
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        deadline.CancelAfter(TimeSpan.FromSeconds(5));
                        await humans.Clients.Clients(recipients).SendAsync("BotInteractionChanged",
                            new { interactionId = row.InteractionId }, deadline.Token);
                        deadline.Token.ThrowIfCancellationRequested();
                    }
                }

                delivered.Add(row.EventId);
            }

            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                SafeWorkerFailure.Write(logger, exception, "bot-interaction-delivery");
            }

        // A concurrent cleanup can retire an expired row without invalidating other acknowledgements.
        if (delivered.Count > 0)
            await db.BotInteractionEvents.Where(x => delivered.Contains(x.EventId) && x.NotifiedAt == null)
                .ExecuteUpdateAsync(update => update.SetProperty(x => x.NotifiedAt, now), ct);

        // Keep scanning past a failed event, but never postpone its retry because more traffic arrived.
        if (delivered.Count < rows.Length) _retryAt ??= clock.GetUtcNow().AddSeconds(5);
        if (_retryAt.HasValue && rows.Length != 0)
            _afterFailure = (rows[^1].CreatedAt, rows[^1].Sequence, rows[^1].EventId);
        _revision = rows.Length == 100 ? -1 : revision;
    }
}

/// <summary>Registers the private command lifecycle and bot-only socket transport as one runtime feature.</summary>
public static class BotRuntimeRegistration
{
    public static IServiceCollection AddRokatBotRuntime(this IServiceCollection services)
    {
        services.AddSingleton(BotPrivateMessageStore.Shared);
        services.AddSingleton<BotRuntimeConnections>();
        services.AddSingleton<BotHubRequestDispatcher>();
        services.AddSingleton<IBotOnlinePresence>(provider => provider.GetRequiredService<BotRuntimeConnections>());
        services.AddScoped<IBotInteractionService, EfBotInteractionService>();
        services.AddSingleton<BotMaintenanceSchedule>();
        services.AddHostedService<BotRuntimeWorker>();
        return services;
    }
}
