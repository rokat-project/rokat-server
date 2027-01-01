using Rokat.Domain.Security;

namespace Rokat.Application.Security;

/// <summary>Combines authenticated device activity leases and derives public presence without revealing invisibility.</summary>
public sealed class ProfileActivityRegistry(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Dictionary<Guid, Activity>> _sources = [];
    private readonly SortedSet<(DateTimeOffset ExpiresAt, Guid User, Guid Session)> _deadlines = [];

    public bool Observe(Guid userId, Guid sessionId, bool active)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            Prune(now);
            if (!_sources.TryGetValue(userId, out var sessions)) _sources[userId] = sessions = [];
            var previousState = State(sessions);
            if (sessions.TryGetValue(sessionId, out var previous))
                _deadlines.Remove((previous.ExpiresAt, userId, sessionId));
            var expiry = now + PresenceConstants.OnlineTimeToLive;
            sessions[sessionId] = new Activity(active, expiry);
            _deadlines.Add((expiry, userId, sessionId));
            return previousState != State(sessions);
        }
    }

    /// <summary>Updates an existing HTTP-backed activity lease without extending its liveness deadline.</summary>
    public bool UpdateActivity(Guid userId, Guid sessionId, bool active)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            Prune(now);
            if (!_sources.TryGetValue(userId, out var sessions) ||
                !sessions.TryGetValue(sessionId, out var previous) || previous.Active == active) return false;
            var previousState = State(sessions);
            sessions[sessionId] = previous with { Active = active };
            return previousState != State(sessions);
        }
    }

    public DateTimeOffset? NextExpiry(Guid userId, DateTimeOffset now)
    {
        lock (_gate)
        {
            Prune(now);
            return _sources.TryGetValue(userId, out var sessions)
                ? sessions.Values.Min(source => (DateTimeOffset?)source.ExpiresAt)
                : null;
        }
    }

    /// <summary>Reports whether an authenticated HTTP heartbeat lease for a profile is still alive.</summary>
    public bool HasFreshObservation(Guid userId, DateTimeOffset now)
    {
        lock (_gate)
        {
            Prune(now);
            return _sources.TryGetValue(userId, out var sessions) && sessions.Count > 0;
        }
    }

    public PresenceStatus Resolve(Guid userId, PresencePreference preference, DateTimeOffset? lastSeenAt,
        DateTimeOffset now, bool ownProfile = false)
    {
        lock (_gate)
        {
            Prune(now);
            var observations = _sources.TryGetValue(userId, out var sessions)
                ? sessions.Values.Select(source => new PresenceActivity(source.Active, source.ExpiresAt))
                : [];
            return ToContractStatus(PresencePolicy.Resolve(preference, lastSeenAt, observations, now,
                PresenceConstants.OnlineTimeToLive, ownProfile));
        }
    }

    private static PresenceStatus ToContractStatus(ProfilePresence presence) => presence switch
    {
        ProfilePresence.Offline => PresenceStatus.Offline,
        ProfilePresence.Online => PresenceStatus.Online,
        ProfilePresence.Away => PresenceStatus.Away,
        ProfilePresence.DoNotDisturb => PresenceStatus.DoNotDisturb,
        ProfilePresence.Invisible => PresenceStatus.Invisible,
        // Preserve unknown persisted values on the read path.
        _ => (PresenceStatus)(int)presence
    };

    private void Prune(DateTimeOffset now)
    {
        while (_deadlines.Count > 0 && _deadlines.Min.ExpiresAt <= now)
        {
            var expired = _deadlines.Min;
            _deadlines.Remove(expired);
            var sessions = _sources[expired.User];
            sessions.Remove(expired.Session);
            if (sessions.Count == 0) _sources.Remove(expired.User);
        }
    }

    private static ActivityState State(IReadOnlyDictionary<Guid, Activity> sessions)
    {
        return sessions.Count == 0
            ? ActivityState.None
            : sessions.Values.Any(source => source.Active)
                ? ActivityState.Active
                : ActivityState.Inactive;
    }

    private enum ActivityState
    {
        None,
        Inactive,
        Active
    }

    private sealed record Activity(bool Active, DateTimeOffset ExpiresAt);
}
