using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using DeviceNotificationMode = Rokat.Domain.Security.DeviceNotificationMode;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Server.Realtime;

/// <summary>Publishes committed text events to connected application clients.</summary>
public interface ITextEventPublisher
{
    Task PublishAsync(ChannelEventDto @event, CancellationToken cancellationToken);

    /// <summary>Resolves recipients before starting concurrent sends to distinct scopes.</summary>
    Task<Func<Task>[]> PrepareAsync(IReadOnlyList<ChannelEventDto> events, CancellationToken ct)
    {
        return Task.FromResult<Func<Task>[]>([.. events.Select(item => (Func<Task>)(() => PublishAsync(item, ct)))]);
    }

    /// <summary>Passes forum recipients separately so an unpersonalized event remains a safe invalidation.</summary>
    Task<Func<Task>[]> PrepareAsync(IReadOnlyList<ChannelEventDto> events,
        IReadOnlyDictionary<Guid, ForumMessageMentionsRecord>? forumEdits, CancellationToken ct) =>
        PrepareAsync(events, ct);
}

/// <summary>Publishes text events through the application SignalR hub.</summary>
public sealed class SignalRTextEventPublisher(
    IHubContext<AppHub> hub,
    ChannelSubscriptionRegistry subscriptions,
    RealtimeAudienceService audience, RokatDbContext? database = null,
    RealtimeConnectionRegistry? realtime = null, TimeProvider? clock = null) : ITextEventPublisher
{
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(1);

    public async Task PublishAsync(ChannelEventDto @event, CancellationToken cancellationToken)
    {
        var send = await PrepareAsync([@event], cancellationToken);
        await send[0]();
    }

    public Task<Func<Task>[]> PrepareAsync(IReadOnlyList<ChannelEventDto> events, CancellationToken ct) =>
        PrepareAsync(events, null, ct);

    public async Task<Func<Task>[]> PrepareAsync(IReadOnlyList<ChannelEventDto> events,
        IReadOnlyDictionary<Guid, ForumMessageMentionsRecord>? forumEdits, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var sends = new Func<Task>[events.Count];
        var registered = events.Any(IsMetadata) ? subscriptions.GetRegisteredConnections() : [];
        var candidates = events.Select(item => IsMetadata(item)
            ? registered : subscriptions.GetSubscribers(item.ScopeId)).ToArray();
        var sessions = candidates.SelectMany(x => x).Select(x => new RealtimeAudienceSession(x.SessionId, x.UserId))
            .Distinct().ToArray();
        var scopes = events.Select(item => item.ScopeId).ToArray();
        var admission = events.Count == 1 || events.All(IsMetadata)
            ? await audience.CheckAsync(sessions, scopes, ct)
            : await audience.CheckSparseAsync(sessions, [.. candidates.SelectMany((group, i) =>
                group.Select(x => (x.UserId, scopes[i])))], ct);

        // Finish scoped database reads before starting concurrent network I/O. Subscription and alert
        // state must only change for events actually attempted within this drain's time budget.
        var delivery = database is not null && realtime is not null &&
            events.Any(item => item.Message is not null && item.NotificationTarget != false)
            ? await ReadDevicesAsync(database, candidates.Where((_, i) => events[i].Message is not null &&
                events[i].NotificationTarget != false).SelectMany(group => group), ct)
            : null;
        for (var i = 0; i < events.Count; i++)
        {
            var index = i;
            var edit = forumEdits?.GetValueOrDefault(events[i].EventId);
            sends[i] = () => SendAsync(events[index], candidates[index], admission, delivery, edit, ct);
        }
        return sends;
    }

    private static bool IsMetadata(ChannelEventDto item) =>
        item.Type is ChannelEventType.ChannelChanged or ChannelEventType.PermissionChanged;

    private async Task SendAsync(ChannelEventDto @event, IReadOnlyList<ChannelSubscriber> candidates,
        RealtimeAudienceAdmission admission, DeviceSnapshot? devices, ForumMessageMentionsRecord? edit,
        CancellationToken cancellationToken)
    {
        var clients = new List<string>();
        HashSet<string>? mentioned = null;
        var invalidations = new List<string>();
        var metadata = IsMetadata(@event);
        foreach (var subscriber in RealtimeAudienceConnections.Current(subscriptions, candidates, admission))
        {
            var permissions = admission.GetPermissions(subscriber.UserId, @event.ScopeId);
            var readable = permissions.Has(Domain.Channels.ChannelPermission.ViewChannel |
                                           (@event.Type == ChannelEventType.ForumChanged
                                               ? Domain.Channels.ChannelPermission.ReadForumHistory
                                               : Domain.Channels.ChannelPermission.None));
            var visible = permissions.Has(Domain.Channels.ChannelPermission.ViewChannel);
            if (metadata && visible) subscriptions.RecordSeen(subscriber.ConnectionId, @event.ScopeId);
            if (@event.Type == ChannelEventType.PermissionChanged && !readable)
            {
                // Read-restricted connections receive an inert invalidation for visible or previously known scopes.
                if (visible || subscriptions.HasSeen(subscriber.ConnectionId, @event.ScopeId))
                    invalidations.Add(subscriber.ConnectionId);
                subscriptions.Unsubscribe(subscriber.ConnectionId, @event.ScopeId);
            }
            else if (metadata ? visible : readable)
            {
                clients.Add(subscriber.ConnectionId);
                if (edit?.Recipients.Contains(subscriber.UserId) == true)
                    (mentioned ??= []).Add(subscriber.ConnectionId);
            }
            else
            {
                subscriptions.Unsubscribe(subscriber.ConnectionId, @event.ScopeId);
            }
        }

        if (invalidations.Count == 0 && clients.Count == 0) return;
        var routes = @event.Message is not null && @event.NotificationTarget != false && clients.Count != 0 &&
            devices is not null && realtime is not null
            ? MessageRoutes(realtime, @event.Message.MessageId, candidates, clients, devices)
            : null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(SendTimeout);
        if (invalidations.Count > 0)
        {
            await hub.Clients.Clients(invalidations).SendAsync(nameof(IAppClient.ChannelEvent),
                @event with { Message = null, Channel = null }, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
        }
        if (edit is not null)
            await Task.WhenAll(clients.GroupBy(id => mentioned?.Contains(id) == true).Select(group =>
                hub.Clients.Clients((string[])[.. group]).SendAsync(nameof(IAppClient.ChannelEvent),
                    @event with
                    {
                        ForumMessageMentions = new ForumMessageMentionsDto(edit.MessageSequence,
                            edit.MessageVersion, group.Key)
                    }, deadline.Token)));
        else if (routes is not null)
            await Task.WhenAll(clients.GroupBy(routes.GetValueOrDefault).Select(group =>
                hub.Clients.Clients((string[])[.. group]).SendAsync(nameof(IAppClient.ChannelEvent),
                    @event with { NotificationTarget = group.Key }, deadline.Token)));
        else if (clients.Count > 0)
            await hub.Clients.Clients(clients).SendAsync(nameof(IAppClient.ChannelEvent), @event, deadline.Token);
        // A transport abort can complete the send; acknowledge only if the deadline did not fire.
        deadline.Token.ThrowIfCancellationRequested();
    }

    private sealed record DeviceSnapshot(ILookup<Guid, ChannelSubscriber> Sessions,
        Dictionary<Guid, (Guid DeviceId, DeviceNotificationMode Mode)> Modes, DateTimeOffset Now);

    private async Task<DeviceSnapshot> ReadDevicesAsync(RokatDbContext db,
        IEnumerable<ChannelSubscriber> candidates, CancellationToken token)
    {
        // A topic may be open on only one device. The parent forum and topic share one message ID.
        var users = candidates.Select(item => item.UserId).ToHashSet();
        var online = subscriptions.GetRegisteredConnections(users);
        var sessions = online.ToLookup(item => item.UserId);
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var modes = new Dictionary<Guid, (Guid DeviceId, DeviceNotificationMode Mode)>();
        foreach (var batch in online.Select(item => item.SessionId).Distinct().Chunk(400))
        {
            var rows = await (from session in db.AuthSessions.AsNoTracking()
                              join device in db.NotificationDevices() on session.DeviceId equals device.Id
                              where Enumerable.Contains(batch, session.Id) && session.UserId == device.UserId &&
                                    session.RevokedAt == null &&
                                    session.AccessExpiresAt > now
                              select new { session.Id, DeviceId = device.Id, device.NotificationMode })
                .ToArrayAsync(token);
            foreach (var row in rows) modes[row.Id] = (row.DeviceId, row.NotificationMode);
        }

        return new DeviceSnapshot(sessions, modes, now);
    }

    private static Dictionary<string, bool> MessageRoutes(RealtimeConnectionRegistry registry, Guid messageId,
        IReadOnlyList<ChannelSubscriber> candidates, IReadOnlyList<string> clients, DeviceSnapshot devices)
    {
        var (sessions, modes, now) = devices;
        var audienceIds = clients.ToHashSet(StringComparer.Ordinal);
        var subscribers = candidates.Where(item => audienceIds.Contains(item.ConnectionId));
        var routes = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var group in subscribers.GroupBy(item => item.UserId))
        {
            var targets = registry.SelectMessageAlerts(messageId, group.Key, (ChannelSubscriber[])[.. sessions[group.Key]], modes, now);
            foreach (var item in group)
                if (modes.TryGetValue(item.SessionId, out var saved))
                    routes[item.ConnectionId] = saved.Mode != DeviceNotificationMode.Disabled &&
                                                targets.Contains(saved.DeviceId);
        }
        return routes;
    }
}
