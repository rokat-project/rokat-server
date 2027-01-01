using System.Collections.Concurrent;

namespace Rokat.Server.Realtime;

/// <summary>Tracks authenticated inbox watchers for offline first-message routing and direct peer signaling.</summary>
public sealed class DirectMessageWatcherRegistry(TimeProvider clock)
{
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, DirectMessageWatcher> _watchers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DirectMessageWatcher> _pending = new(StringComparer.Ordinal);

    internal Action<bool> PrepareRegistration(string connectionId, Guid userId, Guid deviceId, Guid inboxId, long generation,
        Guid sessionId, DateTimeOffset accessExpiresAt, CancellationToken connectionAborted)
    {
        var watcher = new DirectMessageWatcher(userId, deviceId, inboxId, generation, sessionId, accessExpiresAt);
        lock (_gate)
        {
            connectionAborted.ThrowIfCancellationRequested();
            _pending[connectionId] = watcher;
        }

        return committed =>
        {
            lock (_gate)
            {
                if (!_pending.TryGetValue(connectionId, out var pending) || !ReferenceEquals(pending, watcher)) return;
                _pending.Remove(connectionId);
                if (committed && !connectionAborted.IsCancellationRequested)
                    _watchers[connectionId] = watcher;
            }
        };
    }

    public void Remove(string connectionId)
    {
        lock (_gate)
        {
            _pending.Remove(connectionId);
            _watchers.TryRemove(connectionId, out _);
        }
    }

    public void RemoveOtherGenerations(Guid userId, Guid deviceId, long activeGeneration)
    {
        lock (_gate)
        {
            var obsoletePending = _pending.Where(pair => IsObsolete(pair.Value)).Select(pair => pair.Key).ToArray();
            foreach (var connectionId in obsoletePending)
                _pending.Remove(connectionId);
            foreach (var (connectionId, watcher) in _watchers)
                if (IsObsolete(watcher)) _watchers.TryRemove(connectionId, out _);
        }

        return;

        bool IsObsolete(DirectMessageWatcher watcher) => watcher.UserId == userId &&
            watcher.DeviceId == deviceId && watcher.Generation < activeGeneration;
    }

    public bool IsOnline(Guid userId, Guid inboxId, long generation) => _watchers.Values.Any(watcher =>
        watcher.UserId == userId && watcher.InboxId == inboxId && watcher.Generation == generation && IsLive(watcher));

    public bool Matches(string connectionId, Guid userId, Guid inboxId, long generation) =>
        _watchers.TryGetValue(connectionId, out var watcher) && watcher.UserId == userId &&
        watcher.InboxId == inboxId && watcher.Generation == generation && IsLive(watcher);

    public IReadOnlyList<Guid> Sessions(Guid userId, long generation) => (Guid[])[.. _watchers.Values
        .Where(watcher => watcher.UserId == userId && watcher.Generation == generation && IsLive(watcher))
        .Select(watcher => watcher.SessionId).Distinct()];

    public IReadOnlyList<string> Connections(Guid userId, Guid inboxId, long generation,
        IReadOnlyCollection<Guid> eligibleSessions) => (string[])[.. _watchers
        .Where(pair => pair.Value.UserId == userId && pair.Value.InboxId == inboxId &&
                       pair.Value.Generation == generation && eligibleSessions.Contains(pair.Value.SessionId) &&
                       IsLive(pair.Value))
        .Select(pair => pair.Key)];

    public IReadOnlyList<string> Connections(Guid userId) => (string[])[.. _watchers
        .Where(pair => pair.Value.UserId == userId && IsLive(pair.Value))
        .Select(pair => pair.Key)];

    internal bool Owns(string connectionId, Guid userId, Guid sessionId, Guid inboxId) =>
        _watchers.TryGetValue(connectionId, out var item) && item.UserId == userId &&
        item.SessionId == sessionId && item.InboxId == inboxId && IsLive(item);

    internal (string Connection, Guid Session)? FindDevice(Guid userId, Guid inboxId, string? boundConnection = null)
    {
        if (boundConnection is not null)
            return _watchers.TryGetValue(boundConnection, out var bound) && bound.UserId == userId &&
                   bound.InboxId == inboxId && IsLive(bound)
                ? (boundConnection, bound.SessionId)
                : null;
        foreach (var (connection, watcher) in _watchers)
            if (watcher.UserId == userId && watcher.InboxId == inboxId && IsLive(watcher))
                return (connection, watcher.SessionId);
        return null;
    }

    internal string[] Connections(IEnumerable<DirectInvitationRegistry.Party> participants)
    {
        var addresses = participants.ToHashSet();
        return [.. _watchers.Where(pair => IsLive(pair.Value) &&
                addresses.Contains(new DirectInvitationRegistry.Party(pair.Value.UserId, pair.Value.InboxId)))
            .Select(pair => pair.Key)];
    }

    private bool IsLive(DirectMessageWatcher watcher) => watcher.AccessExpiresAt > clock.GetUtcNow();

    private sealed record DirectMessageWatcher(Guid UserId, Guid DeviceId, Guid InboxId, long Generation, Guid SessionId,
        DateTimeOffset AccessExpiresAt);
}
