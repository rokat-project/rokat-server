namespace Rokat.Server.Realtime;

/// <summary>Limits each live pair to one unacknowledged frame per direction. No frame body is retained.</summary>
public sealed class DeviceSyncWindows(TimeProvider clock)
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(45);
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Window> _windows = [];

    /// <summary>Keeps replies on the originally selected sockets even if an inbox has reconnected in parallel.</summary>
    internal string? BoundTarget(string connection, DeviceSyncFrame frame)
    {
        lock (_gate)
        {
            if (!_windows.TryGetValue(frame.TransferId, out var item) || item.Expires <= clock.GetUtcNow())
                return null;
            var source = new Endpoint(connection, frame.InboxId);
            if (source == item.A && frame.RecipientInboxId == item.B.Inbox) return item.B.Connection;
            if (source == item.B && frame.RecipientInboxId == item.A.Inbox) return item.A.Connection;
            return null;
        }
    }

    internal bool TryForward(string sender, string recipient, DeviceSyncFrame frame)
    {
        if (frame.TransferId == Guid.Empty || frame.InboxId == Guid.Empty || frame.RecipientInboxId == Guid.Empty ||
            frame.InboxId == frame.RecipientInboxId || sender == recipient || frame.Sequence is < 0 or int.MaxValue ||
            frame.Payload is not { Length: > 0 and <= DeviceSyncLimits.MaxPayloadCharacters }) return false;
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            var from = new Endpoint(sender, frame.InboxId);
            var to = new Endpoint(recipient, frame.RecipientInboxId);
            if (frame.Kind == DeviceSyncKind.Request)
            {
                if (frame.Sequence != 0 || _windows.Count >= 2048 || _windows.Values.Any(item =>
                        item.Matches(from, to) || item.Matches(to, from))) return false;
                return _windows.TryAdd(frame.TransferId, new Window(from, to, now + IdleTimeout));
            }

            if (!_windows.TryGetValue(frame.TransferId, out var transfer) || transfer.Expires <= now) return false;
            var forward = transfer.Matches(from, to);
            if (!forward && !transfer.Matches(to, from)) return false;
            switch (frame.Kind, transfer.Confirmed)
            {
                case (DeviceSyncKind.Cancel, _):
                    return _windows.Remove(frame.TransferId);
                case (DeviceSyncKind.Confirm, false) when !forward && frame.Sequence == 0:
                    transfer.Confirmed = true;
                    break;
                case (DeviceSyncKind.Acknowledge, true):
                    var incoming = forward ? transfer.Responder : transfer.Requester;
                    if (!incoming.Acknowledge(frame.Sequence)) return false;
                    if (transfer.Requester.Finished && transfer.Responder.Finished) _windows.Remove(frame.TransferId);
                    break;
                case (DeviceSyncKind.Data or DeviceSyncKind.Complete, true):
                    var outgoing = forward ? transfer.Requester : transfer.Responder;
                    if (!outgoing.Send(frame.Sequence, frame.Kind == DeviceSyncKind.Complete)) return false;
                    break;
                default:
                    return false;
            }
            transfer.Expires = now + IdleTimeout;
            return true;
        }
    }

    internal void Cancel(string connection, Guid transferId)
    {
        lock (_gate)
        {
            if (_windows.TryGetValue(transferId, out var item) &&
                (item.A.Connection == connection || item.B.Connection == connection))
                _windows.Remove(transferId);
        }
    }

    internal void Disconnect(string connection)
    {
        lock (_gate)
        {
            foreach (var (id, item) in _windows)
                if (item.A.Connection == connection || item.B.Connection == connection) _windows.Remove(id);
        }
    }

    internal void Expire()
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            foreach (var (id, item) in _windows)
                if (item.Expires <= now) _windows.Remove(id);
        }
    }

    private readonly record struct Endpoint(string Connection, Guid Inbox);

    /// <summary>Tracks a mutually authenticated exchange on its original pair of live sockets.</summary>
    private sealed class Window(Endpoint a, Endpoint b, DateTimeOffset expires)
    {
        internal Endpoint A { get; } = a;
        internal Endpoint B { get; } = b;
        internal Direction Requester { get; } = new();
        internal Direction Responder { get; } = new();
        internal DateTimeOffset Expires { get; set; } = expires;
        internal bool Confirmed { get; set; }
        internal bool Matches(Endpoint source, Endpoint target) => source == A && target == B;
    }

    /// <summary>Advances the sequence only after the recipient confirms its durable write.</summary>
    private sealed class Direction
    {
        private int _next;
        private bool _outstanding;
        private bool _last;
        internal bool Finished => _last && !_outstanding;

        internal bool Send(int sequence, bool last)
        {
            if (_outstanding || _last || sequence != _next) return false;
            _outstanding = true;
            _last = last;
            return true;
        }

        internal bool Acknowledge(int sequence)
        {
            if (!_outstanding || sequence != _next) return false;
            _next++;
            _outstanding = false;
            return true;
        }
    }
}
