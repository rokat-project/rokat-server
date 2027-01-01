using Rokat.Application.Media;

namespace Rokat.Server.Media.Sfu;

/// <summary>Tracks authenticated SFU connections as the room inventory seen by media admission.</summary>
public sealed class SfuRoomRegistry(SfuGatewayOptions options)
{
    private readonly Lock _gate = new();
    private readonly int _maximumRooms = options.MaximumRooms;
    private readonly int _maximumPeers = options.MaximumPeers;
    private readonly int _sourceCount = options.SourceCount;
    private int _activePeers;
    public int RoomCapacity { get; } = options.RoomCapacity;
    private readonly Dictionary<RoomKey, RoomMembership> _rooms = [];
    private long _nextEpoch;
    private TaskCompletionSource _released = NewReleaseSignal();

    private static TaskCompletionSource NewReleaseSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool TryReserve(MediaSessionAccess access, out SfuPeer peer)
    {
        lock (_gate)
            return TryReserveCore(access, out peer);
    }

    /// <summary>Waits only for closing peers that can free a required slot.</summary>
    internal async Task<SfuPeer?> ReserveAfterClosingAsync(MediaSessionAccess access, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task released;
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryReserveCore(access, out var peer)) return peer;
                var key = new RoomKey(access.ChannelId, access.RoomName);
                var roomClosing = _rooms.TryGetValue(key, out var room) &&
                                  room.Slots.Any(item => item is { Closing: true });
                var globalClosing = _activePeers >= _maximumPeers &&
                                    _rooms.Values.Any(value => value.Slots.Any(item => item is { Closing: true }));
                var releasingRoom = room is null && _rooms.Count >= _maximumRooms &&
                    _rooms.Values.Any(value => value.Slots.All(item => item is null or { Closing: true }));
                if (!roomClosing && !globalClosing && !releasingRoom) return null;
                released = _released.Task;
            }
            await released.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private bool TryReserveCore(MediaSessionAccess access, out SfuPeer peer)
    {
        if (_activePeers >= _maximumPeers)
        {
            peer = null!;
            return false;
        }

        var key = new RoomKey(access.ChannelId, access.RoomName);
        if (!_rooms.TryGetValue(key, out var slots))
        {
            if (_rooms.Count >= _maximumRooms)
            {
                peer = null!;
                return false;
            }

            slots = new RoomMembership(new SfuPeer?[RoomCapacity]);
            _rooms.Add(key, slots);
        }

        if (slots.Slots.Any(item => item?.Identity == access.Identity))
        {
            peer = null!;
            return false;
        }

        var slot = Array.FindIndex(slots.Slots, item => item is null);
        if (slot < 0)
        {
            peer = null!;
            return false;
        }

        peer = new SfuPeer(slot, Interlocked.Increment(ref _nextEpoch), access, _sourceCount,
            slots.RosterGate);
        slots.Slots[slot] = peer;
        _activePeers++;
        return true;
    }

    public void Release(SfuPeer peer)
    {
        lock (_gate)
        {
            var key = new RoomKey(peer.ChannelId, peer.RoomName);
            if (!_rooms.TryGetValue(key, out var slots) || slots.Slots[peer.Slot] != peer) return;
            slots.Slots[peer.Slot] = null;
            _activePeers--;
            if (slots.Slots.All(item => item is null)) _rooms.Remove(key);
            var released = _released;
            _released = NewReleaseSignal();
            released.TrySetResult();
        }
    }

    public SfuPeer[] GetPeers(string roomName)
    {
        lock (_gate)
            return
            [
                .. _rooms.Where(room => room.Key.RoomName == roomName)
                    .SelectMany(room => room.Value.Slots).Where(peer => peer is { Connected: true })
                    .Select(peer => peer!)
            ];
    }

    public SfuPeer[] GetPeers(SfuPeer scope)
    {
        lock (_gate)
        {
            var key = new RoomKey(scope.ChannelId, scope.RoomName);
            if (!_rooms.TryGetValue(key, out var membership) || membership.RosterGate != scope.RosterGate) return [];
            return [.. membership.Slots.OfType<SfuPeer>().Where(peer => peer.Connected)];
        }
    }

    public string[] GetRoomNames()
    {
        lock (_gate)
            return
            [
                .. _rooms.Values.SelectMany(slots => slots.Slots).Where(peer => peer is { Connected: true })
                    .Select(peer => peer!.RoomName).Distinct(StringComparer.Ordinal)
            ];
    }

    internal (string Name, string Instance)[] GetObservedRooms()
    {
        lock (_gate)
            return
            [
                .. _rooms.Where(room => room.Value.Slots.Any(peer => peer is { Connected: true }))
                    .Select(room => (room.Key.RoomName, room.Value.InstanceId))
            ];
    }

    public SfuPeer? Find(string roomName, string identity)
    {
        lock (_gate)
            return _rooms.Where(room => room.Key.RoomName == roomName).SelectMany(room => room.Value.Slots)
                .FirstOrDefault(peer => peer is { Connected: true } && peer.Identity == identity);
    }

    public SfuPeer? FindBySlot(SfuPeer scope, int slot)
    {
        lock (_gate)
        {
            var key = new RoomKey(scope.ChannelId, scope.RoomName);
            return _rooms.TryGetValue(key, out var membership) && membership.RosterGate == scope.RosterGate &&
                   (uint)slot < (uint)membership.Slots.Length && membership.Slots[slot] is { Connected: true } peer
                ? peer : null;
        }
    }

    private readonly record struct RoomKey(Guid ChannelId, string RoomName);

    private sealed class RoomMembership(SfuPeer?[] slots)
    {
        public SfuPeer?[] Slots { get; } = slots;
        public SemaphoreSlim RosterGate { get; } = new(1, 1);
        public string InstanceId { get; } = Guid.NewGuid().ToString("N");
    }
}
