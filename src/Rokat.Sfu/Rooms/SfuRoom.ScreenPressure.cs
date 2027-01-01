using Rokat.Sfu.Transport;

namespace Rokat.Sfu.Rooms;

/// <summary>Applies sustained screen queue pressure through the existing publisher bitrate feedback.</summary>
internal sealed partial class SfuRoom
{
    private void HandleScreenQueuePressure(PeerSlot publisher, long generation, long revision,
        Span<(int Slot, long Handle, long Revision)> pressuredViewers)
    {
        var publisherHandle = publisher.Handle;
        var publisherEpoch = publisher.Epoch;
        var configuredBitrateKbps = publisher.ScreenTargetBitrateKbps;
        if (publisherHandle <= 0 || configuredBitrateKbps <= 0 ||
            !publisher.TryGetPublication(publisherHandle, 2, out var enabled, out var currentGeneration,
                out var currentRevision) || !enabled || currentGeneration != generation ||
            currentRevision != revision) return;

        var pressureCount = 0;
        foreach (var viewer in pressuredViewers)
        {
            if (viewer.Handle > 0 && _slots[viewer.Slot].TryGetSubscriptionRevision(viewer.Handle, publisher.Index, 2,
                    publisherEpoch, out var currentRevisionForViewer) && currentRevisionForViewer == viewer.Revision)
                pressuredViewers[pressureCount++] = viewer;
        }
        if (pressureCount == 0) return;

        var publisherKey = new ScreenBitrateEstimator.PublisherKey(publisher.Index, publisherHandle, publisherEpoch,
            generation, revision);
        Span<(int Slot, long Handle, long Revision)> activeViewers = stackalloc (int, long, long)[_slots.Length];
        var viewerCount = GetActiveScreenViewers(publisher, publisherEpoch, activeViewers);

        var target = _screenBitrate.RecordQueuePressures(publisherKey, pressuredViewers[..pressureCount],
            configuredBitrateKbps, activeViewers[..viewerCount]);
        if (target.ShouldSend &&
            PionNativeClient.TrySendScreenTargetBitrate(publisherHandle, target.BitrateKbps, publisher.ScreenCodec))
            _screenBitrate.MarkSent(publisherKey, target.BitrateKbps);
    }

    private int GetActiveScreenViewers(PeerSlot publisher, long publisherEpoch,
        Span<(int Slot, long Handle, long Revision)> activeViewers)
    {
        var viewerCount = 0;
        foreach (var candidate in _slots)
        {
            if (candidate.Index == publisher.Index) continue;
            var candidateHandle = candidate.Handle;
            if (candidateHandle > 0 && candidate.TryGetSubscriptionRevision(candidateHandle, publisher.Index, 2,
                    publisherEpoch, out var candidateRevision))
                activeViewers[viewerCount++] = (candidate.Index, candidateHandle, candidateRevision);
        }
        return viewerCount;
    }
}
