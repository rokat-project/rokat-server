using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Rokat.Sfu.Rooms;

/// <summary>Collects complete AV1 or H.264 RTP frames before admission to subscriber queues.</summary>
internal sealed class ScreenRecoveryFrame
{
    internal const int MaximumFragments = 1024;
    internal const int MaximumFrameBytes = 1_500_000;
    private int _unmarkedPackets;
    private uint _lastTranslatedTimestamp;
    private readonly List<OutboundPacket> _fragments = new(8);
    private (long Handle, long Generation, long Epoch, long Revision, uint Ssrc) _publisher;
    private ushort _lastSequence;
    private uint _lastTimestamp;
    private bool _havePacket;
    private bool _previousMarker;
    private bool _previousContinues;
    private bool _keyframe;
    private bool _oversizedFrame;
    private bool _h264FrameStarted;
    private bool _h264FuInProgress;
    private byte _h264FuNalType;
    private byte _h264FuIndicator;
    private bool _h264HasSps;
    private bool _h264HasPps;
    private bool _h264HasIdr;

    public int LastFramePacketCount { get; private set; }
    /// <summary>Byte count of retained frame fragments before the next packet or frame release.</summary>
    public int BufferedFrameBytes { get; private set; }
    public int AbandonedFramePackets { get; private set; }
    public uint AbandonedTimestamp { get; private set; }
    public bool MarkerAccepted { get; private set; }
    public bool OversizedFrameEnded { get; private set; }

    public ReadOnlySpan<OutboundPacket> Push(OutboundPacket packet, ushort inputSequence, uint inputTimestamp,
        byte codecHeader, bool marker, out bool keyframe, ReadOnlySpan<byte> input = default,
        RtpTranslation translation = default)
    {
        var raw = input.IsEmpty ? packet.Payload.AsSpan() : input;
        var ssrc = raw.Length >= 12 ? BinaryPrimitives.ReadUInt32BigEndian(raw[8..]) : 0;
        var publisher = (packet.PublisherHandle, packet.PublisherGeneration, packet.PublisherEpoch,
            packet.PublicationRevision, ssrc);
        if (_publisher != publisher)
        {
            Reset();
            _publisher = publisher;
        }

        keyframe = false;
        AbandonedFramePackets = 0;
        LastFramePacketCount = 0;
        MarkerAccepted = false;
        OversizedFrameEnded = false;
        var advance = _havePacket ? unchecked((short)(inputSequence - _lastSequence)) : 0;
        if (_havePacket && advance <= 0) return [];

        var newTimestamp = !_havePacket || inputTimestamp != _lastTimestamp;
        if (newTimestamp)
        {
            AbandonedFramePackets = _unmarkedPackets;
            AbandonedTimestamp = _lastTranslatedTimestamp;
            _unmarkedPackets = 0;
            _oversizedFrame = false;
        }
        _lastTranslatedTimestamp = input.IsEmpty ? inputTimestamp : translation.Timestamp;
        if (_unmarkedPackets < int.MaxValue) _unmarkedPackets++;
        if (marker)
        {
            LastFramePacketCount = _unmarkedPackets;
            _unmarkedPackets = 0;
        }

        if (packet.ScreenCodec == ScreenVideoCodec.H264)
            return PushH264(packet, inputSequence, inputTimestamp, marker, newTimestamp, input,
                translation, out keyframe);

        var continuesFromPrevious = (codecHeader & 0x80) != 0;
        var continuesIntoNext = (codecHeader & 0x40) != 0;
        var newSequence = (codecHeader & 0x08) != 0;

        var startsKeyframe = newSequence && !continuesFromPrevious && newTimestamp;
        var startsDelta = _previousMarker && advance == 1 && newTimestamp && !continuesFromPrevious && !newSequence;
        var addsFragment = _fragments.Count != 0 && !_previousMarker && advance == 1 && !newTimestamp &&
                           !newSequence && _previousContinues == continuesFromPrevious;

        if (!addsFragment) ClearFragments();
        if (startsKeyframe || startsDelta) _keyframe = startsKeyframe;
        if (startsKeyframe || startsDelta || addsFragment)
        {
            AddFragment(packet, input, translation);
        }

        _havePacket = true;
        _lastSequence = inputSequence;
        _lastTimestamp = inputTimestamp;
        _previousMarker = marker && !continuesIntoNext;
        _previousContinues = continuesIntoNext;
        MarkerAccepted = marker;
        OversizedFrameEnded = marker && _oversizedFrame;
        if (!marker) return [];
        if (continuesIntoNext) ClearFragments();
        keyframe = _fragments.Count != 0 && _keyframe;
        return CollectionsMarshal.AsSpan(_fragments);
    }

    private ReadOnlySpan<OutboundPacket> PushH264(OutboundPacket packet, ushort sequence, uint timestamp,
        bool marker, bool newTimestamp, ReadOnlySpan<byte> input, RtpTranslation translation,
        out bool keyframe)
    {
        keyframe = false;
        var payload = input.IsEmpty ? packet.Payload.AsSpan() : input;
        var payloadOffset = GetRtpPayloadOffset(payload);
        var payloadEnd = GetRtpPayloadEnd(payload);
        if (payloadOffset < 0 || payloadEnd < payloadOffset || payloadOffset >= payloadEnd ||
            !TrySummarizeH264(payload[payloadOffset..payloadEnd], out var summary))
        {
            ClearFragments();
            _h264FrameStarted = false;
            _h264FuInProgress = false;
            _h264FuNalType = 0;
            _h264FuIndicator = 0;
            _havePacket = true;
            _lastSequence = sequence;
            _lastTimestamp = timestamp;
            _previousMarker = marker;
            MarkerAccepted = marker;
            return [];
        }

        var startsFrame = newTimestamp && (!summary.IsFu || summary.FuStart);
        var sameFrameContinuation = _h264FrameStarted && !newTimestamp &&
                                    sequence == unchecked((ushort)(_lastSequence + 1));

        if (startsFrame)
        {
            ClearFragments();
            _h264HasSps = summary.HasSps;
            _h264HasPps = summary.HasPps;
            _h264HasIdr = summary.HasIdr;
            _h264FrameStarted = true;
            _h264FuInProgress = false;
            _h264FuNalType = 0;
            _h264FuIndicator = 0;
        }
        else if (sameFrameContinuation)
        {
            if (summary.IsFu
                    ? summary.FuStart == _h264FuInProgress || _h264FuInProgress &&
                      (summary.FuNalType != _h264FuNalType || summary.FuIndicator != _h264FuIndicator)
                    : _h264FuInProgress)
            {
                ClearFragments();
                _h264FrameStarted = false;
                _h264FuInProgress = false;
            }
            else
            {
                _h264HasSps |= summary.HasSps;
                _h264HasPps |= summary.HasPps;
                _h264HasIdr |= summary.HasIdr;
                _h264FuInProgress = summary is { IsFu: true, FuEnd: false };
                _h264FuNalType = _h264FuInProgress ? summary.FuNalType : (byte)0;
                _h264FuIndicator = _h264FuInProgress ? summary.FuIndicator : (byte)0;
            }
        }
        else
        {
            ClearFragments();
            _h264FrameStarted = false;
            _h264FuInProgress = false;
        }

        if (startsFrame && summary.IsFu)
        {
            _h264FuInProgress = true;
            _h264FuNalType = summary.FuNalType;
            _h264FuIndicator = summary.FuIndicator;
        }
        if (marker && _h264FuInProgress)
        {
            ClearFragments();
            _h264FrameStarted = false;
            _h264FuInProgress = false;
            _h264FuNalType = 0;
            _h264FuIndicator = 0;
        }

        if (_h264FrameStarted)
        {
            _h264FrameStarted = AddFragment(packet, input, translation);
        }

        _havePacket = true;
        _lastSequence = sequence;
        _lastTimestamp = timestamp;
        _previousMarker = marker;
        MarkerAccepted = marker;
        OversizedFrameEnded = marker && _oversizedFrame;
        if (!marker) return [];
        keyframe = _fragments.Count != 0 && _h264HasSps && _h264HasPps && _h264HasIdr;
        _h264FrameStarted = false;
        return CollectionsMarshal.AsSpan(_fragments);
    }

    private static bool TrySummarizeH264(ReadOnlySpan<byte> payload, out H264PayloadSummary summary)
    {
        summary = default;
        if (payload.Length < 2 || (payload[0] & 0x80) != 0) return false;
        var type = payload[0] & 0x1f;
        switch (type)
        {
            case >= 1 and <= 23:
                {
                    summary = new H264PayloadSummary(false, false, type == 7, type == 8, type == 5);
                    return true;
                }
            case 24:
                {
                    var offset = 1;
                    var hasSps = false;
                    var hasPps = false;
                    var hasIdr = false;
                    while (offset < payload.Length)
                    {
                        if (offset + 2 > payload.Length) return false;
                        var length = BinaryPrimitives.ReadUInt16BigEndian(payload[offset..]);
                        offset += 2;
                        if (length < 2 || offset + length > payload.Length) return false;
                        var aggregatedType = payload[offset] & 0x1f;
                        if ((payload[offset] & 0x80) != 0 || aggregatedType is < 1 or > 23) return false;
                        hasSps |= aggregatedType == 7;
                        hasPps |= aggregatedType == 8;
                        hasIdr |= aggregatedType == 5;
                        offset += length;
                    }
                    summary = new H264PayloadSummary(false, false, hasSps, hasPps, hasIdr);
                    return offset == payload.Length;
                }
        }
        if (type != 28 || payload.Length < 3) return false;

        var fuHeader = payload[1];
        var fuStart = (fuHeader & 0x80) != 0;
        var fuEnd = (fuHeader & 0x40) != 0;
        var fragmentType = (byte)(fuHeader & 0x1f);
        if (fragmentType is < 1 or > 23 || (fuHeader & 0x20) != 0 || fuStart && fuEnd) return false;
        summary = new H264PayloadSummary(true, fuStart, fuStart && fragmentType == 7, fuStart && fragmentType == 8,
            fuStart && fragmentType == 5, fuEnd, fragmentType, (byte)(payload[0] & 0xe0));
        return true;
    }

    private readonly record struct H264PayloadSummary(bool IsFu, bool FuStart, bool HasSps, bool HasPps,
        bool HasIdr, bool FuEnd = false, byte FuNalType = 0, byte FuIndicator = 0);

    private static int GetRtpPayloadOffset(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 12 || packet[0] >> 6 != 2) return -1;
        var offset = 12 + (packet[0] & 0x0f) * 4;
        if (offset > packet.Length) return -1;
        if ((packet[0] & 0x10) == 0) return offset;
        if (offset + 4 > packet.Length) return -1;

        offset += 4 + BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 2)..]) * 4;
        return offset <= packet.Length ? offset : -1;
    }

    private static int GetRtpPayloadEnd(ReadOnlySpan<byte> packet) =>
        packet.Length >= 12 && (packet[0] & 0x20) != 0 ? packet.Length - packet[^1] : packet.Length;

    private bool AddFragment(in OutboundPacket packet, ReadOnlySpan<byte> input, RtpTranslation translation)
    {
        var bytes = packet.Payload.Length == 0 ? input.Length : packet.Payload.Length;
        if (_fragments.Count >= MaximumFragments || bytes > MaximumFrameBytes - BufferedFrameBytes)
        {
            _oversizedFrame = true;
            ClearFragments();
            return false;
        }
        _fragments.Add(packet.Payload.Length == 0 ? packet.WithPayload(input, translation) : packet);
        BufferedFrameBytes += bytes;
        return true;
    }

    private void ClearFragments()
    {
        _fragments.Clear();
        BufferedFrameBytes = 0;
    }

    public void ReleaseFrame() => ClearFragments();

    public void Reset()
    {
        ClearFragments();
        _publisher = default;
        _unmarkedPackets = 0;
        AbandonedFramePackets = 0;
        LastFramePacketCount = 0;
        _havePacket = false;
        _previousMarker = false;
        _previousContinues = false;
        _keyframe = false;
        _oversizedFrame = false;
        _h264FrameStarted = false;
        _h264FuInProgress = false;
        _h264FuNalType = 0;
        _h264FuIndicator = 0;
        _h264HasSps = false;
        _h264HasPps = false;
        _h264HasIdr = false;
        MarkerAccepted = false;
        OversizedFrameEnded = false;
    }
}
