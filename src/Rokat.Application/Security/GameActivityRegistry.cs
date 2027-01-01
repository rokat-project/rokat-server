using Rokat.Domain.Security;

namespace Rokat.Application.Security;

public sealed record GameActivityLease(string ConnectionId, Guid UserId, Guid SessionId, DateTimeOffset ExpiresAt);

/// <summary>Aggregates transient authenticated game leases without erasing other active sessions.</summary>
public sealed class GameActivityRegistry(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, GameActivityPublication> _connections = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, Dictionary<string, GameActivityPublication>> _connectionsByUser = [];
    private readonly Dictionary<Guid, GameActivityDto> _visible = [];
    private readonly Dictionary<Guid, GameActivityChanged> _pending = [];
    private long _revision;

    public GameActivityChanged? Update(string connectionId, Guid userId, Guid sessionId, GameActivityDto? activity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        var value = activity is null
            ? null
            : GameActivityValue.Create(activity.GameId, activity.Name,
                activity.StartedAt, activity.Details, activity.State, _clock.GetUtcNow());
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            _connections.TryGetValue(connectionId, out var previous);
            if (!GameActivityPublication.TryUpdate(previous, userId, sessionId, value, now, out var entry))
                throw new ProfileException("Game activity updates are rate limited.",
                    ApiErrorCodes.GameActivityRateLimited);
            if (entry is null) return Refresh(userId, now);
            _connections[connectionId] = entry;
            if (!_connectionsByUser.TryGetValue(userId, out var userConnections))
                _connectionsByUser[userId] = userConnections =
                    new Dictionary<string, GameActivityPublication>(StringComparer.Ordinal);
            userConnections[connectionId] = entry;

            return Refresh(userId, now);
        }
    }

    public void RemoveConnection(string connectionId)
    {
        lock (_gate)
        {
            if (Remove(connectionId) is { } removed)
                Refresh(removed.UserId, _clock.GetUtcNow());
        }
    }

    public GameActivityDto? Get(Guid userId)
    {
        lock (_gate)
        {
            return Select(userId, _clock.GetUtcNow());
        }
    }

    public IReadOnlyList<GameActivityLease> CaptureLeases()
    {
        lock (_gate)
        {
            return (GameActivityLease[])[.. _connections
                .Select(x => new GameActivityLease(x.Key, x.Value.UserId, x.Value.SessionId, x.Value.ExpiresAt))];
        }
    }

    public void Expire(IReadOnlySet<string> usableConnections, IReadOnlyList<GameActivityLease>? observations = null)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            var changed = new HashSet<Guid>();
            foreach (var lease in observations ?? CaptureLeases())
                if (_connections.TryGetValue(lease.ConnectionId, out var current) &&
                    current.ExpiresAt == lease.ExpiresAt &&
                    (current.ExpiresAt <= now || !usableConnections.Contains(lease.ConnectionId)))
                {
                    Remove(lease.ConnectionId);
                    changed.Add(current.UserId);
                }

            foreach (var userId in changed) Refresh(userId, now);
        }
    }

    public IReadOnlyList<GameActivityChanged> PendingChanges()
    {
        lock (_gate)
        {
            return (GameActivityChanged[])[.. _pending.Values];
        }
    }

    public void Acknowledge(GameActivityChanged change)
    {
        lock (_gate)
        {
            if (_pending.TryGetValue(change.UserId, out var value) && value.Version == change.Version)
                _pending.Remove(change.UserId);
        }
    }

    private GameActivityChanged? Refresh(Guid userId, DateTimeOffset now)
    {
        var current = Select(userId, now);
        if (_visible.GetValueOrDefault(userId) == current) return null;
        if (current is null) _visible.Remove(userId);
        else _visible[userId] = current;
        var change = new GameActivityChanged(userId, current, checked(++_revision));
        _pending[userId] = change;
        return change;
    }

    private GameActivityDto? Select(Guid userId, DateTimeOffset now)
    {
        if (!_connectionsByUser.TryGetValue(userId, out var userConnections)) return null;
        GameActivityPublication? latest = null;
        foreach (var entry in userConnections.Values)
            if (entry.Activity is not null && entry.ExpiresAt > now &&
                (latest is null || entry.UpdatedAt > latest.UpdatedAt))
                latest = entry;
        return latest?.Activity is { } activity
            ? new GameActivityDto(activity.GameId, activity.Name, activity.StartedAt, activity.Details, activity.State)
            : null;
    }

    private GameActivityPublication? Remove(string connectionId)
    {
        if (!_connections.Remove(connectionId, out var removed)) return null;
        var userConnections = _connectionsByUser[removed.UserId];
        userConnections.Remove(connectionId);
        if (userConnections.Count == 0) _connectionsByUser.Remove(removed.UserId);
        return removed;
    }
}
