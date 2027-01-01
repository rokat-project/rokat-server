using System.Diagnostics;
using Rokat.Application.Media;
using Rokat.Contracts.Media;
using Rokat.Domain.Media;

namespace Rokat.Server.Media.Sfu;

public sealed partial class SfuPeer
{
    private static readonly TimeSpan PreviewLifetime = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PreviewCacheFreshness = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PreviewRequestInterval = TimeSpan.FromSeconds(1);
    private Guid? _screenPreviewId;
    private byte[]? _screenPreview;
    private CancellationToken _screenPreviewRevoked;
    private long _screenPreviewAt;
    private long _previewDemandAt;
    private readonly Dictionary<int, (WeakReference<SfuPeer> Viewer, long At, bool Pending)> _previewViewers = [];
    private readonly Dictionary<(bool Demand, int Slot), (byte[] Payload, Func<bool> Valid)> _pendingPreviews = [];
    private bool _previewSending;

    // Called with _gate held when a publication ends or changes.
    private void ClearScreenPreview()
    {
        _screenPreviewId = null;
        _screenPreview = null;
        _screenPreviewRevoked = default;
        _screenPreviewAt = 0;
        _previewDemandAt = 0;
        _previewViewers.Clear();
    }

    private bool HasScreenPreviewCore => Connected && _closing == 0 && !IsBot &&
        !_screenPreviewRevoked.IsCancellationRequested &&
        (_published & _allowed & MediaPublishSources.Screen) != 0 && _screenPreviewId.HasValue;

    internal bool CanReceiveScreenPreview => Connected && !Closing && !IsBot;
    internal bool CanRequestScreenPreview => CanReceiveScreenPreview && Volatile.Read(ref _screenPreviewReceiveAllowed) != 0;

    /// <summary>Updates the preview request filter from a current admission snapshot.</summary>
    internal void UpdateScreenPreviewAccess(MediaSessionAccess access)
    {
        if (access.ChannelId != ChannelId || access.Identity != Identity) return;
        Volatile.Write(ref _screenPreviewReceiveAllowed, access.CanSubscribe &&
            (access.ReceiveSources & MediaPublishSources.Screen) != 0 ? 1 : 0);
    }

    /// <summary>Checks that a queued image still belongs to the current authorized publication.</summary>
    internal bool IsScreenPreviewDeliveryCurrent(long epoch, byte[] frame)
    {
        lock (_gate) return HasScreenPreviewCore && epoch == _screenEpoch && ReferenceEquals(frame, _screenPreview) &&
            !_screenPreviewRevoked.IsCancellationRequested &&
            Stopwatch.GetElapsedTime(_screenPreviewAt) < PreviewCacheFreshness;
    }

    /// <summary>Returns whether this publication offers a separate preview.</summary>
    internal bool HasScreenPreview(long epoch)
    {
        lock (_gate) return HasScreenPreviewCore && _screenEpoch == epoch;
    }

    /// <summary>Coalesces a viewer's request with other requests for this publication.</summary>
    internal (byte[]? Frame, Guid? DemandId) RequestScreenPreview(SfuPeer viewer, long epoch)
    {
        lock (_gate)
        {
            if (!HasScreenPreviewCore || epoch != _screenEpoch || viewer == this ||
                !viewer.CanRequestScreenPreview) return (null, null);
            var now = Stopwatch.GetTimestamp();
            PrunePreviewViewers(now);
            if (_previewViewers.TryGetValue(viewer.Slot, out var previous) &&
                previous.Viewer.TryGetTarget(out var same) && same == viewer &&
                (previous.Pending || Stopwatch.GetElapsedTime(previous.At, now) < PreviewRequestInterval))
                return (null, null);
            var viewerRef = new WeakReference<SfuPeer>(viewer);
            if (_screenPreview is not null && Stopwatch.GetElapsedTime(_screenPreviewAt, now) < PreviewCacheFreshness)
            {
                _previewViewers[viewer.Slot] = (viewerRef, now, false);
                return (_screenPreview, null);
            }
            _screenPreview = null;
            _previewViewers[viewer.Slot] = (viewerRef, now, true);
            if (_previewDemandAt != 0 && Stopwatch.GetElapsedTime(_previewDemandAt, now) < PreviewLifetime)
                return (null, null);
            _previewDemandAt = now;
            return (null, _screenPreviewId);
        }
    }

    /// <summary>Accepts a requested image only for the current publication and returns its waiting viewers.</summary>
    internal SfuPeer[] CompleteScreenPreview(long epoch, Guid id, byte[] frame, CancellationToken publisherRevoked = default)
    {
        lock (_gate)
        {
            var now = Stopwatch.GetTimestamp();
            if (!HasScreenPreviewCore || publisherRevoked.IsCancellationRequested ||
                epoch != _screenEpoch || id != _screenPreviewId || _previewDemandAt == 0 ||
                Stopwatch.GetElapsedTime(_previewDemandAt, now) >= PreviewLifetime || _screenPreview is not null)
                return [];
            PrunePreviewViewers(now);
            _screenPreview = frame;
            _screenPreviewRevoked = publisherRevoked;
            _screenPreviewAt = now;
            _previewDemandAt = 0;
            var viewers = new List<SfuPeer>();
            foreach (var (slot, entry) in _previewViewers.ToArray())
            {
                if (!entry.Pending || !entry.Viewer.TryGetTarget(out var viewer) || !viewer.CanRequestScreenPreview) continue;
                viewers.Add(viewer);
                _previewViewers[slot] = (entry.Viewer, entry.At, false);
            }
            return [.. viewers];
        }
    }

    internal bool IsScreenPreviewDemandCurrent(long epoch, Guid id)
    {
        lock (_gate) return HasScreenPreviewCore && epoch == _screenEpoch && id == _screenPreviewId &&
            _previewDemandAt != 0 && Stopwatch.GetElapsedTime(_previewDemandAt) < PreviewLifetime &&
            _previewViewers.Any(item => item.Value.Pending && item.Value.Viewer.TryGetTarget(out var viewer) &&
                viewer.CanRequestScreenPreview);
    }

    private void PrunePreviewViewers(long now)
    {
        foreach (var viewer in _previewViewers.Where(item => !item.Value.Viewer.TryGetTarget(out var peer) || !peer.CanRequestScreenPreview ||
                     Stopwatch.GetElapsedTime(item.Value.At, now) >= PreviewLifetime)
                 .Select(item => item.Key).ToArray())
            _previewViewers.Remove(viewer);
    }

    /// <summary>Coalesces each publisher's preview independently of outgoing demand and signaling controls.</summary>
    internal void QueueScreenPreview(byte[] payload, bool demand, int publisherSlot, Func<bool> valid)
    {
        lock (_gate)
        {
            if (!Connected || _closing != 0) return;
            _pendingPreviews[(demand, publisherSlot)] = (payload, valid);
            if (_previewSending) return;
            _previewSending = true;
            _ = Task.Run(DrainScreenPreviewsAsync);
        }
    }

    private async Task DrainScreenPreviewsAsync()
    {
        while (true)
        {
            (byte[] Payload, Func<bool> Valid) next;
            lock (_gate)
            {
                if (!Connected || _closing != 0 || _pendingPreviews.Count == 0)
                {
                    _pendingPreviews.Clear();
                    _previewSending = false;
                    return;
                }
                var key = _pendingPreviews.Keys.FirstOrDefault(item => item.Demand, _pendingPreviews.Keys.First());
                next = _pendingPreviews[key];
                _pendingPreviews.Remove(key);
            }
            try
            {
                await foreach (var part in ScreenPreviewFragments.SplitPacedAsync(next.Payload).ConfigureAwait(false))
                {
                    if (!await _sendGate.WaitAsync(PreviewCacheFreshness).ConfigureAwait(false)) break;
                    try
                    {
                        Func<byte[], CancellationToken, Task>? send;
                        lock (_gate) send = _sendRoster;
                        if (send is null || !Connected || !next.Valid()) break;
                        // Expiring the image must never cancel a WebSocket write already in progress.
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await send(part, timeout.Token).ConfigureAwait(false);
                    }
                    finally { _sendGate.Release(); }
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Preview delivery is best effort. The connection's normal loop owns teardown.
                Serilog.Log.Debug("Screen preview delivery failed. ErrorType={ErrorType}", error.GetType().Name);
            }
        }
    }
}
