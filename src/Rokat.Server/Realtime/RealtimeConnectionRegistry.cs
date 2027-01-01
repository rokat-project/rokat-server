using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Rokat.Infrastructure.Persistence;
using Rokat.Application.Security;
using Rokat.Contracts;
using ContractDeviceNotificationMode = Rokat.Contracts.Realtime.DeviceNotificationMode;

namespace Rokat.Server.Realtime;

/// <summary>Bridges durable session revocation to live SignalR connections and subscription cleanup.</summary>
public sealed class RealtimeConnectionRegistry(
    ChannelSubscriptionRegistry subscriptions,
    IHubContext<AppHub> hub) : IRealtimeConnectionRegistry
{
    public bool IsSessionConnected(Guid sessionId)
    {
        lock (_gate) return _connectionsBySession.ContainsKey(sessionId);
    }
    private static readonly TimeSpan RevocationNoticeTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ModerationNoticeTimeout = TimeSpan.FromSeconds(2);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Connection> _connections = [];
    // One login can own both application and private-message sockets. Keep the ids here
    // so input updates only have to replace the connection record in one place.
    private readonly Dictionary<Guid, List<string>> _connectionsBySession = [];
    private long _routingRevision;
    private readonly Queue<(Guid Message, Guid User)> _alertOrder = new();
    private readonly Dictionary<(Guid Message, Guid User), IReadOnlySet<Guid>> _recentAlerts = [];

    /// <summary>Shares the same device selection across topic, forum and retried publications of a message.</summary>
    internal IReadOnlySet<Guid> SelectMessageAlerts(Guid messageId, Guid userId,
        IReadOnlyList<ChannelSubscriber> sessions,
        IReadOnlyDictionary<Guid, (Guid DeviceId, Rokat.Domain.Security.DeviceNotificationMode Mode)> modes,
        DateTimeOffset now)
    {
        lock (_gate)
        {
            var key = (messageId, userId);
            if (_recentAlerts.TryGetValue(key, out var saved)) return saved;
            var eligible = new List<(Guid DeviceId, Domain.Security.DeviceNotificationMode Mode)>(sessions.Count);
            Connection? active = null;
            foreach (var session in sessions)
            {
                if (session.UserId != userId || !modes.TryGetValue(session.SessionId, out var policy) ||
                    policy.Mode == Domain.Security.DeviceNotificationMode.Disabled ||
                    !_connections.TryGetValue(session.ConnectionId, out var live) ||
                    live.UserId != userId || live.SessionId != session.SessionId || live.DeviceId != policy.DeviceId)
                    continue;
                eligible.Add(policy);
                if (HasMoreRecentInput(live, active, now)) active = live;
            }

            var targets = new HashSet<Guid>();
            foreach (var policy in eligible)
                if (Domain.Security.UserDevice.AllowsMessageAlert(policy.Mode, policy.DeviceId, active?.DeviceId))
                    targets.Add(policy.DeviceId);
            _recentAlerts.Add(key, targets);
            _alertOrder.Enqueue(key);
            if (_alertOrder.Count > 16384) _recentAlerts.Remove(_alertOrder.Dequeue());
            return targets;
        }
    }

    public void Register(string connectionId, Guid userId, Guid sessionId, Action abort) =>
        Register(connectionId, userId, sessionId, abort, null);

    internal void Register(string connectionId, Guid userId, Guid sessionId, Action abort, Guid? deviceId)
    {
        lock (_gate)
        {
            subscriptions.Register(connectionId, userId, sessionId);
            RemoveConnectionCore(connectionId);
            if (!_connectionsBySession.TryGetValue(sessionId, out var sockets))
                _connectionsBySession.Add(sessionId, sockets = new List<string>(2));
            sockets.Add(connectionId);
            _connections[connectionId] = new Connection(userId, sessionId, abort, deviceId);
        }
    }

    private void RemoveConnectionCore(string connectionId)
    {
        if (!_connections.Remove(connectionId, out var previous)) return;
        var sockets = _connectionsBySession[previous.SessionId];
        sockets.Remove(connectionId);
        if (sockets.Count == 0) _connectionsBySession.Remove(previous.SessionId);
    }

    /// <summary>Enumerates a session snapshot's current sockets while the registry lock is held.</summary>
    private IEnumerable<(string Id, Connection Value)> SessionConnectionsCore(IEnumerable<Guid> sessionIds)
    {
        foreach (var sessionId in sessionIds)
            if (_connectionsBySession.TryGetValue(sessionId, out var sockets))
                foreach (var id in sockets)
                    yield return (id, _connections[id]);
    }

    public IReadOnlySet<Guid> GetConnectedSessionIds(Guid userId)
    {
        lock (_gate)
            return _connections.Values.Where(connection => connection.UserId == userId)
                .Select(connection => connection.SessionId).ToHashSet();
    }

    /// <summary>Keeps input evidence on the live application socket, independently of profile presence.</summary>
    internal bool ReportInteraction(string connectionId, SessionPrincipal principal, DateTimeOffset? interactedAt,
        DateTimeOffset validUntil)
    {
        lock (_gate)
        {
            if (!_connections.TryGetValue(connectionId, out var current) ||
                current.SessionId != principal.SessionId || current.UserId != principal.UserId ||
                principal.DeviceId is not { } deviceId) return false;
            // Tiny transport jitter between consecutive reports of the same input must not switch devices.
            if (current.InteractedAt is { } previous && interactedAt is { } next &&
                (next - previous).Duration() < TimeSpan.FromSeconds(1)) interactedAt = previous;
            _connections[connectionId] = current with
            {
                DeviceId = deviceId,
                InteractedAt = interactedAt,
                ValidUntil = validUntil
            };
            return current.InteractedAt != interactedAt;
        }
    }

    public Guid? ActiveNotificationDevice(Guid userId, IReadOnlySet<Guid> eligibleSessions, DateTimeOffset now)
    {
        lock (_gate)
        {
            Connection? active = null;
            foreach (var (_, live) in SessionConnectionsCore(eligibleSessions))
                if (live.UserId == userId && HasMoreRecentInput(live, active, now)) active = live;
            return active?.DeviceId;
        }
    }

    // Break equal timestamps by the lowest device id on both the settings and message paths.
    private static bool HasMoreRecentInput(Connection candidate, Connection? active, DateTimeOffset now) =>
        candidate.InteractedAt is { } at && candidate.ValidUntil > now &&
        (active is null || at > active.InteractedAt ||
         at == active.InteractedAt && Nullable.Compare(candidate.DeviceId, active.DeviceId) < 0);

    /// <summary>Invalidates only the other live clients of this profile. HTTP supplies the durable snapshot.</summary>
    public Task NotifyProfileSettingsAsync(SessionPrincipal actor, ProfileSettingsChangedNotice notice) =>
        NotifyProfileSettingsAsync(actor.UserId, actor.SessionId, notice);

    /// <summary>Device management can change the list on the requesting session as well.</summary>
    public Task NotifyDeviceListChangedAsync(Guid userId) =>
        NotifyProfileSettingsAsync(userId, Guid.Empty, new ProfileSettingsChangedNotice(RoutingChanged: true));

    private async Task NotifyProfileSettingsAsync(Guid userId, Guid exceptSession, ProfileSettingsChangedNotice notice)
    {
        string[] targets;
        lock (_gate)
            targets = [.. _connections.Where(item => item.Value.UserId == userId &&
                                                       item.Value.SessionId != exceptSession)
                .Select(item => item.Key)];
        if (targets.Length == 0) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await hub.Clients.Clients(targets).SendAsync(nameof(IAppClient.ProfileSettingsChanged), notice, timeout.Token);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Serilog.Log.Debug("Profile settings notice failed. ErrorType={ErrorType}", error.GetType().Name);
        }
    }

    /// <summary>Builds a single policy snapshot for live sessions, excluding revoked or expired credentials.</summary>
    internal async Task NotifyDeviceRoutingAsync(Guid userId, RokatDbContext database, DateTimeOffset now,
        bool settingsChanged = false)
    {
        // Allocate before the asynchronous query. A delayed old query cannot supersede a later decision.
        var revision = Interlocked.Increment(ref _routingRevision);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            var sessions = await (from session in database.AuthSessions.AsNoTracking()
                                  join device in database.NotificationDevices() on session.DeviceId equals device.Id
                                  where session.UserId == userId && device.UserId == userId &&
                                        session.RevokedAt == null &&
                                        session.AccessExpiresAt > now
                                  select new RoutingSession(session.Id, device.Id,
                                      (ContractDeviceNotificationMode)(int)device.NotificationMode))
                .ToArrayAsync(deadline.Token);
            await SendDeviceRoutingAsync(userId, sessions, now, revision, deadline.Token, settingsChanged);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The profile write has already committed. A subsequent heartbeat repairs a missed snapshot.
            Serilog.Log.Debug("Device routing snapshot failed. ErrorType={ErrorType}", error.GetType().Name);
        }
    }

    internal sealed record RoutingSession(Guid SessionId, Guid DeviceId, ContractDeviceNotificationMode Mode);

    internal Task SendDeviceRoutingAsync(Guid userId, IReadOnlyList<RoutingSession> sessions, DateTimeOffset now,
        long revision, CancellationToken token, bool settingsChanged = false)
    {
        var modes = sessions.ToDictionary(item => item.SessionId);
        var eligible = sessions.Where(item => item.Mode != ContractDeviceNotificationMode.Disabled)
            .Select(item => item.SessionId).ToHashSet();
        Guid? active;
        (string Id, RoutingSession Session)[] targets;
        lock (_gate)
        {
            active = ActiveNotificationDevice(userId, eligible, now);
            targets = [.. SessionConnectionsCore(modes.Keys).Where(item => item.Value.UserId == userId &&
                    modes[item.Value.SessionId].DeviceId == item.Value.DeviceId)
                .Select(item => (item.Id, modes[item.Value.SessionId]))];
        }

        return Task.WhenAll(targets.GroupBy(item => item.Session.DeviceId).Select(group =>
        {
            var routing = new DeviceRoutingDto(group.Key, active, group.First().Session.Mode, revision);
            return hub.Clients.Clients((string[])[.. group.Select(item => item.Id)]).SendAsync(
                nameof(IAppClient.ProfileSettingsChanged), new ProfileSettingsChangedNotice(RoutingChanged: settingsChanged,
                    Routing: routing), token);
        }));
    }

    public Task NotifyModerationAsync(Guid userId, MemberModerationNotice notice,
        CancellationToken cancellationToken = default)
    {
        string[] connectionIds;
        lock (_gate)
            connectionIds = [.. _connections.Where(connection => connection.Value.UserId == userId)
                .Select(connection => connection.Key)];
        return SendModerationNoticeAsync(connectionIds, notice, cancellationToken);
    }

    public Task NotifyModerationSessionsAsync(IReadOnlyCollection<Guid> sessionIds, MemberModerationNotice notice,
        CancellationToken cancellationToken = default)
    {
        if (sessionIds.Count == 0) return Task.CompletedTask;
        var selectedSessions = sessionIds.ToHashSet();
        string[] connectionIds;
        lock (_gate)
            connectionIds = [.. SessionConnectionsCore(selectedSessions).Select(connection => connection.Id)];
        return SendModerationNoticeAsync(connectionIds, notice, cancellationToken);
    }

    private async Task SendModerationNoticeAsync(string[] connectionIds, MemberModerationNotice notice,
        CancellationToken cancellationToken)
    {
        if (connectionIds.Length == 0 || cancellationToken.IsCancellationRequested) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ModerationNoticeTimeout);
        Task? delivery = null;
        try
        {
            delivery = hub.Clients.Clients(connectionIds)
                .SendAsync(nameof(IAppClient.MemberModerationNoticeReceived), notice, deadline.Token);
            await delivery.WaitAsync(ModerationNoticeTimeout, cancellationToken);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Serilog.Log.Debug(
                "Member moderation notice could not be delivered. ErrorType={ErrorType}",
                exception.GetType().Name);
        }
        finally
        {
            try
            {
                await deadline.CancelAsync();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Serilog.Log.Debug("Member moderation notice cancellation failed. ErrorType={ErrorType}",
                    exception.GetType().Name);
            }

            if (delivery is { IsCompleted: false })
                _ = delivery.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
        }
    }

    public void Remove(string connectionId)
    {
        lock (_gate)
        {
            RemoveConnectionCore(connectionId);
            subscriptions.Remove(connectionId);
        }
    }

    public async Task DisconnectSessionAsync(Guid sessionId, string reason,
        CancellationToken cancellationToken = default)
    {
        ConnectionTarget[] connections;
        lock (_gate)
        {
            if (!_connectionsBySession.Remove(sessionId, out var sockets)) return;
            connections = [.. sockets.Select(id => new ConnectionTarget(id, _connections[id].Abort))];
            foreach (var id in sockets) _connections.Remove(id);
        }

        var ids = connections.Select(x => x.ConnectionId).ToArray();
        using var notice = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        notice.CancelAfter(RevocationNoticeTimeout);
        Task? delivery = null;
        try
        {
            delivery = hub.Clients.Clients(ids).SendAsync("SessionRevoked", new { reason }, notice.Token);
            await delivery.WaitAsync(RevocationNoticeTimeout, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Serilog.Log.Debug("Revocation notice could not be delivered; aborting the transport. ErrorType={ErrorType}",
                exception.GetType().Name);
        }
        finally
        {
            try
            {
                await notice.CancelAsync();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                Serilog.Log.Debug("Revocation notice cancellation failed. ErrorType={ErrorType}",
                    exception.GetType().Name);
            }

            if (delivery is { IsCompleted: false })
                _ = delivery.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);

            var abortFailures = 0;
            Exception? firstAbortFailure = null;
            foreach (var connection in connections)
            {
                // The notice can finish after the registry has already reassigned this id.
                lock (_gate)
                    if (!_connections.ContainsKey(connection.ConnectionId))
                        subscriptions.Remove(connection.ConnectionId);
                try
                {
                    connection.Abort();
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    abortFailures++;
                    firstAbortFailure ??= exception;
                }
            }

            if (firstAbortFailure is not null)
                Serilog.Log.Warning(
                    "Revoked SignalR connections could not all be aborted. Operation={Operation} FailureCode={FailureCode} FailedConnections={FailedConnections} AttemptedConnections={AttemptedConnections} ErrorType={ErrorType}",
                    "SessionRevocation", "ConnectionAbortFailed", abortFailures, connections.Length,
                    firstAbortFailure.GetType().Name);
        }
    }

    private sealed record Connection(Guid UserId, Guid SessionId, Action Abort, Guid? DeviceId = null,
        DateTimeOffset? InteractedAt = null, DateTimeOffset? ValidUntil = null);

    private sealed record ConnectionTarget(string ConnectionId, Action Abort);
}
