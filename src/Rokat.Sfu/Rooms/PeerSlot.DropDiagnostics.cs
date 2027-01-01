using System.Buffers.Binary;
using System.Diagnostics;

namespace Rokat.Sfu.Rooms;

internal enum OutboundRtpDropReason
{
    QueueClosed,
    QueueOverflow,
    ScreenQueueOverflow,
    PacketExpired,
    RecoveryTailExpired,
    RecoveryTailWriteError,
    RecoveryFrameOversized,
    RecoveryFrameIncomplete,
    RecoveryAwaitingKeyframe
}

internal enum ScreenQueueLimit
{
    PacketCount,
    ByteCount,
    Deadline
}

/// <summary>Captures why a complete screen frame would exceed a viewer's queue budget.</summary>
internal readonly record struct ScreenQueueRejection(
    ScreenQueueLimit Limit, int FrameBytes, int QueuedVideoBytes, double AssemblyMs,
    double? OldestAgeMs, double? PacingEstimateMs);

internal readonly record struct OutboundRtpDropSummary(
    OutboundRtpDropReason Reason, long Packets, int Events, int MaxVideoQueueDepth,
    DateTimeOffset FirstDropUtc, int FirstSourceSlot, int FirstSourceKind, ScreenVideoCodec? FirstScreenCodec,
    uint? FirstRtpTimestamp, int? FirstPendingFramePackets, int FirstVideoQueueDepth, int FirstAudioQueueDepth,
    int FirstPacingKbps, bool FirstPacingWaiting, ScreenQueueRejection? FirstScreenRejection);

/// <summary>Aggregates drop events under the queue lock for periodic reporting outside the media path.</summary>
internal sealed partial class PeerSlot
{
    private OutboundRtpDropSummary[]? _outboundDropSummaries;

    public OutboundRtpDropSummary[] TakeOutboundDropSummaries()
    {
        lock (_stateLock)
        {
            var summaries = _outboundDropSummaries;
            _outboundDropSummaries = null;
            return summaries ?? [];
        }
    }

    private void RecordDrop(OutboundRtpDropReason reason, int count, in OutboundPacket packet,
        uint? timestamp = null, int? framePackets = null, int? videoQueueDepth = null,
        ScreenQueueRejection? screenRejection = null)
    {
        if (count == 0) return;
        Interlocked.Add(ref _outboundDrops, count);
        var depth = videoQueueDepth ?? (_videoQueue.Count + _cameraQueue.Count);
        _outboundDropSummaries ??= new OutboundRtpDropSummary[(int)OutboundRtpDropReason.RecoveryAwaitingKeyframe + 1];
        ref var summary = ref _outboundDropSummaries[(int)reason];
        if (summary.Events == 0)
        {
            if (!timestamp.HasValue && packet.Payload.Length >= 8)
                timestamp = BinaryPrimitives.ReadUInt32BigEndian(packet.Payload.AsSpan(4, 4));
            var pacingKbps = Stopwatch.GetTimestamp() < _screenPacingExpiresAt ? _screenPacingRateKbps : 0;
            summary = new OutboundRtpDropSummary(reason, count, 1, depth, DateTimeOffset.UtcNow,
                packet.SourceSlot, packet.SourceKind, packet.SourceKind == 2 ? packet.ScreenCodec : null, timestamp,
                framePackets, depth, _audioQueue.Count, pacingKbps, _screenPacingWaiting, screenRejection);
            return;
        }

        summary = summary with
        {
            Packets = summary.Packets + count,
            Events = summary.Events + 1,
            MaxVideoQueueDepth = Math.Max(summary.MaxVideoQueueDepth, depth)
        };
    }
}
