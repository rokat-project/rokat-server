namespace Rokat.Server.Realtime;

/// <summary>Serializes one transient call or file decision across all authorized recipient inboxes.</summary>
public sealed class DirectInvitationRegistry(TimeProvider clock)
{
    private const int MaximumInvitations = 4096;
    private const int MaximumExpiredCalls = 4096;
    private static readonly TimeSpan LeaseTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ResultLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ExpiredCallLifetime = TimeSpan.FromHours(24);
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Invitation> _invitations = [];
    private readonly Dictionary<Guid, ExpiredCall> _expiredCalls = [];

    private readonly HashSet<Guid> _pending = [];

    /// <summary>Reserves an invisible change until the transaction that checked both participants commits.</summary>
    internal Action<bool>? Prepare(Guid sender, string? deviceName, RelayDirectMessageSignalRequest request,
        out InvitationUpdate? change)
    {
        change = null;
        var id = request.InvitationId;
        if (id == Guid.Empty || sender == request.RecipientUserId || request.InboxId == request.RecipientInboxId)
            return null;
        lock (_gate)
        {
            PruneExpiredCalls(clock.GetUtcNow());
            if (_pending.Contains(id)) return null;
            var now = clock.GetUtcNow();
            if (_expiredCalls.ContainsKey(id)) return null;
            var from = new Party(sender, request.InboxId);
            var to = new Party(request.RecipientUserId, request.RecipientInboxId);
            Invitation item;
            if (_invitations.TryGetValue(id, out var current))
            {
                if (current.Deadline <= now) return null;
                item = current.Copy();
            }
            else
            {
                if (request.Action is not (DirectSignalAction.InviteCall or DirectSignalAction.OfferFile) ||
                    _invitations.Count + _pending.Count >= MaximumInvitations) return null;
                var lifetime = request.Action == DirectSignalAction.InviteCall ? 35 : 60;
                item = new Invitation(id, from, to.UserId, request.Action, now.AddSeconds(lifetime));
            }
            if (!TryRoute(item, from, to, deviceName, request, now, out change)) return null;
            _pending.Add(id);
            return committed =>
            {
                lock (_gate)
                {
                    if (_pending.Remove(id) && committed) _invitations[id] = item;
                }
            };
        }
    }

    private static bool TryRoute(Invitation item, Party from, Party to, string? deviceName,
        RelayDirectMessageSignalRequest request, DateTimeOffset now,
        out InvitationUpdate? change)
    {
        change = null;
        switch (request.Action)
        {
            case DirectSignalAction.InviteCall or DirectSignalAction.OfferFile:
                if (item.Owner != from || item.TargetUser != to.UserId || item.Kind != request.Action ||
                    item.State != DirectInvitationState.Ringing ||
                    item.Invited.Count >= DirectMessageLimits.MaxCopies && !item.Invited.Contains(to)) return false;
                item.Invited.Add(to);
                return true;
            case var _ when !item.IsPair(from, to):
                return false;
            case DirectSignalAction.Accept when to == item.Owner:
                if (item.State == DirectInvitationState.Accepted)
                    return item.Accepted == from;
                if (item.State != DirectInvitationState.Ringing) return false;
                item.Accepted = from;
                item.DeviceName = deviceName;
                item.State = DirectInvitationState.Accepted;
                item.Deadline = now + LeaseTimeout;
                break;
            case DirectSignalAction.Decline when to == item.Owner:
                if (item.State == DirectInvitationState.Declined) return item.Responder == from;
                if (item.State != DirectInvitationState.Ringing) return false;
                item.Responder = from;
                item.Finish(DirectInvitationState.Declined, now);
                break;
            case DirectSignalAction.End:
                if (item.State == DirectInvitationState.Ended) return item.Responder == from;
                if (item.State == DirectInvitationState.Ringing && from != item.Owner ||
                    item.State is not (DirectInvitationState.Ringing or DirectInvitationState.Accepted)) return false;
                item.Responder = from;
                item.Finish(DirectInvitationState.Ended, now);
                break;
            case DirectSignalAction.Signal:
                if (item.State != DirectInvitationState.Accepted) return false;
                item.Deadline = now + LeaseTimeout;
                return true;
            default:
                return false;
        }
        change = item.Snapshot();
        return true;
    }

    internal bool Renew(Guid sender, DirectMessagePeerLeaseRequest request)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            if (!_invitations.TryGetValue(request.InvitationId, out var item) || item.Deadline <= now ||
                !item.IsPair(new Party(sender, request.InboxId), new Party(request.PeerUserId, request.PeerInboxId)))
                return false;
            if (item.State != DirectInvitationState.Accepted) return false;
            item.Deadline = now + LeaseTimeout;
            return true;
        }
    }

    internal DirectInvitationNotice Read(Guid userId, DirectInvitationRequest request)
    {
        var participant = new Party(userId, request.InboxId);
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            PruneExpiredCalls(now);
            if (_expiredCalls.TryGetValue(request.InvitationId, out var expired) &&
                expired.Allowed.Contains(participant))
                return new DirectInvitationNotice(request.InvitationId, DirectInvitationState.Expired, Guid.Empty, null);
            if (!_invitations.TryGetValue(request.InvitationId, out var item) || (!(item.Owner == participant) && !item.Invited.Contains(participant)))
                return new DirectInvitationNotice(request.InvitationId, DirectInvitationState.Unavailable, Guid.Empty, null);

            var notice = item.Notice;
            if (item.Deadline > now || item.State != DirectInvitationState.Ringing ||
                _pending.Contains(request.InvitationId)) return notice;
            return notice with { State = DirectInvitationState.Expired };
        }
    }

    internal IReadOnlyList<InvitationUpdate> Expire()
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            PruneExpiredCalls(now);
            var changes = new List<InvitationUpdate>();
            foreach (var (id, item) in _invitations.ToArray())
            {
                if (_pending.Contains(id)) continue;
                if (!item.Expire(now))
                {
                    if (item.Deadline <= now) _invitations.Remove(id);
                    continue;
                }

                changes.Add(item.Snapshot());
                if (item is not { Kind: DirectSignalAction.InviteCall, State: DirectInvitationState.Expired }) continue;
                MoveExpiredCall(item, now);
                _invitations.Remove(id);
            }
            return changes;
        }
    }

    private void MoveExpiredCall(Invitation item, DateTimeOffset now)
    {
        if (!_expiredCalls.ContainsKey(item.Id) && _expiredCalls.Count >= MaximumExpiredCalls)
        {
            var oldest = _expiredCalls.MinBy(pair => pair.Value.RecordedAt).Key;
            _expiredCalls.Remove(oldest);
        }
        _expiredCalls[item.Id] = new ExpiredCall([item.Owner, .. item.Invited], now + ExpiredCallLifetime, now);
    }

    private void PruneExpiredCalls(DateTimeOffset now)
    {
        foreach (var id in _expiredCalls.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToArray())
            _expiredCalls.Remove(id);
    }

    internal readonly record struct Party(Guid UserId, Guid InboxId);
    internal sealed record InvitationUpdate(DirectInvitationNotice Notice, IReadOnlyList<Party> Participants);

    /// <summary>Keeps only routing IDs, a decision and its expiry, never Olm payloads or media.</summary>
    private sealed record ExpiredCall(HashSet<Party> Allowed, DateTimeOffset ExpiresAt, DateTimeOffset RecordedAt);

    private sealed class Invitation(Guid id, Party owner, Guid targetUser, DirectSignalAction kind, DateTimeOffset deadline)
    {
        internal Guid Id { get; } = id;
        internal Party Owner { get; } = owner;
        internal Guid TargetUser { get; } = targetUser;
        internal DirectSignalAction Kind { get; } = kind;
        internal DateTimeOffset Deadline { get; set; } = deadline;
        internal HashSet<Party> Invited { get; } = [];
        internal Party? Accepted { get; set; }
        internal Party? Responder { get; set; }
        internal string? DeviceName { get; set; }
        internal DirectInvitationState State { get; set; } = DirectInvitationState.Ringing;
        internal DirectInvitationNotice Notice => new(Id, State, Accepted?.InboxId ?? Guid.Empty, DeviceName);
        internal InvitationUpdate Snapshot() => new(Notice, [Owner, .. Invited]);

        internal Invitation Copy()
        {
            var next = new Invitation(Id, Owner, TargetUser, Kind, Deadline)
            {
                Accepted = Accepted,
                Responder = Responder,
                DeviceName = DeviceName,
                State = State
            };
            next.Invited.UnionWith(Invited);
            return next;
        }

        internal bool IsPair(Party from, Party to)
        {
            if (Owner != from && Owner != to) return false;
            var target = from == Owner ? to : from;
            return Accepted.HasValue ? Accepted == target : Invited.Contains(target);
        }

        internal bool Expire(DateTimeOffset now)
        {
            if (Deadline > now || State is not (DirectInvitationState.Ringing or DirectInvitationState.Accepted))
                return false;
            Finish(State == DirectInvitationState.Ringing ? DirectInvitationState.Expired : DirectInvitationState.Ended, now);
            return true;
        }

        internal void Finish(DirectInvitationState state, DateTimeOffset now)
        {
            State = state;
            Deadline = now + ResultLifetime;
        }
    }
}
