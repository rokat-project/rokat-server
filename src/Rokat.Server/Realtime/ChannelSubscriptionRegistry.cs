namespace Rokat.Server.Realtime;

public enum PresenceRenewalResult
{
    Renewed,
    NotSubscribed,
    RateLimited
}

/// <summary>Tracks authenticated connections, indexed private audiences and bounded transient presence rate state.</summary>
public sealed class ChannelSubscriptionRegistry(TimeProvider? timeProvider = null) : IDisposable
{
    public static readonly TimeSpan PresenceLifetime = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan MinimumPresenceInterval = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan PresenceBucketLifetime = TimeSpan.FromMinutes(2);
    public const int MaximumPresenceBucketsPerConnection = 64;
    public const int PresenceRequestBurst = 20;
    public const int PresenceRequestsPerSecond = 10;
    public const int PresenceWorkBurst = 4096;
    public const int PresenceWorkPerSecond = 512;
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Subscription> _subscriptions = [];
    private readonly Dictionary<Guid, HashSet<string>> _subscribersByChannel = [];
    private readonly Dictionary<Guid, HashSet<string>> _seenByChannel = [];
    private readonly Dictionary<(Guid Channel, Guid User), int> _subscriptionCounts = [];
    private readonly Dictionary<Guid, Dictionary<Guid, PendingPresence>> _pendingPresence = [];
    private readonly SortedSet<(DateTimeOffset ExpiresAt, Guid Channel, Guid User)> _presenceDeadlines = [];
    private readonly LinkedList<Guid> _presenceQueue = new();
    private readonly Dictionary<Guid, LinkedListNode<Guid>> _presenceQueueNodes = [];
    private long _presenceRevision;
    private bool _disposed;

    public void Register(string connectionId, Guid userId, Guid sessionId)
    {
        lock (_gate)
        {
            GetOrRegisterCore(connectionId, userId, sessionId);
        }
    }

    /// <summary>Records each new lease immediately so a failure midway can roll back just this batch.</summary>
    internal void SubscribeBatch(string connectionId, Guid userId, Guid sessionId, ReadOnlySpan<Guid> channelIds,
        List<Guid> added)
    {
        foreach (var channelId in channelIds)
            if (SubscribeOrRenew(connectionId, userId, sessionId, channelId)) added.Add(channelId);
    }

    private bool SubscribeOrRenew(string connectionId, Guid userId, Guid sessionId, Guid channelId)
    {
        lock (_gate)
        {
            var current = GetOrRegisterCore(connectionId, userId, sessionId);
            RecordSeenCore(connectionId, current, channelId);
            var now = _clock.GetUtcNow();
            var exists = current.Channels.TryGetValue(channelId, out var expiry);
            if (!exists) AddSubscriptionCount(channelId, userId);
            current.Channels[channelId] = now.Add(PresenceLifetime);
            AddToIndex(_subscribersByChannel, channelId, connectionId);
            RecordPresenceCore(channelId, userId);
            return !exists || expiry <= now;
        }
    }

    private Subscription GetOrRegisterCore(string connectionId, Guid userId, Guid sessionId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_subscriptions.TryGetValue(connectionId, out var current))
        {
            if (current.UserId == userId && current.SessionId == sessionId) return current;
            RemoveCore(connectionId, current);
        }

        var subscription = new Subscription(userId, sessionId);
        _subscriptions.Add(connectionId, subscription);
        return subscription;
    }

    public void RecordSeen(string connectionId, Guid channelId)
    {
        lock (_gate)
        {
            if (_subscriptions.TryGetValue(connectionId, out var current))
                RecordSeenCore(connectionId, current, channelId);
        }
    }

    public bool HasSeen(string connectionId, Guid channelId)
    {
        lock (_gate)
        {
            return _subscriptions.TryGetValue(connectionId, out var current) &&
                   current.SeenChannels.Contains(channelId);
        }
    }

    /// <summary>Atomically validates a live subscription, charges its rate budget, and renews its presence lease.</summary>
    public PresenceRenewalResult TryRenewPresence(string connectionId, Guid channelId, bool enforceChannelRate = false)
    {
        lock (_gate)
        {
            if (!_subscriptions.TryGetValue(connectionId, out var current) ||
                !current.Channels.TryGetValue(channelId, out var expiry)) return PresenceRenewalResult.NotSubscribed;
            var now = _clock.GetUtcNow();
            if (expiry <= now)
            {
                UnsubscribeCore(connectionId, current, channelId);
                return PresenceRenewalResult.NotSubscribed;
            }

            if (enforceChannelRate && !TryAcquirePresenceSlotCore(current, channelId, now))
                return PresenceRenewalResult.RateLimited;
            current.Channels[channelId] = now.Add(PresenceLifetime);
            RecordPresenceCore(channelId, current.UserId);
            return PresenceRenewalResult.Renewed;
        }
    }

    public void Unsubscribe(string connectionId, Guid channelId)
    {
        lock (_gate)
        {
            if (_subscriptions.TryGetValue(connectionId, out var current))
                UnsubscribeCore(connectionId, current, channelId);
        }
    }

    /// <summary>Releases all leases, seen audiences and queued presence belonging to a permanently deleted channel.</summary>
    public void ForgetChannel(Guid channelId)
    {
        lock (_gate)
        {
            foreach (var (connectionId, current) in _subscriptions)
            {
                UnsubscribeCore(connectionId, current, channelId);
                current.SeenChannels.Remove(channelId);
            }

            _seenByChannel.Remove(channelId);
            if (!_pendingPresence.TryGetValue(channelId, out var users)) return;

            foreach (var userId in users.Keys.ToArray())
                RemovePendingPresence(channelId, userId);
        }
    }

    public void Remove(string connectionId)
    {
        lock (_gate)
        {
            if (_subscriptions.TryGetValue(connectionId, out var current))
                RemoveCore(connectionId, current);
        }
    }

    /// <summary>Charges a shared connection budget before presence commands can authenticate or query a channel.</summary>
    public bool TryAcquirePresenceRequest(string connectionId)
    {
        lock (_gate)
        {
            if (!_subscriptions.TryGetValue(connectionId, out var current)) return false;
            var now = _clock.GetUtcNow();
            CleanupBuckets(current, now);
            return current.RequestBudget.TryAcquire();
        }
    }

    /// <summary>Charges the bounded channel budget only after current channel admission has succeeded.</summary>
    public bool TryAcquirePresenceSlot(string connectionId, Guid channelId)
    {
        lock (_gate)
        {
            return _subscriptions.TryGetValue(connectionId, out var current) &&
                   TryAcquirePresenceSlotCore(current, channelId, _clock.GetUtcNow());
        }
    }

    private static bool TryAcquirePresenceSlotCore(Subscription current, Guid channelId, DateTimeOffset now)
    {
        if (current.BatchPresenceAt is { } batch && now - batch < MinimumPresenceInterval) return false;
        CleanupBuckets(current, now);
        if (current.PresenceBuckets.TryGetValue(channelId, out var previous))
        {
            if (now - previous < MinimumPresenceInterval) return false;
        }
        else if (current.PresenceBuckets.Count >= MaximumPresenceBucketsPerConnection)
        {
            return false;
        }

        current.PresenceBuckets[channelId] = now;
        current.LastPresenceAt = now;
        return true;
    }

    /// <summary>Charges unique channel work before database admission, independently of transport batching.</summary>
    public bool TryAcquirePresenceWork(string connectionId, int channelCount)
    {
        if (channelCount is < 0 or > PresenceWorkBurst) return false;
        lock (_gate)
        {
            return _subscriptions.TryGetValue(connectionId, out var current) &&
                   current.WorkBudget.TryAcquire(Math.Max(1, channelCount));
        }
    }

    /// <summary>Applies the minimum presence interval to a whole admitted batch without allocating a bucket per channel.</summary>
    public bool TryAcquirePresenceBatch(string connectionId)
    {
        lock (_gate)
        {
            if (!_subscriptions.TryGetValue(connectionId, out var current)) return false;
            var now = _clock.GetUtcNow();
            if (current.LastPresenceAt is { } previous && now - previous < MinimumPresenceInterval) return false;
            current.LastPresenceAt = current.BatchPresenceAt = now;
            return true;
        }
    }

    /// <summary>Captures coalesced lease changes; acknowledgement cannot discard a concurrent renewal.</summary>
    public IReadOnlyList<ChannelPresenceChange> CapturePresenceChanges(int limit,
        IReadOnlySet<Guid>? excludedChannels = null)
    {
        lock (_gate)
        {
            PrunePendingPresence(_clock.GetUtcNow());
            var changes = new List<ChannelPresenceChange>(Math.Min(Math.Max(0, limit), _presenceQueue.Count));
            var remaining = _presenceQueue.Count;
            // Rotate when observed, including failed reads/sends, so a busy or failing prefix cannot starve the tail.
            while (remaining-- > 0 && changes.Count < limit)
            {
                var node = _presenceQueue.First!;
                _presenceQueue.RemoveFirst();
                _presenceQueue.AddLast(node);
                if (excludedChannels?.Contains(node.Value) == true) continue;
                changes.Add(new ChannelPresenceChange(node.Value, _pendingPresence[node.Value]
                    .ToDictionary(user => user.Key, user => user.Value.Revision)));
            }

            return changes;
        }
    }

    public void AcknowledgePresenceChange(ChannelPresenceChange change)
    {
        lock (_gate)
        {
            if (!_pendingPresence.TryGetValue(change.ChannelId, out var users)) return;
            foreach (var user in change.Users)
                if (users.TryGetValue(user.Key, out var pending) && pending.Revision == user.Value)
                    RemovePendingPresence(change.ChannelId, user.Key);
        }
    }

    /// <summary>Removes idle channel rate buckets even when a connected client stops sending presence commands.</summary>
    public void CleanupExpiredPresenceBuckets()
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            foreach (var current in _subscriptions.Values) CleanupBuckets(current, now);
        }
    }

    public IReadOnlyList<ChannelSubscriber> GetRegisteredConnections()
    {
        lock (_gate)
        {
            return (ChannelSubscriber[])[.. _subscriptions.Select(x => ToSubscriber(x.Key, x.Value, DateTimeOffset.MaxValue))];
        }
    }

    internal ChannelSubscriber[] GetRegisteredConnections(Guid userId)
    {
        lock (_gate)
        {
            return [.. _subscriptions.Where(pair => pair.Value.UserId == userId)
                .Select(pair => ToSubscriber(pair.Key, pair.Value, DateTimeOffset.MaxValue))];
        }
    }

    /// <summary>Captures every registered device for the selected users, including devices without channel subscriptions.</summary>
    internal IReadOnlyList<ChannelSubscriber> GetRegisteredConnections(HashSet<Guid> userIds)
    {
        if (userIds.Count == 0) return [];
        lock (_gate)
        {
            var devices = new List<ChannelSubscriber>(Math.Min(userIds.Count, _subscriptions.Count));
            foreach (var (id, subscription) in _subscriptions)
                if (userIds.Contains(subscription.UserId))
                    devices.Add(ToSubscriber(id, subscription, DateTimeOffset.MaxValue));
            return devices;
        }
    }

    public IReadOnlyList<ChannelSubscriber> GetSeenSubscribers(Guid channelId)
    {
        lock (_gate)
        {
            return !_seenByChannel.TryGetValue(channelId, out var connections)
                ? []
                : connections.Select(connectionId =>
                    ToSubscriber(connectionId, _subscriptions[connectionId], DateTimeOffset.MaxValue)).ToArray();
        }
    }

    public IReadOnlyList<ChannelSubscriber> GetSubscribers(Guid channelId)
    {
        lock (_gate)
        {
            if (!_subscribersByChannel.TryGetValue(channelId, out var connections)) return [];
            var now = _clock.GetUtcNow();
            var result = new List<ChannelSubscriber>(connections.Count);
            List<string>? expired = null;
            foreach (var connectionId in connections)
            {
                var current = _subscriptions[connectionId];
                var expiry = current.Channels[channelId];
                if (expiry <= now) (expired ??= []).Add(connectionId);
                else result.Add(ToSubscriber(connectionId, current, expiry));
            }

            if (expired is null) return result;

            foreach (var connectionId in expired)
                UnsubscribeCore(connectionId, _subscriptions[connectionId], channelId);
            return result;
        }
    }

    private void RemoveCore(string connectionId, Subscription current)
    {
        _subscriptions.Remove(connectionId);
        current.Dispose();
        foreach (var channelId in current.Channels.Keys)
        {
            RemoveFromIndex(_subscribersByChannel, channelId, connectionId);
            RemoveSubscriptionCount(channelId, current.UserId);
        }

        foreach (var channelId in current.SeenChannels) RemoveFromIndex(_seenByChannel, channelId, connectionId);
    }

    private void UnsubscribeCore(string connectionId, Subscription current, Guid channelId)
    {
        if (current.Channels.Remove(channelId)) RemoveSubscriptionCount(channelId, current.UserId);
        current.PresenceBuckets.Remove(channelId);
        RemoveFromIndex(_subscribersByChannel, channelId, connectionId);
    }

    private void RecordSeenCore(string connectionId, Subscription current, Guid channelId)
    {
        if (current.SeenChannels.Add(channelId)) AddToIndex(_seenByChannel, channelId, connectionId);
    }

    private void RecordPresenceCore(Guid channelId, Guid userId)
    {
        var now = _clock.GetUtcNow();
        PrunePendingPresence(now);
        if (!_pendingPresence.TryGetValue(channelId, out var users))
        {
            _pendingPresence[channelId] = users = [];
            _presenceQueueNodes[channelId] = _presenceQueue.AddLast(channelId);
        }

        if (users.TryGetValue(userId, out var previous))
            _presenceDeadlines.Remove((previous.ExpiresAt, channelId, userId));
        var expires = now.Add(PresenceLifetime);
        users[userId] = new PendingPresence(++_presenceRevision, expires);
        _presenceDeadlines.Add((expires, channelId, userId));
    }

    private void AddSubscriptionCount(Guid channelId, Guid userId)
    {
        var key = (channelId, userId);
        _subscriptionCounts[key] = _subscriptionCounts.GetValueOrDefault(key) + 1;
    }

    private void RemoveSubscriptionCount(Guid channelId, Guid userId)
    {
        var key = (channelId, userId);
        if (_subscriptionCounts[key] > 1)
        {
            _subscriptionCounts[key]--;
        }
        else
        {
            _subscriptionCounts.Remove(key);
            RemovePendingPresence(channelId, userId);
        }
    }

    private void RemovePendingPresence(Guid channelId, Guid userId)
    {
        if (!_pendingPresence.TryGetValue(channelId, out var users) || !users.Remove(userId, out var removed)) return;
        _presenceDeadlines.Remove((removed.ExpiresAt, channelId, userId));
        if (users.Count != 0) return;

        _pendingPresence.Remove(channelId);
        _presenceQueue.Remove(_presenceQueueNodes[channelId]);
        _presenceQueueNodes.Remove(channelId);
    }

    private void PrunePendingPresence(DateTimeOffset now)
    {
        while (_presenceDeadlines.Count > 0 && _presenceDeadlines.Min.ExpiresAt <= now)
        {
            var expired = _presenceDeadlines.Min;
            RemovePendingPresence(expired.Channel, expired.User);
        }
    }

    private static void AddToIndex(Dictionary<Guid, HashSet<string>> index, Guid channelId, string connectionId)
    {
        if (!index.TryGetValue(channelId, out var connections)) index[channelId] = connections = [];
        connections.Add(connectionId);
    }

    private static void RemoveFromIndex(Dictionary<Guid, HashSet<string>> index, Guid channelId, string connectionId)
    {
        if (!index.TryGetValue(channelId, out var connections)) return;
        connections.Remove(connectionId);
        if (connections.Count == 0) index.Remove(channelId);
    }

    private static void CleanupBuckets(Subscription current, DateTimeOffset now)
    {
        if (current.PresenceBuckets.Count == 0) return;
        foreach (var channelId in current.PresenceBuckets.Where(x => now - x.Value >= PresenceBucketLifetime)
                     .Select(x => x.Key).ToArray())
            current.PresenceBuckets.Remove(channelId);
    }

    private static ChannelSubscriber
        ToSubscriber(string connectionId, Subscription current, DateTimeOffset expiresAt)
    {
        return new ChannelSubscriber(connectionId, current.UserId, current.SessionId, expiresAt);
    }

    /// <summary>Owns one registered connection's transient audiences and bounded rate budgets under the registry lock.</summary>
    private sealed class Subscription(Guid userId, Guid sessionId) : IDisposable
    {
        public Guid UserId { get; } = userId;
        public Guid SessionId { get; } = sessionId;
        public Dictionary<Guid, DateTimeOffset> Channels { get; } = [];
        public HashSet<Guid> SeenChannels { get; } = [];
        public Dictionary<Guid, DateTimeOffset> PresenceBuckets { get; } = [];
        public ConnectionTokenBudget RequestBudget { get; } = new(PresenceRequestBurst, PresenceRequestsPerSecond);
        public ConnectionTokenBudget WorkBudget { get; } = new(PresenceWorkBurst, PresenceWorkPerSecond);
        public DateTimeOffset? LastPresenceAt { get; set; }
        public DateTimeOffset? BatchPresenceAt { get; set; }

        public void Dispose()
        {
            RequestBudget.Dispose();
            WorkBudget.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var (connectionId, current) in _subscriptions.ToArray()) RemoveCore(connectionId, current);
        }
    }

    private readonly record struct PendingPresence(long Revision, DateTimeOffset ExpiresAt);
}

public sealed record ChannelSubscriber(string ConnectionId, Guid UserId, Guid SessionId, DateTimeOffset ExpiresAt);

public sealed record ChannelPresenceChange(Guid ChannelId, IReadOnlyDictionary<Guid, long> Users);
