using System.Diagnostics;

namespace Rokat.Sfu.Media;

internal readonly record struct CameraFrameMark(byte Spatial, byte Temporal, bool Starts, bool Ends, bool Independent,
    byte FirstOctet = 0, byte SecondOctet = 0)
{
    public static CameraFrameMark? FromIngressKind(int kind) => (kind & (1 << 24)) == 0 ? null : new CameraFrameMark(
        (byte)((kind >> 16) & 0xff), (byte)((kind >> 8) & 7), (kind & (0x80 << 8)) != 0,
        (kind & (0x40 << 8)) != 0, (kind & (0x20 << 8)) != 0, (byte)((kind >> 8) & 0xff),
        (byte)((kind >> 16) & 0xff));

    public byte OutboundFirstOctet => FirstOctet != 0 || SecondOctet != 0 ? FirstOctet :
        (byte)((Starts ? 0x80 : 0) | (Ends ? 0x40 : 0) | (Independent ? 0x20 : 0) | (Temporal & 7));
    public byte OutboundSecondOctet => FirstOctet != 0 || SecondOctet != 0 ? SecondOctet : Spatial;
}

/// <summary>Selects a decodable AV1 operating point for a single camera subscriber and numbers its RTP packets.</summary>
internal sealed class CameraForwardingState
{
    private static readonly long KeyframeRequestIntervalTicks = Stopwatch.Frequency / 2;

    private long _publisherGeneration;
    private long _publicationRevision;
    private int _spatialLimit = 2;
    private int _activeSpatial;
    private int _activeTemporal;
    private int _degradation;
    private int _cleanReports;
    private long _nextKeyframeRequest;
    private bool _hasInputSequence;
    private bool _hasOutputSequence;
    private bool _rewriting;
    private bool _layered;
    private bool _ready;
    private ushort _inputSequence;
    private ushort _outputSequence;

    public void SetLimit(int spatialLimit, bool newSubscription)
    {
        _spatialLimit = spatialLimit;
        if (!newSubscription) return;
        _hasInputSequence = false;
        _ready = false;
        _degradation = 0;
        _cleanReports = 0;
        _nextKeyframeRequest = 0;
    }

    public void RecordLoss(byte fractionLost)
    {
        switch (fractionLost)
        {
            case >= 13:
                {
                    _degradation = Math.Min(3, _degradation + 1);
                    _cleanReports = 0;
                }
                break;
            case <= 5 when ++_cleanReports >= 5:
                {
                    _degradation = Math.Max(0, _degradation - 1);
                    _cleanReports = 0;
                }
                break;
            case > 5:
                {
                    _cleanReports = 0;
                }
                break;
        }
    }

    public void Invalidate() => _ready = false;

    public bool InvalidateForQueueOverflow(long now)
    {
        _ready = false;
        if (now < _nextKeyframeRequest) return false;

        _nextKeyframeRequest = now + KeyframeRequestIntervalTicks;
        return true;
    }

    public bool TrySelect(long publisherGeneration, long publicationRevision, ushort sequence, CameraFrameMark? marking,
        out ushort? outputSequence, out bool? marker)
    {
        outputSequence = null;
        marker = null;
        if (_publisherGeneration != publisherGeneration || _publicationRevision != publicationRevision)
        {
            _publisherGeneration = publisherGeneration;
            _publicationRevision = publicationRevision;
            _hasInputSequence = false;
            _layered = false;
            _ready = false;
            _nextKeyframeRequest = 0;
        }

        if (marking is not { } mark)
        {
            if (_layered) return false;
            if (_rewriting) outputSequence = Rewrite(sequence);
            else if (!_hasOutputSequence || unchecked((short)(sequence - _outputSequence)) > 0)
            {
                _outputSequence = sequence;
                _hasOutputSequence = true;
            }
            return true;
        }

        if (mark is { Spatial: > 2 } or { Temporal: > 2 }) return false;
        _layered = true;
        _rewriting = true;
        if (_hasInputSequence)
        {
            var delta = unchecked((short)(sequence - _inputSequence));
            switch (delta)
            {
                case <= 0:
                    return false;
                case > 1:
                    Invalidate();
                    break;
            }
        }
        _inputSequence = sequence;
        _hasInputSequence = true;

        if (mark is { Starts: true, Spatial: 0 })
        {
            var nextSpatial = Math.Min(_spatialLimit, _degradation switch { 3 => 0, 2 => 1, _ => 2 });
            var nextTemporal = _degradation switch { 3 => 0, 1 or 2 => 1, _ => 2 };
            if (mark is { Independent: true, Temporal: 0 })
            {
                _activeSpatial = nextSpatial;
                _activeTemporal = nextTemporal;
                _ready = true;
            }
            else if (_ready)
            {
                // Enhancement layers can be retired at a temporal-unit boundary. Adding them requires reference frames.
                _activeSpatial = Math.Min(_activeSpatial, nextSpatial);
                _activeTemporal = Math.Min(_activeTemporal, nextTemporal);
            }
        }
        if (!_ready || mark.Spatial > _activeSpatial || mark.Temporal > _activeTemporal) return false;
        outputSequence = Rewrite(sequence);
        marker = mark.Spatial == _activeSpatial && mark.Ends;
        return true;
    }

    private ushort Rewrite(ushort originalSequence)
    {
        _outputSequence = _hasOutputSequence ? unchecked((ushort)(_outputSequence + 1)) : originalSequence;
        _hasOutputSequence = true;
        return _outputSequence;
    }
}
