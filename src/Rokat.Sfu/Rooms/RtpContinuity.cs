using System.Buffers.Binary;
using Rokat.Sfu.Media;

namespace Rokat.Sfu.Rooms;

/// <summary>Maintains RTP sequence and timestamp continuity across publisher changes.</summary>
internal sealed class RtpContinuity
{
    public uint? PublisherSsrc;
    public long PublisherGeneration;
    public ushort SequenceOffset;
    public uint TimestampOffset;
    public ushort LastTranslatedSequence;
    public uint LastTranslatedTimestamp;
    public bool HasTranslatedPacket;
}

/// <summary>Numbers the screen RTP actually sent to one viewer after deliberate frame skips.</summary>
internal struct ScreenRtpSequence
{
    private long _subscriber;
    private long _subscriptionRevision;
    private long _publisherGeneration;
    private long _publicationRevision;
    private ushort _lastOutput;
    private ushort _offset;
    private ushort _lastRecoveryInput;
    private bool _haveOutput;
    private bool _checkRecoveryBoundary;

    public bool TrySelect(in OutboundPacket packet, out ushort? rewrite)
    {
        if (_subscriber != packet.SubscriberHandle)
            this = new ScreenRtpSequence { _subscriber = packet.SubscriberHandle };

        var input = BinaryPrimitives.ReadUInt16BigEndian(packet.Payload.AsSpan(2, 2));
        rewrite = null;
        var newPublication = _subscriptionRevision != packet.SubscriptionRevision ||
                             _publisherGeneration != packet.PublisherGeneration ||
                             _publicationRevision != packet.PublicationRevision;
        if (newPublication)
        {
            _subscriptionRevision = packet.SubscriptionRevision;
            _publisherGeneration = packet.PublisherGeneration;
            _publicationRevision = packet.PublicationRevision;
            _checkRecoveryBoundary = false;
            if (_haveOutput) _offset = unchecked((ushort)(_lastOutput + 1 - input));
        }
        if (packet.RecoveredScreenFrame)
        {
            if (_haveOutput) _offset = unchecked((ushort)(_lastOutput + 1 - input));
            _lastRecoveryInput = input;
            _checkRecoveryBoundary = true;
        }
        else if (_checkRecoveryBoundary)
        {
            var advance = unchecked((short)(input - _lastRecoveryInput));
            switch (advance)
            {
                case <= 0:
                    return false;
                case > 1024:
                    _checkRecoveryBoundary = false;
                    break;
            }
        }

        var output = unchecked((ushort)(input + _offset));
        if (!_haveOutput || unchecked((short)(output - _lastOutput)) > 0)
        {
            _haveOutput = true;
            _lastOutput = output;
        }
        if (output != input) rewrite = output;
        return true;
    }
}

internal readonly record struct OutboundPacket(long SubscriberHandle, long PublisherHandle, long PublisherGeneration,
    long PublisherEpoch, long PublicationRevision, int SourceSlot, int SourceKind, byte[] Payload, long QueuedAt,
    long SubscriptionRevision, CameraFrameMark? CameraMark = null, ushort? OutputSequence = null,
    bool? OutputMarker = null, bool RecoveredScreenFrame = false, ScreenVideoCodec ScreenCodec = ScreenVideoCodec.Av1,
    bool ScreenKeyframeStart = false, long ScreenFrameId = 0)
{
    public OutboundPacket WithPayload(ReadOnlySpan<byte> input, RtpTranslation translation)
    {
        var payload = input.ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(2, 2), translation.SequenceNumber);
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(4, 4), translation.Timestamp);
        return this with { Payload = payload };
    }
}

internal enum ScreenVideoCodec : byte
{
    Av1 = 1,
    H264 = 2
}

internal readonly record struct RtpTranslation(ushort SequenceNumber, uint Timestamp);

internal enum QueuePushResult
{
    NotConnected,
    Filtered,
    Enqueued,
    Full
}
