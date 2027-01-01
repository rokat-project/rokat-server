using System.Buffers.Binary;
using System.Diagnostics;

namespace Rokat.Sfu.Rooms;

/// <summary>Admits complete screen frames and requests a new reference frame after queue pressure.</summary>
internal sealed partial class PeerSlot
{
    private static readonly long ScreenRecoveryRequestInterval = Stopwatch.Frequency / 2;
    private readonly ScreenRecoveryState[] _screenRecovery = sourceCount > 2 ? new ScreenRecoveryState[roomSize] : [];

    public bool TryGetScreenPublication(out int bitrateKbps, out ScreenBitrateEstimator.PublisherKey key)
    {
        lock (_stateLock)
        {
            bitrateKbps = _screenTargetBitrateKbps;
            key = default;
            if (!_connected || _handle <= 0 || bitrateKbps <= 0 || !_publications[2]) return false;
            key = new ScreenBitrateEstimator.PublisherKey(Index, _handle, _epoch, _generation, _publicationRevisions[2]);
            return true;
        }
    }

    public (int Dropped, bool RequestKeyframe, bool QueuePressure, long ViewerHandle, long SubscriptionRevision)
        TryEnqueueScreenFrame(in OutboundPacket lastPacket, ReadOnlySpan<OutboundPacket> frame, bool keyframe, bool oversizedFrame,
        int framePackets, int frameBytes, uint timestamp)
    {
        lock (_stateLock)
        {
            var subscriptionIndex = lastPacket.SourceSlot * SourceCount + 2;
            if (_queueCompleted || !_connected || lastPacket.SourceKind != 2 ||
                !_subscriptions[subscriptionIndex] ||
                _subscriptionEpochs[subscriptionIndex] != lastPacket.PublisherEpoch)
                return default;

            ref var state = ref _screenRecovery[lastPacket.SourceSlot];
            if (!state.Matches(lastPacket))
            {
                state = new ScreenRecoveryState
                {
                    PublisherHandle = lastPacket.PublisherHandle,
                    PublisherGeneration = lastPacket.PublisherGeneration,
                    PublisherEpoch = lastPacket.PublisherEpoch,
                    PublicationRevision = lastPacket.PublicationRevision,
                    NeedKeyframe = true
                };
            }

            if (oversizedFrame || frame.IsEmpty || frame.Length != framePackets)
            {
                var reason = oversizedFrame
                    ? OutboundRtpDropReason.RecoveryFrameOversized
                    : OutboundRtpDropReason.RecoveryFrameIncomplete;
                RecordDrop(reason, framePackets, lastPacket, timestamp, framePackets);
                state.NeedKeyframe = true;
                return (framePackets, RequestKeyframeIfDue(ref state), oversizedFrame, _handle,
                    _subscriptionRevisions[subscriptionIndex]);
            }

            var frameSsrc = BinaryPrimitives.ReadUInt32BigEndian(frame[0].Payload.AsSpan(8, 4));
            var needsReference = state.NeedKeyframe || state.Ssrc != frameSsrc ||
                                 !NextScreenSequence(state.LastSequence, frame[0]);
            if (needsReference && !keyframe)
            {
                RecordDrop(OutboundRtpDropReason.RecoveryAwaitingKeyframe, framePackets, lastPacket, timestamp,
                    framePackets);
                state.NeedKeyframe = true;
                return (framePackets, RequestKeyframeIfDue(ref state), false, _handle,
                    _subscriptionRevisions[subscriptionIndex]);
            }

            if (ExceededScreenLimit(frame, frameBytes, out var ageSeconds, out var pacingSeconds) is { } limit)
            {
                var deadline = limit == ScreenQueueLimit.Deadline;
                var rejection = new ScreenQueueRejection(limit, frameBytes, _queuedVideoBytes,
                    Stopwatch.GetElapsedTime(frame[0].QueuedAt, frame[^1].QueuedAt).TotalMilliseconds,
                    deadline ? ageSeconds * 1000 : null, deadline ? pacingSeconds * 1000 : null);
                RecordDrop(OutboundRtpDropReason.ScreenQueueOverflow, framePackets, lastPacket, timestamp, framePackets,
                    screenRejection: rejection);
                state.NeedKeyframe = true;
                return (framePackets, RequestKeyframeIfDue(ref state), true, _handle,
                    _subscriptionRevisions[subscriptionIndex]);
            }

            for (var index = 0; index < frame.Length; index++)
                _videoQueue.Enqueue(frame[index] with
                {
                    SubscriberHandle = _handle,
                    SubscriptionRevision = _subscriptionRevisions[subscriptionIndex],
                    RecoveredScreenFrame = needsReference && index == 0,
                    ScreenFrameId = lastPacket.ScreenFrameId,
                    ScreenKeyframeStart = keyframe && index == 0
                });
            _queuedVideoBytes += frameBytes;
            state.NeedKeyframe = false;
            state.LastSequence = ReadScreenSequence(frame[^1]);
            state.Ssrc = frameSsrc;

            if (_videoQueue.Count == frame.Length && _audioQueue.Count == 0 && _cameraQueue.Count == 0)
                _queueReady.Writer.TryWrite(0);
            return default;
        }
    }

    private static bool RequestKeyframeIfDue(ref ScreenRecoveryState state)
    {
        var now = Stopwatch.GetTimestamp();
        if (now < state.NextKeyframeRequest) return false;
        state.NextKeyframeRequest = now + ScreenRecoveryRequestInterval;
        return true;
    }

    private ScreenQueueLimit? ExceededScreenLimit(ReadOnlySpan<OutboundPacket> frame, int frameBytes,
        out double ageSeconds, out double pacingSeconds)
    {
        const double maximumQueueSeconds = 0.250;
        ageSeconds = pacingSeconds = 0;
        if (frameBytes < 0) return ScreenQueueLimit.ByteCount;
        var queuedScreenPackets = _videoQueue.Count + _cameraQueue.Count + _audioQueue.Count - _nonScreenQueuedPackets;
        if (queuedScreenPackets + frame.Length > ScreenRecoveryFrame.MaximumFragments) return ScreenQueueLimit.PacketCount;

        var totalBytes = _queuedVideoBytes + frameBytes;
        if (totalBytes > ScreenRecoveryFrame.MaximumFrameBytes) return ScreenQueueLimit.ByteCount;

        var now = Stopwatch.GetTimestamp();
        var oldest = _videoQueue.TryPeek(out var head) ? Math.Min(head.QueuedAt, frame[0].QueuedAt) : frame[0].QueuedAt;
        if (_cameraQueue.TryPeek(out var cameraHead)) oldest = Math.Min(oldest, cameraHead.QueuedAt);
        ageSeconds = Stopwatch.GetElapsedTime(oldest, now).TotalSeconds;
        if (_screenPacingRateKbps > 0 && now < _screenPacingExpiresAt)
        {
            RefillScreenPacingTokens(now);
            var availableCatchUpBytes = Math.Max(0, _screenPacingTokens - MinimumScreenPacingBurstBytes);
            var bytesBeyondBurst = Math.Max(0, totalBytes - availableCatchUpBytes);
            pacingSeconds = bytesBeyondBurst / (_screenPacingRateKbps * 125d);
        }

        return ageSeconds + pacingSeconds > maximumQueueSeconds ? ScreenQueueLimit.Deadline : null;
    }

    public bool IsScreenFrameActive(in OutboundPacket packet)
    {
        lock (_stateLock)
        {
            return packet.SourceKind == 2 && packet.ScreenFrameId != 0 &&
                   (uint)packet.SourceSlot < (uint)_activeScreenFrameIds.Length &&
                   _activeScreenFrameIds[packet.SourceSlot] == packet.ScreenFrameId;
        }
    }

    public int DropRecoveredScreenTail(in OutboundPacket packet) =>
        DropScreenFrameTail(packet, expired: false);

    public int DropExpiredPacket(in OutboundPacket packet, long? cutoff = null) =>
        DropScreenFrameTail(packet, expired: true, expirationCutoff: cutoff);

    private int DropScreenFrameTail(in OutboundPacket packet, bool expired, long? expirationCutoff = null)
    {
        lock (_stateLock)
        {
            if (expired) RecordDrop(OutboundRtpDropReason.PacketExpired, 1, packet);
            if ((uint)packet.SourceSlot < (uint)_activeScreenFrameIds.Length &&
                _activeScreenFrameIds[packet.SourceSlot] == packet.ScreenFrameId)
                _activeScreenFrameIds[packet.SourceSlot] = 0;
            var cutoff = expirationCutoff ?? Stopwatch.GetTimestamp() - MaximumPacketAgeTicks;
            var removed = RemoveQueuedScreenFrame(packet, expired
                    ? OutboundRtpDropReason.RecoveryTailExpired
                    : OutboundRtpDropReason.RecoveryTailWriteError,
                cutoff);
            return removed + (expired ? 1 : 0);
        }
    }

    private int RemoveQueuedScreenFrame(in OutboundPacket packet, OutboundRtpDropReason reason, long cutoff)
    {
        if (packet.SourceKind != 2 || packet.ScreenFrameId == 0) return 0;
        ref var state = ref _screenRecovery[packet.SourceSlot];
        var subscriptionIndex = packet.SourceSlot * SourceCount + 2;
        if (!state.Matches(packet) || (uint)subscriptionIndex >= (uint)_subscriptionRevisions.Length ||
            _subscriptionRevisions[subscriptionIndex] != packet.SubscriptionRevision)
            return 0;

        var recoveryStarted = false;
        var removed = 0;
        var videoDepth = _videoQueue.Count;
        for (var index = 0; index < videoDepth; index++)
        {
            var queued = _videoQueue.Dequeue();
            if (!recoveryStarted && MatchesScreenPublication(queued, packet))
            {
                if (!queued.ScreenKeyframeStart || queued.ScreenFrameId == packet.ScreenFrameId ||
                    queued.QueuedAt < cutoff)
                {
                    _queuedVideoBytes -= queued.Payload.Length;
                    removed++;
                    continue;
                }

                // A keyframe start is queued together with the rest of the frame.
                recoveryStarted = true;
                queued = queued with { RecoveredScreenFrame = true };
            }

            _videoQueue.Enqueue(queued);
        }

        if (!recoveryStarted) state.NeedKeyframe = true;
        RecordDrop(reason, removed, packet, videoQueueDepth: videoDepth + _cameraQueue.Count);
        return removed;
    }

    private static bool MatchesScreenPublication(in OutboundPacket candidate, in OutboundPacket packet) =>
        candidate.SourceKind == 2 && candidate.SourceSlot == packet.SourceSlot &&
        candidate.PublisherHandle == packet.PublisherHandle &&
        candidate.PublisherGeneration == packet.PublisherGeneration &&
        candidate.PublisherEpoch == packet.PublisherEpoch &&
        candidate.PublicationRevision == packet.PublicationRevision &&
        candidate.SubscriptionRevision == packet.SubscriptionRevision;

    private static bool NextScreenSequence(ushort previous, in OutboundPacket packet) =>
        unchecked((ushort)(previous + 1)) == ReadScreenSequence(packet);

    private static ushort ReadScreenSequence(in OutboundPacket packet) =>
        BinaryPrimitives.ReadUInt16BigEndian(packet.Payload.AsSpan(2, 2));

    private struct ScreenRecoveryState
    {
        public long PublisherHandle;
        public long PublisherGeneration;
        public long PublisherEpoch;
        public long PublicationRevision;
        public long NextKeyframeRequest;
        public ushort LastSequence;
        public uint Ssrc;
        public bool NeedKeyframe;

        public readonly bool Matches(in OutboundPacket packet) =>
            PublisherHandle != 0 && PublisherHandle == packet.PublisherHandle &&
            PublisherGeneration == packet.PublisherGeneration && PublisherEpoch == packet.PublisherEpoch &&
            PublicationRevision == packet.PublicationRevision;
    }
}
