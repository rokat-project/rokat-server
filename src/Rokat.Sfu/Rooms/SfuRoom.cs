using Rokat.Sfu.Configuration;
using Rokat.Sfu.Contracts;
using Rokat.Sfu.Transport;

namespace Rokat.Sfu.Rooms;

/// <summary>Hosts logical media rooms, signaling sessions, forwarding workers, and room lifetime.</summary>
internal sealed partial class SfuRoom : IAsyncDisposable
{
    private const int MaximumOfferBytes = 256 * 1024;
    private readonly SfuOptions _settings;
    private readonly ILogger<SfuRoom> _logger;
    private readonly PionNativeClient _pion;
    private readonly SfuRoom _root;
    private readonly string? _logicalRoomKey;
    private readonly long _nativeRoomHandle;
    private readonly bool _ownsPionRuntime;
    private readonly Lock _logicalRoomsGate = new();
    private readonly Dictionary<string, SfuRoom> _logicalRooms = new(StringComparer.Ordinal);
    private readonly Dictionary<SfuRoom, Task> _retiringRooms = [];
    private RoomSnapshot? _retiredRoomCounters;
    private int _logicalLeases;
    private readonly PeerSlot[] _slots;
    private readonly long[] _subscriberMasks;
    private readonly ScreenRecoveryFrame?[] _screenRecoveryFrames;
    private readonly ScreenBitrateEstimator _screenBitrate = new();
    private readonly Lock _disposeLock = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _peerMonitor;
    private readonly Task[] _subscriberWorkers;
    private long _nextIdentity;
    private long _inboundPackets;
    private long _rtcpPackets;
    private long _screenPliEvents;
    private long _keyframeRequests;
    private long _keyframeRequestsAccepted;
    private long _keyframeRequestsDeferred;
    private long _keyframeRequestErrors;
    private long _outboundPackets;
    private long _outboundDrops;
    private long _outboundWriteErrors;
    private long _slowSubscriberDrops;
    private long _staleSlotPackets;
    private int _connectedPeers;
    private int _reservedPeers;
    private int _nativeStarted;
    private Task? _disposeTask;

    public bool IsReady => _ownsPionRuntime && Volatile.Read(ref _nativeStarted) != 0 &&
                           !_shutdown.IsCancellationRequested && _pion.IsRunning;
    public Exception? NativeReaderFailure => _pion.ReaderFailure;

    public SfuRoom(SfuOptions settings, PionNativeClient pion, ILogger<SfuRoom> logger)
        : this(settings, pion, logger, root: null, logicalRoomKey: null)
    {
    }

    private SfuRoom(SfuOptions settings, PionNativeClient pion, ILogger<SfuRoom> logger,
        SfuRoom? root, string? logicalRoomKey)
    {
        _logger = logger;
        _settings = settings;
        _pion = pion;
        _root = root ?? this;
        _ownsPionRuntime = root is null;
        _logicalRoomKey = logicalRoomKey;
        _nativeRoomHandle = _ownsPionRuntime ? 0 : _pion.CreateRoom();
        _subscriberMasks = new long[settings.RoomSize * settings.SourceCount];
        _slots = [.. Enumerable.Range(0, settings.RoomSize)
            .Select(slot => new PeerSlot(slot, settings.RoomSize, settings.SourceCount, _subscriberMasks))];
        _screenRecoveryFrames = settings.SourceCount > 2 ? new ScreenRecoveryFrame?[settings.RoomSize] : [];

        if (_ownsPionRuntime)
        {
            _pion.Start(settings.UdpPort);
            Volatile.Write(ref _nativeStarted, 1);
        }

        _peerMonitor = Task.Run(() => MonitorPeersAsync(_shutdown.Token));
        _subscriberWorkers = [.. _slots.Select(slot => RunSubscriberAsync(slot, _shutdown.Token))];
    }

    private SfuRoom AcquireLogicalRoom(string roomKey)
    {
        lock (_logicalRoomsGate)
        {
            if (_shutdown.IsCancellationRequested)
                throw new InvalidOperationException("The SFU is shutting down.");
            if (_logicalRooms.TryGetValue(roomKey, out var current))
            {
                current._logicalLeases++;
                return current;
            }
            if (_logicalRooms.Count >= _settings.MaximumRooms)
                throw new InvalidOperationException("The SFU reached its configured logical room limit.");

            var room = new SfuRoom(_settings, _pion, _logger, this, roomKey);
            room._logicalLeases = 1;
            _logicalRooms.Add(roomKey, room);
            return room;
        }
    }

    private async Task ReleaseLogicalRoomAsync(SfuRoom room)
    {
        Task? disposal = null;
        lock (_logicalRoomsGate)
        {
            room._logicalLeases--;
            var roomKey = room._logicalRoomKey!;
            if (room is { _logicalLeases: 0, _connectedPeers: 0, _reservedPeers: 0 } &&
                _logicalRooms.TryGetValue(roomKey, out var current) && ReferenceEquals(room, current))
            {
                _logicalRooms.Remove(roomKey);
                disposal = room.DisposeAsync().AsTask();
                _retiringRooms.Add(room, disposal);
            }
        }
        if (disposal is null) return;
        try
        {
            await disposal.ConfigureAwait(false);
        }
        finally
        {
            lock (_logicalRoomsGate)
            {
                // A snapshot reads either the retiring room or its final totals.
                _retiringRooms.Remove(room);
                if (!_shutdown.IsCancellationRequested)
                {
                    var counters = room.GetLocalSnapshot() with { Subscribers = [] };
                    _retiredRoomCounters = _retiredRoomCounters is null
                        ? counters
                        : AggregateSnapshots(_retiredRoomCounters, [counters], null);
                }
            }
        }
    }

    public RoomSnapshot GetSnapshot()
    {
        var local = GetLocalSnapshot();
        if (!_ownsPionRuntime) return local;

        SfuRoom[] sampledRooms;
        int logicalRoomCount;
        RoomSnapshot? retired;
        lock (_logicalRoomsGate)
        {
            logicalRoomCount = _logicalRooms.Count + 1;
            sampledRooms = [.. _logicalRooms.Values, .. _retiringRooms.Keys];
            retired = _retiredRoomCounters;
        }
        var snapshots = sampledRooms.Select(room => room.GetLocalSnapshot()).ToArray();
        return AggregateSnapshots(local, snapshots, retired) with { LogicalRoomCount = logicalRoomCount };
    }

    private RoomSnapshot GetLocalSnapshot()
    {
        var connectedSlots = _slots.Where(slot => slot.IsConnected)
            .Select(slot => new PeerSnapshot(slot.Index, slot.Handle, slot.Generation,
                slot.OutboundPackets, slot.OutboundDrops, slot.OutboundWriteErrors, slot.QueuedPackets,
                slot.GetCameraLayerPackets()))
            .ToArray();

        return new RoomSnapshot(
            NativeStarted: Volatile.Read(ref _nativeStarted) != 0,
            RoomSize: _slots.Length,
            LogicalRoomCount: 1,
            ConnectedPeers: Volatile.Read(ref _connectedPeers),
            ReservedPeers: Volatile.Read(ref _reservedPeers),
            ActiveNativePeers: PionNativeClient.ActivePeers,
            IngressPackets: Interlocked.Read(ref _inboundPackets),
            RtcpPackets: Interlocked.Read(ref _rtcpPackets),
            ScreenPliEvents: Interlocked.Read(ref _screenPliEvents),
            KeyframeRequests: Interlocked.Read(ref _keyframeRequests),
            KeyframeRequestsAccepted: Interlocked.Read(ref _keyframeRequestsAccepted),
            KeyframeRequestsDeferred: Interlocked.Read(ref _keyframeRequestsDeferred),
            KeyframeRequestErrors: Interlocked.Read(ref _keyframeRequestErrors),
            OutboundPackets: Interlocked.Read(ref _outboundPackets),
            OutboundDrops: Interlocked.Read(ref _outboundDrops),
            OutboundWriteErrors: Interlocked.Read(ref _outboundWriteErrors),
            SlowSubscriberDrops: Interlocked.Read(ref _slowSubscriberDrops),
            StaleSlotPackets: Interlocked.Read(ref _staleSlotPackets),
            NativeIngressDrops: PionNativeClient.IngressDrops,
            SlowSlot: _settings.SlowDelayMs > 0 ? _settings.SlowSlot : null,
            SlowDelayMs: _settings.SlowDelayMs,
            Profile: _settings.Profile,
            Subscribers: connectedSlots);
    }

    internal static RoomSnapshot AggregateSnapshots(RoomSnapshot local, RoomSnapshot[] activeRooms,
        RoomSnapshot? retired)
    {
        var snapshots = activeRooms.AsEnumerable();
        if (retired is not null) snapshots = snapshots.Append(retired);
        var all = snapshots.Prepend(local).ToArray();
        return local with
        {
            ConnectedPeers = all.Sum(snapshot => snapshot.ConnectedPeers),
            ReservedPeers = all.Sum(snapshot => snapshot.ReservedPeers),
            IngressPackets = all.Sum(snapshot => snapshot.IngressPackets),
            RtcpPackets = all.Sum(snapshot => snapshot.RtcpPackets),
            ScreenPliEvents = all.Sum(snapshot => snapshot.ScreenPliEvents),
            KeyframeRequests = all.Sum(snapshot => snapshot.KeyframeRequests),
            KeyframeRequestsAccepted = all.Sum(snapshot => snapshot.KeyframeRequestsAccepted),
            KeyframeRequestsDeferred = all.Sum(snapshot => snapshot.KeyframeRequestsDeferred),
            KeyframeRequestErrors = all.Sum(snapshot => snapshot.KeyframeRequestErrors),
            OutboundPackets = all.Sum(snapshot => snapshot.OutboundPackets),
            OutboundDrops = all.Sum(snapshot => snapshot.OutboundDrops),
            OutboundWriteErrors = all.Sum(snapshot => snapshot.OutboundWriteErrors),
            SlowSubscriberDrops = all.Sum(snapshot => snapshot.SlowSubscriberDrops),
            StaleSlotPackets = all.Sum(snapshot => snapshot.StaleSlotPackets),
            Subscribers = CopySubscribers(local, activeRooms)
        };
    }

    private static PeerSnapshot[] CopySubscribers(RoomSnapshot local, RoomSnapshot[] activeRooms)
    {
        var count = checked(local.Subscribers.Length + activeRooms.Sum(room => room.Subscribers.Length));
        if (count == 0) return [];

        var subscribers = new PeerSnapshot[count];
        local.Subscribers.CopyTo(subscribers, 0);
        var offset = local.Subscribers.Length;
        foreach (var room in activeRooms)
        {
            room.Subscribers.CopyTo(subscribers, offset);
            offset += room.Subscribers.Length;
        }
        return subscribers;
    }

    private async ValueTask<PeerSlot?> TryReserveSlotAsync(int requestedSlot, bool gatewayMode,
        CancellationToken cancellationToken)
    {
        if ((uint)requestedSlot >= (uint)_slots.Length)
            throw new InvalidOperationException("The requested slot is outside the configured room.");

        var slot = _slots[requestedSlot];
        // Leave time for ICE exchange within the gateway's 20-second handshake.
        var reserved = gatewayMode
            ? await slot.TryReserveGatewayAsync(TimeSpan.FromSeconds(5), cancellationToken)
                .ConfigureAwait(false)
            : slot.TryReserve();
        if (!reserved) return null;
        Interlocked.Increment(ref _reservedPeers);
        return slot;
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeLock)
        {
            _disposeTask ??= StopCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    private async Task StopCoreAsync()
    {
        try
        {
            if (_ownsPionRuntime)
            {
                SfuRoom[] logicalRooms;
                Task[] pendingDisposals;
                await _shutdown.CancelAsync().ConfigureAwait(false);
                lock (_logicalRoomsGate)
                {
                    logicalRooms = [.. _logicalRooms.Values];
                    _logicalRooms.Clear();
                    pendingDisposals = [.. _retiringRooms.Values];
                }
                if (pendingDisposals.Length > 0)
                    await Task.WhenAll(pendingDisposals).ConfigureAwait(false);
                foreach (var logicalRoom in logicalRooms)
                    await logicalRoom.DisposeAsync().ConfigureAwait(false);
            }
            else
                await _shutdown.CancelAsync().ConfigureAwait(false);
            try
            {
                await _peerMonitor.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                foreach (var slot in _slots)
                    slot.CompleteQueue();
            }

            try
            {
                await Task.WhenAll(_subscriberWorkers).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            foreach (var slot in _slots)
            {
                var handle = slot.Handle;
                if (handle <= 0 || !slot.Release(handle)) continue;
                try
                {
                    ClosePeer(handle);
                }
                finally
                {
                    slot.FinishRelease(handle);
                }
            }

            if (_nativeRoomHandle > 0)
            {
                try { PionNativeClient.CloseRoom(_nativeRoomHandle); }
                catch (InvalidOperationException) when (_root._shutdown.IsCancellationRequested) { }
            }
            LogOutboundDrops();
        }
        finally
        {
            try
            {
                if (_ownsPionRuntime) _pion.Stop();
            }
            finally
            {
                if (_ownsPionRuntime) Volatile.Write(ref _nativeStarted, 0);
                _shutdown.Dispose();
            }
        }
    }

    private void ClosePeer(long handle)
    {
        _pion.UnregisterPacketHandler(handle);
        try
        {
            PionNativeClient.ClosePeer(handle);
        }
        catch (InvalidOperationException)
        {
        }
    }
}
