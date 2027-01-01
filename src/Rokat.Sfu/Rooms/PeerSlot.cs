using System.Diagnostics;
using System.Net.WebSockets;
using System.Threading.Channels;
using Rokat.Sfu.Media;

namespace Rokat.Sfu.Rooms;

/// <summary>Tracks one room slot, its queue, peer generation, and RTP continuity across reconnects.</summary>
internal sealed partial class PeerSlot(int index, int roomSize, int sourceCount, long[] subscriberMasks)
{
    private const int MaximumQueueLength = 128;
    private const int ReservedAudioPackets = 16;
    private const int MinimumScreenPacingBurstBytes = 3 * 1500;
    private const int MaximumScreenPacingBurstBytes = 32 * 1024;
    private static readonly long MaximumPacketAgeTicks = 2 * Stopwatch.Frequency;
    private readonly Lock _stateLock = new();
    private readonly Lock _rtpLock = new();
    private readonly Queue<OutboundPacket> _audioQueue = new();
    private readonly Queue<OutboundPacket> _videoQueue = new();
    private readonly Queue<OutboundPacket> _cameraQueue = new();
    private int _nonScreenQueuedPackets;
    private int _queuedVideoBytes;

    private readonly Channel<byte> _queueReady = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        AllowSynchronousContinuations = false
    });

    private readonly bool[] _publications = new bool[sourceCount];
    private readonly long[] _publicationRevisions = new long[sourceCount];
    private readonly bool[] _subscriptions = new bool[roomSize * sourceCount];
    private readonly long[] _subscriptionEpochs = new long[roomSize * sourceCount];
    private readonly long[] _subscriptionRevisions = new long[roomSize * sourceCount];
    private readonly RtpContinuity[] _rtpContinuity = [.. Enumerable.Range(0, sourceCount).Select(_ => new RtpContinuity())];
    private readonly CameraForwardingState?[] _camera = sourceCount > 3 ? new CameraForwardingState?[roomSize] : [];
    private readonly long[] _cameraLayerPackets = sourceCount > 3 ? new long[9] : [];
    private readonly long[] _activeScreenFrameIds = new long[roomSize];
    private int _screenTargetBitrateKbps;
    private ScreenVideoCodec _screenCodec = ScreenVideoCodec.Av1;
    private bool _reserved;
    private bool _connected;
    private TaskCompletionSource? _slotReleased;
    private WebSocket? _signalingSocket;
    private long _handle;
    private long _closingHandle;
    private long _generation;
    private long _epoch;
    private bool _epochBound;
    private bool _dequeuedAudioWithVideoPending;
    private int _screenPacingRateKbps;
    private double _screenPacingTokens = MinimumScreenPacingBurstBytes;
    private long _screenPacingUpdatedAt;
    private long _screenPacingExpiresAt;
    private int _screenPacingNetworkEpoch;
    private Timer? _screenPacingTimer;
    private int _screenPacingBurstBytes = MinimumScreenPacingBurstBytes;
    private bool _screenPacingWaiting;
    private bool _queueCompleted;
    private long _outboundPackets;
    private long _outboundDrops;
    private long _outboundWriteErrors;

    public int Index { get; } = index;
    private int SourceCount { get; } = sourceCount;
    public long Handle { get { lock (_stateLock) return _handle; } }
    public long Generation { get { lock (_stateLock) return _generation; } }
    public long Epoch { get { lock (_stateLock) return _epoch; } }
    public bool EpochBound { get { lock (_stateLock) return _epochBound; } }
    public bool IsConnected { get { lock (_stateLock) return _connected; } }
    public int QueuedPackets { get { lock (_stateLock) return _audioQueue.Count + _videoQueue.Count + _cameraQueue.Count; } }
    public long OutboundPackets => Interlocked.Read(ref _outboundPackets);
    public long OutboundDrops => Interlocked.Read(ref _outboundDrops);
    public long OutboundWriteErrors => Interlocked.Read(ref _outboundWriteErrors);
    public ScreenVideoCodec ScreenCodec { get { lock (_stateLock) return _screenCodec; } }

    public bool TryReserve()
    {
        lock (_stateLock) return TryReserveLocked();
    }

    private bool TryReserveLocked()
    {
        if (_queueCompleted || _reserved || _connected) return false;
        _reserved = true;
        return true;
    }

    /// <summary>Waits for the preceding gateway connection to finish closing its native peer.</summary>
    public async ValueTask<bool> TryReserveGatewayAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            Task released;
            TimeSpan remaining;
            lock (_stateLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                remaining = timeout - Stopwatch.GetElapsedTime(started);
                if (_queueCompleted || remaining <= TimeSpan.Zero) return false;
                if (TryReserveLocked()) return true;
                // Different sockets can reach the SFU out of order. Each waits on its own cancellation token.
                released = (_slotReleased ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }

            try
            {
                await released.WaitAsync(remaining, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return false;
            }
        }
    }

    private void SignalSlotReleasedLocked()
    {
        _slotReleased?.TrySetResult();
        _slotReleased = null;
    }

    /// <summary>Gateway peers start with every source and subscription disabled until explicitly authorized.</summary>
    public void Activate(long handle, long generation, WebSocket signalingSocket, long? gatewayEpoch = null)
    {
        lock (_stateLock)
        {
            if (!_reserved || _connected) throw new InvalidOperationException("The room slot is not reserved.");
            _reserved = false;
            _connected = true;
            _signalingSocket = signalingSocket;
            _handle = handle;
            _generation = generation;
            _epoch = gatewayEpoch ?? 0;
            _epochBound = gatewayEpoch.HasValue;
            _screenTargetBitrateKbps = 0;
            _screenPacingRateKbps = 0;
            _screenPacingTokens = MinimumScreenPacingBurstBytes;
            _screenPacingUpdatedAt = Stopwatch.GetTimestamp();
            _screenPacingExpiresAt = 0;
            _screenPacingNetworkEpoch = 0;
            _screenPacingBurstBytes = MinimumScreenPacingBurstBytes;
            _screenPacingWaiting = false;
            _screenCodec = ScreenVideoCodec.Av1;
            Array.Fill(_publications, !_epochBound);
            for (var source = 0; source < SourceCount; source++) _publicationRevisions[source]++;
            Array.Clear(_subscriptions);
            Array.Clear(_subscriptionEpochs);
            Array.Clear(_camera);
            Array.Clear(_screenRecovery);
            Array.Clear(_cameraLayerPackets);
            for (var publisher = 0; publisher < _subscriptions.Length / SourceCount; publisher++)
            {
                var subscribed = !_epochBound && publisher != Index;
                if (subscribed)
                    UpdateSubscriptionMask(publisher * SourceCount, true);
                _subscriptions[publisher * SourceCount] = subscribed;
                _subscriptionRevisions[publisher * SourceCount]++;
                for (var source = 1; source < SourceCount; source++)
                    _subscriptionRevisions[publisher * SourceCount + source]++;
            }
        }
    }

    public bool CancelReservation()
    {
        lock (_stateLock)
        {
            if (!_reserved || _closingHandle != 0) return false;
            _reserved = false;
            SignalSlotReleasedLocked();
            return true;
        }
    }

    public bool Release(long handle) => Release(handle, out _);

    public bool Release(long handle, out WebSocket? signalingSocket)
    {
        lock (_stateLock)
        {
            signalingSocket = null;
            if (!_connected || _handle != handle) return false;
            _connected = false;
            for (var index = 0; index < _subscriptions.Length; index++)
            {
                if (!_subscriptions[index]) continue;
                UpdateSubscriptionMask(index, false);
            }
            signalingSocket = _signalingSocket;
            _signalingSocket = null;
            _handle = 0;
            _reserved = true;
            _closingHandle = handle;
            return true;
        }
    }

    public void FinishRelease(long handle)
    {
        lock (_stateLock)
        {
            if (!_reserved || _closingHandle != handle) return;
            _reserved = false;
            _closingHandle = 0;
            SignalSlotReleasedLocked();
        }
    }

    public bool TryGetPublication(long handle, int sourceKind, out bool enabled, out long generation,
        out long revision)
    {
        lock (_stateLock)
        {
            generation = _generation;
            revision = (uint)sourceKind < (uint)SourceCount ? _publicationRevisions[sourceKind] : 0;
            enabled = (uint)sourceKind < (uint)SourceCount && _publications[sourceKind];
            return _connected && _handle == handle && (uint)sourceKind < (uint)SourceCount;
        }
    }

    public bool TrySetPublication(long handle, int sourceKind, bool enabled, int? screenTargetBitrateKbps = null,
        ScreenVideoCodec? screenCodec = null)
    {
        lock (_stateLock)
        {
            if (!_connected || _handle != handle || (uint)sourceKind >= (uint)SourceCount) return false;
            if (sourceKind == 2 && screenTargetBitrateKbps is < 1 or > 25_000)
                return false;

            var changed = _publications[sourceKind] != enabled;
            _publications[sourceKind] = enabled;
            if (sourceKind == 2)
            {
                if (screenCodec is { } codec && _screenCodec != codec)
                {
                    _screenCodec = codec;
                    changed = true;
                }
                var nextTarget = !enabled ? 0 : screenTargetBitrateKbps ??
                    (changed ? 0 : _screenTargetBitrateKbps);
                if (_screenTargetBitrateKbps != nextTarget)
                {
                    _screenTargetBitrateKbps = nextTarget;
                    changed = true;
                }
            }
            if (changed)
                _publicationRevisions[sourceKind]++;
            return true;
        }
    }

    public int ScreenTargetBitrateKbps
    {
        get { lock (_stateLock) return _screenTargetBitrateKbps; }
    }

    public void SetScreenPacingRate(long handle, int networkEpoch, int bitrateKbps, TimeSpan validity,
        int burstMilliseconds = 2)
    {
        lock (_stateLock)
        {
            if (!_connected || _handle != handle) return;
            var now = Stopwatch.GetTimestamp();
            var continuing = _screenPacingNetworkEpoch == networkEpoch && now < _screenPacingExpiresAt;
            if (continuing) RefillScreenPacingTokens(now);
            var nextRateKbps = Math.Max(0, bitrateKbps);
            var nextBurstBytes = Math.Clamp(
                (int)Math.Ceiling(nextRateKbps * 125d * Math.Max(0, burstMilliseconds) / 1000d),
                MinimumScreenPacingBurstBytes, MaximumScreenPacingBurstBytes);
            var pacingChanged = _screenPacingNetworkEpoch != networkEpoch ||
                                _screenPacingRateKbps != nextRateKbps ||
                                _screenPacingBurstBytes != nextBurstBytes;
            _screenPacingNetworkEpoch = networkEpoch;
            _screenPacingRateKbps = nextRateKbps;
            // Allow bounded catch-up for upstream-paced RTP without releasing a large
            // datagram burst after idle time.
            _screenPacingBurstBytes = nextBurstBytes;
            _screenPacingTokens = continuing ? Math.Min(_screenPacingTokens, _screenPacingBurstBytes) : _screenPacingBurstBytes;
            _screenPacingUpdatedAt = now;
            _screenPacingExpiresAt = _screenPacingRateKbps > 0
                ? _screenPacingUpdatedAt + (long)(validity.TotalSeconds * Stopwatch.Frequency) : 0;
            if (!(pacingChanged && _screenPacingWaiting)) return;

            _screenPacingWaiting = false;
            _screenPacingTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            _queueReady.Writer.TryWrite(0);
        }
    }

    public bool TrySetSubscription(long handle, int publisherSlot, int sourceKind, bool enabled,
        long publisherEpoch, int cameraSpatialLayer)
    {
        lock (_stateLock)
        {
            if (!_connected || _handle != handle || publisherSlot == Index ||
                (uint)publisherSlot >= (uint)(_subscriptions.Length / SourceCount) ||
                (uint)sourceKind >= (uint)SourceCount) return false;
            if (enabled && _epochBound && publisherEpoch <= 0) return false;
            var index = publisherSlot * SourceCount + sourceKind;
            var expectedEpoch = enabled && _epochBound ? publisherEpoch : 0;
            if (_subscriptions[index] != enabled || _subscriptionEpochs[index] != expectedEpoch)
            {
                if (enabled) UpdateSubscriptionMask(index, true);
                _subscriptions[index] = enabled;
                _subscriptionEpochs[index] = expectedEpoch;
                _subscriptionRevisions[index]++;
                if (!enabled) UpdateSubscriptionMask(index, false);
                switch (sourceKind)
                {
                    case 2:
                        _screenRecovery[publisherSlot] = default;
                        break;
                    case 3 when _camera[publisherSlot] is { } state:
                        state.SetLimit(cameraSpatialLayer, newSubscription: true);
                        break;
                }
            }
            if (sourceKind == 3 && enabled)
                (_camera[publisherSlot] ??= new CameraForwardingState()).SetLimit(cameraSpatialLayer,
                    newSubscription: false);
            return true;
        }
    }

    private void UpdateSubscriptionMask(int subscriptionIndex, bool enabled)
    {
        var mask = 1L << Index;
        if (enabled) Interlocked.Or(ref subscriberMasks[subscriptionIndex], mask);
        else Interlocked.And(ref subscriberMasks[subscriptionIndex], ~mask);
    }

    public void RecordCameraLoss(long handle, int publisherSlot, long publisherEpoch, byte fractionLost)
    {
        lock (_stateLock)
        {
            if (!_connected || _handle != handle || (uint)publisherSlot >= (uint)_camera.Length) return;
            var index = publisherSlot * SourceCount + 3;
            if (_subscriptions[index] && _subscriptionEpochs[index] == publisherEpoch)
                _camera[publisherSlot]?.RecordLoss(fractionLost);
        }
    }

    public bool MatchesPublication(long handle, long generation, int sourceKind, long revision)
    {
        lock (_stateLock) return _connected && _handle == handle && _generation == generation &&
            (uint)sourceKind < (uint)SourceCount && _publications[sourceKind] &&
            _publicationRevisions[sourceKind] == revision;
    }

    public bool MatchesSubscription(long handle, int publisherSlot, int sourceKind, long? revision,
        long publisherEpoch) =>
        TryGetSubscriptionRevision(handle, publisherSlot, sourceKind, publisherEpoch, out var currentRevision) &&
        (revision is null || revision.Value == currentRevision);

    public bool TryGetSubscriptionRevision(long handle, int publisherSlot, int sourceKind, long publisherEpoch,
        out long revision)
    {
        lock (_stateLock)
        {
            revision = 0;
            if (!_connected || _handle != handle || (uint)publisherSlot >= (uint)(_subscriptions.Length / SourceCount) ||
                (uint)sourceKind >= (uint)SourceCount) return false;
            var index = publisherSlot * SourceCount + sourceKind;
            if (!_subscriptions[index] || _subscriptionEpochs[index] != publisherEpoch) return false;
            revision = _subscriptionRevisions[index];
            return true;
        }
    }

    public QueuePushResult TryEnqueue(ref OutboundPacket packet, ReadOnlySpan<byte> input, RtpTranslation translation,
        out int droppedPackets, out bool requestKeyframe)
    {
        lock (_stateLock)
        {
            droppedPackets = 0;
            requestKeyframe = false;
            if (!_connected || (uint)packet.SourceKind >= (uint)SourceCount) return QueuePushResult.NotConnected;

            if (packet.SourceKind == 2) return QueuePushResult.Filtered;
            var subscriptionIndex = packet.SourceSlot * SourceCount + packet.SourceKind;
            if (!_subscriptions[subscriptionIndex] ||
                _subscriptionEpochs[subscriptionIndex] != packet.PublisherEpoch) return QueuePushResult.NotConnected;

            CameraForwardingState? camera = null;
            ushort? sequence = null;
            bool? marker = null;
            if (packet.SourceKind == 3)
            {
                camera = _camera[packet.SourceSlot];
                if (camera is null || !camera.TrySelect(packet.PublisherGeneration, packet.PublicationRevision,
                        translation.SequenceNumber,
                        packet.CameraMark, out var outputSequence, out var outputMarker))
                    return QueuePushResult.Filtered;
                sequence = outputSequence;
                marker = outputMarker;
            }

            var audio = packet.SourceKind < 2;
            var queuedNonScreen = _nonScreenQueuedPackets;
            if (_queueCompleted || queuedNonScreen >= MaximumQueueLength ||
                (!audio && queuedNonScreen - _audioQueue.Count >= MaximumQueueLength - ReservedAudioPackets))
            {
                if (camera is not null)
                {
                    if (_queueCompleted) camera.Invalidate();
                    else requestKeyframe = camera.InvalidateForQueueOverflow(Stopwatch.GetTimestamp());
                }

                droppedPackets = 1;
                RecordDrop(_queueCompleted ? OutboundRtpDropReason.QueueClosed : OutboundRtpDropReason.QueueOverflow,
                    1, packet, translation.Timestamp);
                return QueuePushResult.Full;
            }

            // The native read buffer is reused. Copy only when a subscriber can queue the packet.
            if (packet.Payload.Length == 0) packet = packet.WithPayload(input, translation);

            var assignedPacket = packet with
            {
                SubscriberHandle = _handle,
                SubscriptionRevision = _subscriptionRevisions[subscriptionIndex],
                OutputSequence = sequence,
                OutputMarker = marker
            };
            (audio ? _audioQueue : _cameraQueue).Enqueue(assignedPacket);
            _nonScreenQueuedPackets++;
            if (!audio) _queuedVideoBytes += assignedPacket.Payload.Length;
            if (_audioQueue.Count + _videoQueue.Count + _cameraQueue.Count == 1 || _screenPacingWaiting)
                _queueReady.Writer.TryWrite(0);
            return QueuePushResult.Enqueued;
        }
    }

    public ValueTask<bool> WaitForQueuedPacketsAsync() => _queueReady.Reader.WaitToReadAsync();

    public bool TryDequeue(out OutboundPacket packet, out int expiredPackets, long sendDelayTicks = 0)
    {
        lock (_stateLock)
        {
            // Clear expired heads before spending a send turn on either queue.
            var cutoff = Stopwatch.GetTimestamp() - MaximumPacketAgeTicks + sendDelayTicks;
            expiredPackets = DiscardExpiredPackets(_audioQueue, cutoff) + DiscardExpiredPackets(_videoQueue, cutoff) +
                             DiscardExpiredPackets(_cameraQueue, cutoff);
            var videoPending = _videoQueue.Count != 0 || _cameraQueue.Count != 0;
            bool dequeued;
            var chooseVideo = videoPending && (_audioQueue.Count == 0 || _dequeuedAudioWithVideoPending);
            var chooseCamera = _cameraQueue.TryPeek(out var cameraHead) &&
                               (!_videoQueue.TryPeek(out var screenHead) || cameraHead.QueuedAt < screenHead.QueuedAt);
            if (chooseVideo && !chooseCamera && IsScreenPacingLimited(_videoQueue.Peek()))
            {
                var waitTicks = ScreenPacingWaitTicks(_videoQueue.Peek());
                if (waitTicks > 0)
                {
                    if (_cameraQueue.Count != 0)
                    {
                        chooseCamera = true;
                    }
                    else if (_audioQueue.Count == 0)
                    {
                        ArmScreenPacingTimer(waitTicks);
                        _queueReady.Reader.TryRead(out _);
                        packet = default;
                        return false;
                    }

                    else chooseVideo = false;
                }
            }

            if (chooseVideo)
            {
                packet = (chooseCamera ? _cameraQueue : _videoQueue).Dequeue();
                _queuedVideoBytes -= packet.Payload.Length;
                if (packet.SourceKind != 2) _nonScreenQueuedPackets--;
                if (packet.SourceKind == 2 && _activeScreenFrameIds[packet.SourceSlot] != packet.ScreenFrameId)
                    _activeScreenFrameIds[packet.SourceSlot] = packet.ScreenFrameId;
                _dequeuedAudioWithVideoPending = false;
                dequeued = true;
            }
            else
            {
                dequeued = _audioQueue.TryDequeue(out packet);
                if (dequeued) _nonScreenQueuedPackets--;
                _dequeuedAudioWithVideoPending = dequeued && videoPending;
            }

            // Keep one readiness signal for the queue, including arrivals while the sender is busy.
            if (_audioQueue.Count == 0 && _videoQueue.Count == 0 && _cameraQueue.Count == 0)
                _queueReady.Reader.TryRead(out _);
            return dequeued;
        }
    }

    private bool IsScreenPacingLimited(in OutboundPacket packet)
    {
        if (packet.SourceKind != 2 || _screenPacingRateKbps <= 0) return false;
        if (!MatchesCurrentScreenSubscription(packet)) return false;
        if (Stopwatch.GetTimestamp() < _screenPacingExpiresAt) return true;
        _screenPacingRateKbps = 0;
        return false;
    }

    private bool MatchesCurrentScreenSubscription(in OutboundPacket packet)
    {
        if (packet.SubscriberHandle != _handle ||
            (uint)packet.SourceSlot >= (uint)(_subscriptions.Length / SourceCount)) return false;
        var index = packet.SourceSlot * SourceCount + packet.SourceKind;
        return _subscriptions[index] && _subscriptionEpochs[index] == packet.PublisherEpoch &&
               _subscriptionRevisions[index] == packet.SubscriptionRevision;
    }

    private void RefillScreenPacingTokens(long now)
    {
        var elapsedTicks = Math.Max(0, now - _screenPacingUpdatedAt);
        _screenPacingTokens = Math.Min(_screenPacingBurstBytes,
            _screenPacingTokens + elapsedTicks * (double)_screenPacingRateKbps * 125 / Stopwatch.Frequency);
        _screenPacingUpdatedAt = now;
    }

    private long ScreenPacingWaitTicks(in OutboundPacket packet)
    {
        RefillScreenPacingTokens(Stopwatch.GetTimestamp());
        var missingBytes = packet.Payload.Length - _screenPacingTokens;
        return missingBytes <= 0
            ? 0
            : (long)Math.Ceiling(missingBytes * Stopwatch.Frequency / ((double)_screenPacingRateKbps * 125));
    }

    private void ArmScreenPacingTimer(long waitTicks)
    {
        if (_queueCompleted) return;
        _screenPacingTimer ??= new Timer(ScreenPacingTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);
        var milliseconds = Math.Max(1, (int)Math.Ceiling(waitTicks * 1000d / Stopwatch.Frequency));
        _screenPacingWaiting = true;
        _screenPacingTimer.Change(milliseconds, Timeout.Infinite);
    }

    private void ScreenPacingTimerElapsed(object? state)
    {
        lock (_stateLock)
        {
            if (_queueCompleted || (_audioQueue.Count == 0 && _videoQueue.Count == 0 && _cameraQueue.Count == 0)) return;

            _screenPacingWaiting = false;
            _queueReady.Writer.TryWrite(0);
        }
    }

    public static bool IsPacketExpired(long queuedAt) => Stopwatch.GetTimestamp() - queuedAt > MaximumPacketAgeTicks;

    private int DiscardExpiredPackets(Queue<OutboundPacket> queue, long cutoff)
    {
        var discarded = 0;
        while (queue.TryPeek(out var packet) && packet.QueuedAt < cutoff && !IsScreenFrameActive(packet))
        {
            queue.Dequeue();
            if (packet.SourceKind >= 2) _queuedVideoBytes -= packet.Payload.Length;
            if (packet.SourceKind != 2)
            {
                _nonScreenQueuedPackets--;
                RecordDrop(OutboundRtpDropReason.PacketExpired, 1, packet);
            }

            discarded += packet.SourceKind == 2 ? DropExpiredPacket(packet, cutoff) : 1;
        }

        return discarded;
    }

    public void CompleteQueue()
    {
        lock (_stateLock)
        {
            _queueCompleted = true;
            SignalSlotReleasedLocked();
            _screenPacingTimer?.Dispose();
            _screenPacingTimer = null;
            _queueReady.Writer.TryComplete();
        }
    }

    public void RecordSent(in OutboundPacket packet)
    {
        Interlocked.Increment(ref _outboundPackets);
        if (packet.CameraMark is { } layer)
            Interlocked.Increment(ref _cameraLayerPackets[layer.Spatial * 3 + layer.Temporal]);
        if (packet.SourceKind != 2) return;

        // The single subscriber worker charges only packets accepted by the transport.
        lock (_stateLock)
        {
            if ((packet.Payload[1] & 0x80) != 0 && _activeScreenFrameIds[packet.SourceSlot] == packet.ScreenFrameId)
                _activeScreenFrameIds[packet.SourceSlot] = 0;
            if (!(_screenPacingRateKbps > 0 && _handle == packet.SubscriberHandle)) return;

            RefillScreenPacingTokens(Stopwatch.GetTimestamp());
            _screenPacingTokens = Math.Max(0, _screenPacingTokens - packet.Payload.Length);
        }
    }

    public long[] GetCameraLayerPackets()
    {
        var counts = new long[_cameraLayerPackets.Length];
        for (var index = 0; index < counts.Length; index++) counts[index] = Interlocked.Read(ref _cameraLayerPackets[index]);
        return counts;
    }
    public void RecordWriteError() => Interlocked.Increment(ref _outboundWriteErrors);

    public RtpTranslation Translate(long generation, int sourceKind, uint ssrc, ushort sequenceNumber,
        uint timestamp, uint timestampStep)
    {
        lock (_rtpLock)
        {
            var continuity = _rtpContinuity[sourceKind];
            if (continuity.PublisherGeneration != generation || continuity.PublisherSsrc != ssrc)
            {
                if (continuity.PublisherSsrc.HasValue)
                {
                    continuity.SequenceOffset = unchecked((ushort)(continuity.LastTranslatedSequence + 1 - sequenceNumber));
                    continuity.TimestampOffset = unchecked(continuity.LastTranslatedTimestamp + timestampStep - timestamp);
                }
                else
                {
                    continuity.SequenceOffset = 0;
                    continuity.TimestampOffset = 0;
                }

                continuity.PublisherGeneration = generation;
                continuity.PublisherSsrc = ssrc;
            }

            var translatedSequence = unchecked((ushort)(sequenceNumber + continuity.SequenceOffset));
            var translatedTimestamp = unchecked(timestamp + continuity.TimestampOffset);
            if (!continuity.HasTranslatedPacket)
                continuity.HasTranslatedPacket = true;
            else
            {
                var sequenceAdvance = unchecked((ushort)(translatedSequence - continuity.LastTranslatedSequence));
                if (sequenceAdvance is <= 0 or >= 32768)
                    return new RtpTranslation(translatedSequence, translatedTimestamp);
            }

            continuity.LastTranslatedSequence = translatedSequence;
            continuity.LastTranslatedTimestamp = translatedTimestamp;
            return new RtpTranslation(translatedSequence, translatedTimestamp);
        }
    }
}
