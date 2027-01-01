using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using Rokat.Sfu.Media;
using Rokat.Contracts.Media.Network;
using Rokat.Sfu.Transport;

namespace Rokat.Sfu.Rooms;

/// <summary>Routes RTP and RTCP packets between active room peers.</summary>
internal sealed partial class SfuRoom
{
    private static readonly ScreenRtpSequence[,] EmptyScreenSequences = new ScreenRtpSequence[0, 0];

    private void HandlePacket(long peerHandle, int kind, int sourceSlot, int sourceKind,
        ReadOnlySpan<byte> packet)
    {
        var eventType = kind & 0xff;
        switch (eventType)
        {
            case 1:
                RouteRtp(peerHandle, sourceSlot, sourceKind, packet, CameraFrameMark.FromIngressKind(kind),
                    (kind & (1 << 25)) != 0 ? ScreenVideoCodec.H264 : ScreenVideoCodec.Av1);
                break;
            case 2:
                {
                    Interlocked.Increment(ref _rtcpPackets);
                    if (sourceKind == 3 && (kind & (1 << 24)) != 0 && (uint)sourceSlot < (uint)_slots.Length)
                    {
                        var viewer = FindPeerByHandle(_slots, peerHandle);
                        viewer?.RecordCameraLoss(peerHandle, sourceSlot, _slots[sourceSlot].Epoch,
                            (byte)((kind >> 8) & 0xff));
                    }
                }
                break;
            case 4 when sourceKind == 2 && packet.Length == sizeof(int) + sizeof(long):
                {
                    var receivedAt = Stopwatch.GetTimestamp();
                    var competingKbps = BinaryPrimitives.ReadInt32BigEndian(packet);
                    var validityTicks = BinaryPrimitives.ReadInt64BigEndian(packet[sizeof(int)..]) / TimeSpan.NanosecondsPerTick;
                    if (competingKbps < 0 || validityTicks <= 0) return;
                    if (FindPeerByHandle(_slots, peerHandle) is { } viewer)
                        UpdateViewerNetwork(peerHandle, viewer, kind >>> 8, unchecked((uint)sourceSlot), competingKbps,
                            receivedAt, TimeSpan.FromTicks(validityTicks));
                }
                break;
            case 3:
                HandleVideoPli(peerHandle, sourceSlot, sourceKind);
                break;
        }
    }

    // Only the native packet reader accesses these estimators. Slot and ICE generations
    // prevent a rejoining viewer from inheriting measurements from an old transport.
    private readonly Dictionary<int, (long Handle, int Epoch, ScreenNetworkEstimator Estimator,
        ScreenBitrateEstimator.PublisherKey? SolePublication)> _viewerNetworks = [];

    private void UpdateViewerNetwork(long handle, PeerSlot viewer, int epoch, uint activeMask, int competingKbps,
        long receivedAt, TimeSpan validity)
    {
        Span<TransportFeedbackSample> reports = stackalloc TransportFeedbackSample[64];
        var count = PionNativeClient.ReadNetworkFeedback(handle, epoch, reports);
        if (count < 0) return;
        if (!_viewerNetworks.TryGetValue(viewer.Index, out var state) || state.Handle != handle || state.Epoch != epoch)
            _viewerNetworks[viewer.Index] = state = (handle, epoch, new ScreenNetworkEstimator(25_000), null);

        var desired = 0;
        var active = 0;
        ScreenBitrateEstimator.PublisherKey? solePublication = null;
        for (var i = 0; i < _slots.Length; i++)
        {
            if ((activeMask & (1u << i)) == 0) continue;
            var publisher = _slots[i];
            if (!publisher.TryGetScreenPublication(out var bitrateKbps, out var publicationKey) ||
                !viewer.TryGetSubscriptionRevision(handle, i, 2, publicationKey.Epoch, out _))
            {
                activeMask &= ~(1u << i);
                continue;
            }
            desired += Math.Min(bitrateKbps, 25_000);
            active++;
            solePublication = publicationKey;
        }

        var restartedProfile = active == 1 && solePublication is { } current &&
                               state.SolePublication is { } previous && previous.Revision != current.Revision &&
                               previous with { Revision = current.Revision } == current;
        var decision = state.Estimator.Update(reports[..count], active > 0 ? desired + competingKbps : 0,
            Environment.TickCount64, restartedProfile);
        var nextSolePublication = active > 1 ? null : active == 1 && decision.HasMediaAck
            ? solePublication : state.SolePublication;
        if (state.SolePublication != nextSolePublication)
        {
            state.SolePublication = nextSolePublication;
            _viewerNetworks[viewer.Index] = state;
        }

        if (!PionNativeClient.ConfigureNetwork(handle, epoch, decision)) return;
        var screenEgressKbps = decision.HasFeedback && active > 0
            ? (int)Math.Ceiling(Math.Max(300, decision.CapacityKbps - competingKbps) *
                                (decision.Congested || state.Estimator.Warning ? 1d : 2.5d)) : 0;
        var burstMilliseconds = decision.Congested || state.Estimator.Warning ? 2 : 8;
        viewer.SetScreenPacingRate(handle, epoch, screenEgressKbps,
            validity - Stopwatch.GetElapsedTime(receivedAt), burstMilliseconds);
        if (!decision.HasFeedback || active == 0) return;
        var screenBudget = Math.Max(300, (decision.CapacityKbps - competingKbps) / active);
        var clearMediaAck = decision is { HasMediaAck: true, Congested: false } && !state.Estimator.Warning;
        for (var i = 0; i < _slots.Length; i++)
            if ((activeMask & (1u << i)) != 0)
                UpdateScreenBitrate(handle, viewer, _slots[i], screenBudget, receivedAt, validity, epoch, clearMediaAck);
    }

    // Keep feedback lookups allocation-free on the packet reader.
    private static PeerSlot? FindPeerByHandle(ReadOnlySpan<PeerSlot> slots, long handle)
    {
        foreach (var slot in slots)
            if (slot.Handle == handle) return slot;
        return null;
    }

    private void UpdateScreenBitrate(long viewerHandle, PeerSlot viewer, PeerSlot publisher,
        int congestionTargetKbps, long receivedAt, TimeSpan remainingValidity, int networkEpoch, bool clearMediaAck)
    {
        Interlocked.Increment(ref _rtcpPackets);
        var publisherHandle = publisher.Handle;
        var publisherEpoch = publisher.Epoch;
        var configuredBitrateKbps = publisher.ScreenTargetBitrateKbps;
        if (publisherHandle <= 0 ||
            configuredBitrateKbps <= 0 ||
            !publisher.TryGetPublication(publisherHandle, 2, out var enabled, out var generation,
                out var publicationRevision) || !enabled ||
            !viewer.TryGetSubscriptionRevision(viewerHandle, publisher.Index, 2, publisherEpoch,
                out var subscriptionRevision)) return;

        Span<(int Slot, long Handle, long Revision)> activeViewers = stackalloc (int, long, long)[_slots.Length];
        var viewerCount = GetActiveScreenViewers(publisher, publisherEpoch, activeViewers);

        remainingValidity -= Stopwatch.GetElapsedTime(receivedAt);
        if (remainingValidity <= TimeSpan.Zero) return;

        var publisherKey = new ScreenBitrateEstimator.PublisherKey(publisher.Index, publisherHandle, publisherEpoch,
            generation, publicationRevision);
        var target = _screenBitrate.Update(publisherKey, viewer.Index, viewerHandle, subscriptionRevision,
            configuredBitrateKbps, activeViewers[..viewerCount], congestionTargetKbps, remainingValidity,
            networkEpoch, clearMediaAck);
        if (target.ShouldSend && PionNativeClient.TrySendScreenTargetBitrate(publisherHandle, target.BitrateKbps,
                publisher.ScreenCodec))
            _screenBitrate.MarkSent(publisherKey, target.BitrateKbps);
    }

    private void HandleVideoPli(long subscriberHandle, int publisherSlot, int sourceKind)
    {
        if (sourceKind < 2 || sourceKind >= _settings.SourceCount ||
            (uint)publisherSlot >= (uint)_slots.Length || subscriberHandle <= 0) return;

        Interlocked.Increment(ref _rtcpPackets);
        var subscriber = FindPeerByHandle(_slots, subscriberHandle);
        if (subscriber is null || subscriber.Index == publisherSlot) return;
        RequestVideoKeyframeIfViewed(publisherSlot, sourceKind, subscriber, subscriberHandle, "viewerPli");
    }

    private static bool HasVideoViewer(ReadOnlySpan<PeerSlot> slots, int publisherSlot, int sourceKind)
    {
        foreach (var subscriber in slots)
        {
            if (subscriber.Index == publisherSlot) continue;
            var handle = subscriber.Handle;
            if (handle > 0 && subscriber.MatchesSubscription(handle, publisherSlot, sourceKind, null,
                    slots[publisherSlot].Epoch)) return true;
        }

        return false;
    }

    private void RequestVideoKeyframeIfViewed(int publisherSlot, int sourceKind, PeerSlot? requiredSubscriber,
        long subscriberHandle, string reason)
    {
        if (sourceKind < 2 || sourceKind >= _settings.SourceCount || (uint)publisherSlot >= (uint)_slots.Length) return;
        var publisher = _slots[publisherSlot];
        var handle = publisher.Handle;
        if (handle <= 0 || !publisher.TryGetPublication(handle, sourceKind, out var enabled, out _, out _) || !enabled) return;

        if (requiredSubscriber is not null)
        {
            if (!requiredSubscriber.MatchesSubscription(subscriberHandle, publisherSlot, sourceKind, null, publisher.Epoch)) return;
        }
        else if (!HasVideoViewer(_slots, publisherSlot, sourceKind)) return;

        if (reason == "viewerPli" && sourceKind == 2) Interlocked.Increment(ref _screenPliEvents);
        Interlocked.Increment(ref _keyframeRequests);
        var codec = sourceKind == 2 ? publisher.ScreenCodec : ScreenVideoCodec.Av1;
        var result = PionNativeClient.RequestVideoKeyframe(handle, sourceKind, codec);
        if (sourceKind == 2 && result != 0 && _logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("Screen keyframe RTCP request. Room={Room} PublisherSlot={PublisherSlot} " +
                "ViewerSlot={ViewerSlot} Reason={Reason} Sent={Sent}",
                _nativeRoomHandle, publisherSlot, requiredSubscriber?.Index, reason, result == 1);
        switch (result)
        {
            case 1:
                Interlocked.Increment(ref _keyframeRequestsAccepted);
                break;
            case 0:
                Interlocked.Increment(ref _keyframeRequestsDeferred);
                break;
            default:
                Interlocked.Increment(ref _keyframeRequestErrors);
                break;
        }
    }

    private long _nextScreenFrameId;

    private void RouteRtp(long publisherHandle, int sourceSlot, int sourceKind, ReadOnlySpan<byte> packet,
        CameraFrameMark? cameraMark, ScreenVideoCodec screenCodec)
    {
        if ((uint)sourceSlot >= (uint)_slots.Length || (uint)sourceKind >= (uint)_settings.SourceCount) return;

        var publisher = _slots[sourceSlot];
        if (!publisher.TryGetPublication(publisherHandle, sourceKind, out var enabled, out var publisherGeneration,
                out var publicationRevision))
        {
            Interlocked.Increment(ref _staleSlotPackets);
            return;
        }
        if (!enabled) return;
        if (sourceKind == 2 && publisher.ScreenCodec != screenCodec) return;

        if (!TryGetRtpHeader(packet, out var headerLength, out var payloadEnd, out var sequenceNumber,
                out var timestamp, out var ssrc)) return;
        var translation = publisher.Translate(publisherGeneration, sourceKind, ssrc, sequenceNumber, timestamp,
            sourceKind >= 2 ? 3000u : 960u);
        Interlocked.Increment(ref _inboundPackets);

        var queuedAt = Stopwatch.GetTimestamp();
        var envelope = new OutboundPacket(0, publisherHandle, publisherGeneration, publisher.Epoch, publicationRevision,
            sourceSlot, sourceKind, [], queuedAt, 0, cameraMark, ScreenCodec: screenCodec);
        var av1Header = (byte)0x80;
        if (sourceKind == 2)
        {
            if (headerLength + 1 < payloadEnd) av1Header = packet[headerLength];
        }
        var subscriberMask = Volatile.Read(ref _subscriberMasks[sourceSlot * _settings.SourceCount + sourceKind]);
        if (sourceKind == 2 && subscriberMask == 0)
        {
            _screenRecoveryFrames[sourceSlot] = null;
            return;
        }
        var requestKeyframe = false;
        if (sourceKind == 2)
        {
            var marker = (packet[1] & 0x80) != 0;
            var assembly = _screenRecoveryFrames[sourceSlot] ??= new ScreenRecoveryFrame();
            var frame = assembly.Push(envelope, sequenceNumber, timestamp, av1Header, marker, out var keyframe,
                packet, translation);
            if (assembly.AbandonedFramePackets > 0)
            {
                var abandonedPacket = envelope with { ScreenFrameId = Interlocked.Increment(ref _nextScreenFrameId) };
                var abandonedMask = Volatile.Read(ref _subscriberMasks[sourceSlot * _settings.SourceCount + sourceKind]);
                while (abandonedMask != 0)
                {
                    var subscriberIndex = BitOperations.TrailingZeroCount((ulong)abandonedMask);
                    abandonedMask &= abandonedMask - 1;
                    if ((uint)subscriberIndex >= (uint)_slots.Length || subscriberIndex == sourceSlot) continue;
                    var subscriber = _slots[subscriberIndex];
                    var outcome = subscriber.TryEnqueueScreenFrame(abandonedPacket, [], keyframe: false,
                        oversizedFrame: false, framePackets: assembly.AbandonedFramePackets,
                        frameBytes: 0, timestamp: assembly.AbandonedTimestamp);
                    RecordSubscriberDrops(subscriber.Index, outcome.Dropped);
                    requestKeyframe |= outcome.RequestKeyframe;
                }
            }
            if (assembly.MarkerAccepted)
            {
                var completedPacket = envelope with { ScreenFrameId = Interlocked.Increment(ref _nextScreenFrameId) };
                Span<(int Slot, long Handle, long Revision)> pressuredViewers = stackalloc (int, long, long)[_slots.Length];
                var pressureCount = 0;
                while (subscriberMask != 0)
                {
                    var subscriberIndex = BitOperations.TrailingZeroCount((ulong)subscriberMask);
                    subscriberMask &= subscriberMask - 1;
                    if ((uint)subscriberIndex >= (uint)_slots.Length || subscriberIndex == sourceSlot) continue;
                    var subscriber = _slots[subscriberIndex];
                    var outcome = subscriber.TryEnqueueScreenFrame(completedPacket, frame, keyframe,
                        assembly.OversizedFrameEnded, assembly.LastFramePacketCount, assembly.BufferedFrameBytes,
                        translation.Timestamp);
                    RecordSubscriberDrops(subscriber.Index, outcome.Dropped);
                    requestKeyframe |= outcome.RequestKeyframe;
                    if (outcome.QueuePressure)
                        pressuredViewers[pressureCount++] = (subscriberIndex, outcome.ViewerHandle, outcome.SubscriptionRevision);
                }
                if (pressureCount != 0)
                    HandleScreenQueuePressure(publisher, publisherGeneration, publicationRevision, pressuredViewers[..pressureCount]);
                if (!frame.IsEmpty) assembly.ReleaseFrame();
            }
        }
        else
        {
            while (subscriberMask != 0)
            {
                var subscriberIndex = BitOperations.TrailingZeroCount((ulong)subscriberMask);
                subscriberMask &= subscriberMask - 1;
                if ((uint)subscriberIndex >= (uint)_slots.Length || subscriberIndex == sourceSlot) continue;
                var subscriber = _slots[subscriberIndex];
                var result = subscriber.TryEnqueue(ref envelope, packet, translation, out var dropped,
                    out var cameraKeyframeRequest);
                RecordSubscriberDrops(subscriber.Index, dropped);
                if (sourceKind == 3 && result == QueuePushResult.Full)
                    requestKeyframe |= cameraKeyframeRequest;
            }
        }

        if (requestKeyframe) RequestVideoKeyframeIfViewed(sourceSlot, sourceKind, null, 0, "forwardingQueueRecovery");
    }

    private void RecordSubscriberDrops(int subscriberSlot, int count)
    {
        if (count == 0) return;
        Interlocked.Add(ref _outboundDrops, count);
        if (subscriberSlot == _settings.SlowSlot && _settings.SlowDelayMs > 0)
            Interlocked.Add(ref _slowSubscriberDrops, count);
    }

    private static bool TryGetRtpHeader(ReadOnlySpan<byte> packet, out int headerLength, out int payloadEnd,
        out ushort sequence, out uint timestamp, out uint ssrc)
    {
        headerLength = 0;
        payloadEnd = 0;
        sequence = 0;
        timestamp = 0;
        ssrc = 0;
        if (packet.Length < 12 || packet[0] >> 6 != 2) return false;

        headerLength = 12 + (packet[0] & 0x0f) * 4;
        if (headerLength > packet.Length) return false;

        if ((packet[0] & 0x10) != 0)
        {
            if (headerLength + 4 > packet.Length) return false;
            var extensionLength = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(headerLength + 2, 2));
            headerLength += 4 + extensionLength * 4;
            if (headerLength > packet.Length) return false;
        }

        payloadEnd = packet.Length;
        if ((packet[0] & 0x20) != 0)
        {
            var paddingLength = packet[^1];
            if (paddingLength == 0 || paddingLength > packet.Length - headerLength) return false;
            payloadEnd -= paddingLength;
        }
        if (payloadEnd <= headerLength) return false;

        sequence = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(2, 2));
        timestamp = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4, 4));
        ssrc = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(8, 4));
        return true;
    }

    private async Task MonitorPeersAsync(CancellationToken cancellationToken)
    {
        var recovery = new (long Handle, long Since)[_slots.Length];
        var lastDropReport = Stopwatch.GetTimestamp();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            var now = Stopwatch.GetTimestamp();
            if (now - lastDropReport >= Stopwatch.Frequency)
            {
                LogOutboundDrops();
                lastDropReport = now;
            }

            foreach (var slot in _slots)
            {
                var handle = slot.Handle;
                var state = handle == 0 ? 0 : PionNativeClient.GetPeerState(handle);
                if (state is not (3 or 4))
                {
                    recovery[slot.Index] = default;
                    continue;
                }
                if (state == 3 && slot.Epoch > 0)
                {
                    ref var window = ref recovery[slot.Index];
                    if (window.Handle != handle) window = (handle, Stopwatch.GetTimestamp());
                    if (Stopwatch.GetElapsedTime(window.Since) < TimeSpan.FromSeconds(45)) continue;
                }
                if (!slot.Release(handle, out var signalingSocket)) continue;
                Interlocked.Decrement(ref _connectedPeers);
                try
                {
                    ClosePeer(handle);
                }
                finally
                {
                    slot.FinishRelease(handle);
                    signalingSocket?.Abort();
                }
            }
        }
    }

    private void LogOutboundDrops()
    {
        foreach (var subscriber in _slots)
            foreach (var summary in subscriber.TakeOutboundDropSummaries())
            {
                if (summary.Events == 0) continue;
                _logger.LogWarning(
                    "SFU RTP outbound drops. Room={Room} SubscriberSlot={SubscriberSlot} Reason={Reason} " +
                    "Packets={Packets} Events={Events} MaxVideoQueueDepth={MaxVideoQueueDepth} " +
                    "FirstDropUtc={FirstDropUtc:O} FirstSourceSlot={FirstSourceSlot} FirstSourceKind={FirstSourceKind} " +
                    "FirstScreenCodec={FirstScreenCodec} " +
                    "FirstRtpTimestamp={FirstRtpTimestamp} FirstPendingFramePackets={FirstPendingFramePackets} " +
                    "FirstVideoQueueDepth={FirstVideoQueueDepth} FirstAudioQueueDepth={FirstAudioQueueDepth} " +
                    "FirstPacingKbps={FirstPacingKbps} FirstPacingWaiting={FirstPacingWaiting} " +
                    "FirstScreenLimit={FirstScreenLimit} FirstFrameBytes={FirstFrameBytes} " +
                    "FirstQueuedVideoBytes={FirstQueuedVideoBytes} FirstAssemblyMs={FirstAssemblyMs:F2} " +
                    "FirstOldestAgeMs={FirstOldestAgeMs:F2} FirstPacingEstimateMs={FirstPacingEstimateMs:F2}",
                    _nativeRoomHandle, subscriber.Index, summary.Reason, summary.Packets, summary.Events,
                    summary.MaxVideoQueueDepth, summary.FirstDropUtc, summary.FirstSourceSlot, summary.FirstSourceKind,
                    summary.FirstScreenCodec, summary.FirstRtpTimestamp, summary.FirstPendingFramePackets,
                    summary.FirstVideoQueueDepth, summary.FirstAudioQueueDepth, summary.FirstPacingKbps,
                    summary.FirstPacingWaiting, summary.FirstScreenRejection?.Limit, summary.FirstScreenRejection?.FrameBytes,
                    summary.FirstScreenRejection?.QueuedVideoBytes, summary.FirstScreenRejection?.AssemblyMs,
                    summary.FirstScreenRejection?.OldestAgeMs, summary.FirstScreenRejection?.PacingEstimateMs);
            }
    }

    private async Task RunSubscriberAsync(PeerSlot subscriber, CancellationToken cancellationToken)
    {
        var screenSequences = _settings.SourceCount > 2
            ? new ScreenRtpSequence[_slots.Length, 2]
            : EmptyScreenSequences;
        var isSlow = _settings.SlowSlot == subscriber.Index && _settings.SlowDelayMs > 0;
        var sendDelayTicks = isSlow ? _settings.SlowDelayMs * Stopwatch.Frequency / 1000 : 0;
        try
        {
            // Complete the writer on shutdown so the channel can reuse its waiter.
            while (await subscriber.WaitForQueuedPacketsAsync().ConfigureAwait(false))
            {
                while (true)
                {
                    var dequeued = subscriber.TryDequeue(out var packet, out var expiredPackets, sendDelayTicks);
                    if (expiredPackets != 0)
                    {
                        Interlocked.Add(ref _outboundDrops, expiredPackets);
                        if (isSlow) Interlocked.Add(ref _slowSubscriberDrops, expiredPackets);
                    }
                    if (!dequeued) break;
                    cancellationToken.ThrowIfCancellationRequested();

                    if (isSlow)
                    {
                        if (!subscriber.MatchesSubscription(packet.SubscriberHandle, packet.SourceSlot,
                                packet.SourceKind, packet.SubscriptionRevision, packet.PublisherEpoch)) continue;
                        await Task.Delay(_settings.SlowDelayMs, cancellationToken).ConfigureAwait(false);
                    }

                    if (!subscriber.MatchesSubscription(packet.SubscriberHandle, packet.SourceSlot,
                            packet.SourceKind, packet.SubscriptionRevision, packet.PublisherEpoch))
                    {
                        if (isSlow)
                            Interlocked.Increment(ref _staleSlotPackets);
                        continue;
                    }

                    if (!_slots[packet.SourceSlot].MatchesPublication(packet.PublisherHandle,
                            packet.PublisherGeneration, packet.SourceKind, packet.PublicationRevision))
                    {
                        Interlocked.Increment(ref _staleSlotPackets);
                        continue;
                    }

                    if (PeerSlot.IsPacketExpired(packet.QueuedAt) && !subscriber.IsScreenFrameActive(packet))
                    {
                        RecordSubscriberDrops(subscriber.Index, subscriber.DropExpiredPacket(packet));
                        continue;
                    }

                    try
                    {
                        var outputSequence = packet.OutputSequence;
                        var screenSequence = default(ScreenRtpSequence);
                        var screenCodecIndex = (int)packet.ScreenCodec - 1;
                        if (packet.SourceKind == 2)
                        {
                            screenSequence = screenSequences[packet.SourceSlot, screenCodecIndex];
                            if (!screenSequence.TrySelect(packet, out outputSequence)) continue;
                        }
                        PionNativeClient.WriteRtp(packet.SubscriberHandle, packet.SourceSlot, packet.SourceKind,
                            packet.ScreenCodec, packet.Payload,
                            outputSequence, outputSequence.HasValue ? packet.OutputMarker : null,
                            packet.CameraMark?.OutboundFirstOctet ?? -1, packet.CameraMark?.OutboundSecondOctet ?? -1);
                        if (packet.SourceKind == 2) screenSequences[packet.SourceSlot, screenCodecIndex] = screenSequence;
                        subscriber.RecordSent(packet);
                        Interlocked.Increment(ref _outboundPackets);
                    }
                    catch (InvalidOperationException)
                    {
                        RecordSubscriberDrops(subscriber.Index, subscriber.DropRecoveredScreenTail(packet));
                        subscriber.RecordWriteError();
                        Interlocked.Increment(ref _outboundWriteErrors);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }
}
