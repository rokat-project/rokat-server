using Rokat.Application.Media;
using Rokat.Domain.Media;

namespace Rokat.Server.Media.Sfu;

/// <summary>Stores one slot assignment and its currently published sources for an authenticated participant.</summary>
public sealed partial class SfuPeer(int slot, long epoch, MediaSessionAccess access, int sourceCount,
    SemaphoreSlim rosterGate)
{
    private readonly Lock _gate = new();
    private int _screenPreviewReceiveAllowed = access.CanSubscribe &&
        (access.ReceiveSources & MediaPublishSources.Screen) != 0 ? 1 : 0;
    private MediaPublishSources _allowed = SupportedSources(access.Sources, sourceCount);
    private MediaPublishSources _published;
    private bool? _microphoneMuted;
    // Screen IDs must survive coalesced rosters and cannot be reused when a slot is reassigned.
    private static long _nextScreenEpoch;
    private long _screenEpoch;
    private readonly VideoSourceMetadata?[] _videoMetadata = new VideoSourceMetadata?[4];
    private readonly Dictionary<(int Slot, MediaPublishSources Source), long> _videoViews = new();
    private MediaPublishSources _knownDemand;
    private MediaPublishSources _requestedVideo;
    private int _connected;
    private Func<MediaPublishSources, Task>? _applySources;
    private Func<byte[], CancellationToken, Task>? _sendRoster;
    private Func<Task>? _publishedChanged;
    private Action? _close;
    private int _closing;
    private byte[]? _pendingRoster;
    private bool _pendingDemand;
    private bool _rosterSending;
    private Func<byte[]?, bool, Task>? _pendingDelivery;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly SemaphoreSlim _controlGate = new(1, 1);

    public int Slot { get; } = slot;
    public long Epoch { get; } = epoch;
    internal string ConnectionId { get; } = epoch.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public string Identity { get; } = access.Identity;
    public string RoomName { get; } = access.RoomName;
    public Guid ChannelId { get; } = access.ChannelId;
    public bool IsBot { get; } = access.BotInstallationId.HasValue;
    public SemaphoreSlim RosterGate { get; } = rosterGate;
    public bool Connected => Volatile.Read(ref _connected) != 0;
    internal bool Closing => Volatile.Read(ref _closing) != 0;
    private MediaPublishSources Published { get { lock (_gate) return _published; } }
    internal (MediaPublishSources Published, bool? MicrophoneMuted, long ScreenEpoch) PublicationState
    {
        get { lock (_gate) return (_published, _microphoneMuted, _screenEpoch); }
    }

    public void CloseConnection()
    {
        lock (_gate)
        {
            Volatile.Write(ref _closing, 1);
            _close?.Invoke();
        }
    }

    public void Attach(Func<MediaPublishSources, Task> applySources, MediaPublishSources initialSources, Action close,
        Func<byte[], CancellationToken, Task> sendRoster, Func<Task> publishedChanged)
    {
        lock (_gate)
        {
            _applySources = applySources;
            _published = initialSources;
            if ((initialSources & MediaPublishSources.Screen) != 0)
                _screenEpoch = Interlocked.Increment(ref _nextScreenEpoch);
            _microphoneMuted = null;
            _close = close;
            _sendRoster = sendRoster;
            _publishedChanged = publishedChanged;
            Volatile.Write(ref _connected, 1);
        }
    }

    internal async Task DetachAsync()
    {
        lock (_gate)
        {
            Volatile.Write(ref _closing, 1);
            Volatile.Write(ref _connected, 0);
            _applySources = null;
            _sendRoster = null;
            _publishedChanged = null;
            _close = null;
            _published = MediaPublishSources.None;
            _microphoneMuted = null;
            ClearScreenPreview();
        }

        // A send may already have captured the callback before it was cleared.
        await _sendGate.WaitAsync().ConfigureAwait(false);
        _sendGate.Release();
    }

    public async Task SetAllowedAsync(MediaPublishSources sources)
    {
        Func<Task>? changed = null;
        await _controlGate.WaitAsync().ConfigureAwait(false);
        try
        {
            Func<MediaPublishSources, Task>? apply;
            MediaPublishSources toDisable;
            lock (_gate)
            {
                _allowed = SupportedSources(sources, sourceCount);
                toDisable = _published & ~sources;
                _published &= sources;
                if ((_published & MediaPublishSources.Screen) == 0) ClearScreenPreview();
                if ((_published & MediaPublishSources.Microphone) == 0)
                    _microphoneMuted = null;
                apply = _applySources;
            }

            if (apply is not null && toDisable != MediaPublishSources.None)
            {
                await apply(Published).ConfigureAwait(false);
                lock (_gate) changed = _publishedChanged;
            }
        }
        catch
        {
            CloseConnection();
            throw;
        }
        finally
        {
            _controlGate.Release();
        }
        if (changed is not null) await changed().ConfigureAwait(false);
    }

    public void RecordPublished(MediaPublishSources source, bool enabled, Guid? screenPreviewId = null)
    {
        lock (_gate)
        {
            var wasPublished = (_published & source) != 0;
            if (!enabled || !wasPublished) _knownDemand &= ~source;
            if (source == MediaPublishSources.Screen && enabled && !wasPublished)
                _screenEpoch = Interlocked.Increment(ref _nextScreenEpoch);
            if (source == MediaPublishSources.Screen)
            {
                var id = enabled && !IsBot && screenPreviewId is { } value && value != Guid.Empty ? value : (Guid?)null;
                if (_screenPreviewId != id)
                {
                    ClearScreenPreview();
                    if (wasPublished && enabled) _screenEpoch = Interlocked.Increment(ref _nextScreenEpoch);
                    _screenPreviewId = id;
                }
            }
            _published = enabled ? _published | source : _published & ~source;
            if (source == MediaPublishSources.Microphone && (!enabled || !wasPublished))
                _microphoneMuted = null;
        }
    }

    public bool TryRecordMicrophoneMute(bool muted)
    {
        lock (_gate)
        {
            if (!Connected || (_published & MediaPublishSources.Microphone) == 0 || _microphoneMuted == muted)
                return false;
            _microphoneMuted = muted;
            return true;
        }
    }

    public void RecordVideoView(int publisherSlot, long publisherEpoch, MediaPublishSources source, bool enabled)
    {
        lock (_gate)
        {
            var key = (publisherSlot, source);
            if (enabled) _videoViews[key] = publisherEpoch;
            else _videoViews.Remove(key);
        }
    }

    public bool Views(SfuPeer publisher, MediaPublishSources source)
    {
        var expected = publisher.ViewEpoch(source);
        lock (_gate)
            return Connected && _videoViews.TryGetValue((publisher.Slot, source), out var epoch) &&
                   epoch == expected;
    }

    internal long ViewEpoch(MediaPublishSources source)
    {
        if (source != MediaPublishSources.Screen) return Epoch;
        lock (_gate) return _screenEpoch;
    }

    public bool RecordVideoDemand(MediaPublishSources source, bool requested)
    {
        lock (_gate)
        {
            if ((_published & source) == 0)
            {
                _knownDemand &= ~source;
                return false;
            }
            if ((_knownDemand & source) != 0 && (_requestedVideo & source) != 0 == requested) return false;
            _knownDemand |= source;
            _requestedVideo = requested ? _requestedVideo | source : _requestedVideo & ~source;
            return true;
        }
    }

    public bool IsAllowed(MediaPublishSources source)
    {
        lock (_gate) return (_allowed & source) == source;
    }

    public void TrySetVideoMetadata(MediaPublishSources source, VideoSourceMetadata metadata)
    {
        var index = VideoSourceIndex(source);
        if (index < 0) return;
        lock (_gate)
        {
            _videoMetadata[index] = metadata;
        }
    }

    public VideoSourceMetadata? GetVideoMetadata(MediaPublishSources source)
    {
        var index = VideoSourceIndex(source);
        if (index < 0) return null;
        lock (_gate) return _videoMetadata[index];
    }

    public async Task SendAsync(byte[] payload, CancellationToken cancellationToken)
    {
        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Func<byte[], CancellationToken, Task>? send;
            lock (_gate) send = _sendRoster;
            if (send is not null && Connected) await send(payload, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendGate.Release();
        }
    }

    /// <summary>Coalesces pending room updates while preserving delivery order for this peer.</summary>
    internal void QueueRoster(byte[]? payload, bool demand, Func<byte[]?, bool, Task> deliver)
    {
        lock (_gate)
        {
            if (!Connected || _closing != 0) return;
            _pendingRoster = payload ?? _pendingRoster;
            _pendingDemand |= demand;
            _pendingDelivery = deliver;
            if (_rosterSending) return;
            _rosterSending = true;
            _ = Task.Run(DrainRosterAsync);
        }
    }

    private async Task DrainRosterAsync()
    {
        while (true)
        {
            byte[]? payload;
            bool demand;
            Func<byte[]?, bool, Task> deliver;
            lock (_gate)
            {
                if (!Connected || _closing != 0 || _pendingDelivery is null)
                {
                    _pendingRoster = null;
                    _pendingDemand = false;
                    _pendingDelivery = null;
                    _rosterSending = false;
                    return;
                }
                payload = _pendingRoster;
                demand = _pendingDemand;
                deliver = _pendingDelivery;
                _pendingRoster = null;
                _pendingDemand = false;
                _pendingDelivery = null;
            }
            try
            {
                await deliver(payload, demand).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Serilog.Log.Warning("SFU roster delivery failed. ErrorType={ErrorType}", error.GetType().Name);
                CloseConnection();
            }
        }
    }

    public async Task<T> RunControlAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        await _controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await action().ConfigureAwait(false);
        }
        finally { _controlGate.Release(); }
    }

    public async Task RunControlAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        await _controlGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await action().ConfigureAwait(false);
        }
        finally { _controlGate.Release(); }
    }

    private static int VideoSourceIndex(MediaPublishSources source)
    {
        return source switch
        {
            MediaPublishSources.Screen => 2,
            MediaPublishSources.Camera => 3,
            _ => -1
        };
    }

    private static MediaPublishSources SupportedSources(MediaPublishSources sources, int sourceCount) =>
        sourceCount >= 4 ? sources : sources & ~MediaPublishSources.Camera;
}

/// <summary>Describes the negotiated dimensions and target rate of an admitted video publication.</summary>
public sealed record VideoSourceMetadata(int Width, int Height, int FramesPerSecond, int TargetBitrateKbps,
    string Codec = "av1");
