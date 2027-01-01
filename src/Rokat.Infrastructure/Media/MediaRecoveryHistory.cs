using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Domain.Media;

namespace Rokat.Infrastructure.Media;

/// <summary>Retains a login's last admission decision after its room and signaling resources are collected.</summary>
internal sealed class MediaRecoveryHistory
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Dictionary<Guid, Entry>> _profiles = [];
    private DateTimeOffset _nextCleanup;

    public void Admit(RuntimeAdmission admission, DateTimeOffset expiresAt, Guid? recoveredFrom, string? afkMoveName) =>
        Remember(admission.UserId, admission.AuthSessionId, admission.Id, admission.ChannelId, expiresAt,
            recoveredFrom, null, afkMoveName);

    public void PlaceAfk(RuntimeAfkPlacement placement, DateTimeOffset expiresAt) =>
        Remember(placement.UserId, placement.AuthSessionId, placement.SessionId, placement.ChannelId, expiresAt, null, "Afk");

    /// <summary>A new owner supersedes other logins even when their previous participants were already absent.</summary>
    private void Remember(Guid userId, Guid loginId, Guid id, Guid channelId, DateTimeOffset expiresAt,
        Guid? recoveredFrom, string? denial, string? afkMoveName = null)
    {
        lock (_gate)
        {
            if (!_profiles.TryGetValue(userId, out var logins))
                _profiles.Add(userId, logins = []);
            foreach (var (other, entry) in logins)
                if (other != loginId && entry.Denial is null)
                    entry.Denial = "SessionReplaced";
            // If the response is lost, the client still has the source ID and must be able to retry it.
            Source? source = null;
            if (recoveredFrom is { } sourceId)
            {
                var previous = logins.GetValueOrDefault(loginId);
                source = new Source(sourceId, previous?.ChannelFor(sourceId) ?? channelId,
                    afkMoveName ?? previous?.MoveNameFor(sourceId),
                    afkMoveName is not null || previous?.Origin is { FromAfk: true } origin && origin.Id == sourceId);
            }
            logins[loginId] = new Entry(id, channelId, expiresAt, source, denial);
        }
    }

    public void Revoke(RuntimeAdmission admission)
    {
        if (admission.BotInstallationId.HasValue) return;
        lock (_gate)
        {
            if (!_profiles.TryGetValue(admission.UserId, out var logins) ||
                !logins.TryGetValue(admission.AuthSessionId, out var entry) || entry.Id != admission.Id) return;
            if (!admission.Model.CanAutomaticallyReenter) entry.Denial ??= admission.Reason;
            if (admission.MovedToChannelId is { } destination)
            {
                entry.Destination = destination;
                entry.MoveName = admission.MovedToChannelName;
            }
        }
    }

    /// <summary>Called under the profile gate. Only a fresh runtime may have no previous owner for this profile.</summary>
    public bool CanRecover(SessionPrincipal principal, Guid sessionId, Guid channelId, Guid? currentId, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_profiles.TryGetValue(principal.UserId, out var logins)) return currentId is null;
            return logins.TryGetValue(principal.SessionId, out var entry) && entry.ExpiresAt > now &&
                   entry.Denial is null && entry.ChannelFor(sessionId).HasValue && entry.Destination == channelId &&
                   (currentId is null || currentId == entry.Id);
        }
    }

    /// <summary>Returns only a decision owned by this exact profile, login and admission.</summary>
    public MediaSessionStatus? LastDecision(SessionPrincipal principal, Guid sessionId, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_profiles.TryGetValue(principal.UserId, out var logins) ||
                !logins.TryGetValue(principal.SessionId, out var entry) || entry.ChannelFor(sessionId) is not { } channelId ||
                entry.ExpiresAt <= now)
                return null;
            if (entry.Denial is { } reason)
                return new MediaSessionStatus(sessionId, channelId, null, MediaSessionState.Revoked, false, reason);
            return entry.MoveNameFor(sessionId) is { } name
                ? new MediaSessionStatus(sessionId, channelId, null, MediaSessionState.Revoked, false, "Moved",
                    MovedToChannelId: entry.Destination, MovedToChannelName: name)
                : null;
        }
    }

    /// <summary>Once the peer has joined, no lost response can still require the previous admission ID.</summary>
    public void Confirm(RuntimeAdmission admission)
    {
        lock (_gate)
            if (_profiles.TryGetValue(admission.UserId, out var logins) &&
                logins.TryGetValue(admission.AuthSessionId, out var entry) && entry.Id == admission.Id)
                entry.Origin = null;
    }

    /// <summary>Lets a silent client retry an accepted move until the new peer confirms presence.</summary>
    public (Guid ChannelId, string Name)? PendingAfkMove(SessionPrincipal principal)
    {
        lock (_gate)
        {
            if (_profiles.TryGetValue(principal.UserId, out var logins) &&
                logins.TryGetValue(principal.SessionId, out var entry) && entry.Denial is null &&
                entry.Origin is { FromAfk: true, MoveName: { } name })
                return (entry.Destination, entry.MoveName ?? name);
            return null;
        }
    }

    public void Prune(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_nextCleanup > now) return;
            _nextCleanup = now.AddMinutes(1);
            foreach (var (userId, logins) in _profiles)
            {
                foreach (var (id, entry) in logins)
                    if (entry.ExpiresAt <= now) logins.Remove(id);
                if (logins.Count == 0) _profiles.Remove(userId);
            }
        }
    }

    private sealed record Source(Guid Id, Guid ChannelId, string? MoveName, bool FromAfk);

    /// <summary>Tracks the latest decision for one login and its outstanding recovery response.</summary>
    private sealed class Entry(Guid id, Guid channelId, DateTimeOffset expiresAt, Source? source, string? denial)
    {
        internal Guid Id { get; } = id;
        private Guid ChannelId { get; } = channelId;
        internal Guid Destination { get; set; } = channelId;
        internal DateTimeOffset ExpiresAt { get; } = expiresAt;
        internal string? Denial { get; set; } = denial;
        internal Source? Origin { get; set; } = source;
        internal string? MoveName { get; set; }
        internal Guid? ChannelFor(Guid sessionId) =>
            sessionId == Id ? ChannelId : sessionId == Origin?.Id ? Origin.ChannelId : null;
        internal string? MoveNameFor(Guid sessionId) =>
            MoveName ?? (sessionId == Origin?.Id ? Origin.MoveName : null);
    }
}
