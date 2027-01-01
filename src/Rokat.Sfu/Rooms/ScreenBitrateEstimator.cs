namespace Rokat.Sfu.Rooms;

/// <summary>Combines fresh Pion estimates for a shared screen stream on the native packet reader.</summary>
internal sealed class ScreenBitrateEstimator(TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PressureWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PressureRecoveryQuietPeriod = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ConfirmedRecoveryInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PressureHold = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PressureRecoveryInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PressureExpiration = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<(int Publisher, int Viewer), ViewerEstimate> _viewers = [];
    private readonly Dictionary<(int Publisher, int Viewer), QueuePressure> _queuePressures = [];
    private readonly Dictionary<int, (PublisherKey Key, int BitrateKbps, long SentAt)> _sentTargets = [];

    public (int BitrateKbps, bool ShouldSend) Update(PublisherKey publisher, int viewerSlot, long viewerHandle,
        long subscriptionRevision, int configuredBitrateKbps,
        ReadOnlySpan<(int Slot, long Handle, long Revision)> activeViewers, int congestionTargetKbps,
        TimeSpan remainingValidity, int networkEpoch, bool clearMediaAck)
    {
        var now = _timeProvider.GetTimestamp();
        var bitrateKbps = Math.Clamp(congestionTargetKbps, Math.Min(300, configuredBitrateKbps), configuredBitrateKbps);
        var estimate = new ViewerEstimate(publisher, viewerHandle, subscriptionRevision,
            bitrateKbps, now, remainingValidity, networkEpoch);
        UpdateConfirmedRecovery(viewerSlot, estimate, clearMediaAck);
        _viewers[(publisher.Slot, viewerSlot)] = estimate;

        var target = 0;
        foreach (var active in activeViewers)
        {
            if (!_viewers.TryGetValue((publisher.Slot, active.Slot), out var current) ||
                current.Publisher != publisher || current.ViewerHandle != active.Handle ||
                current.SubscriptionRevision != active.Revision ||
                _timeProvider.GetElapsedTime(current.ReceivedAt, now) >= current.ValidFor)
                continue;
            target = Math.Max(target, current.BitrateKbps);
        }

        var pressureTarget = GetActivePressureCap(publisher, configuredBitrateKbps, activeViewers, now);
        if (pressureTarget > 0) target = Math.Min(target, pressureTarget);
        if (target == 0) return (configuredBitrateKbps, false);
        var shouldSend = !_sentTargets.TryGetValue(publisher.Slot, out var previous) ||
                         previous.Key != publisher ||
                         previous.BitrateKbps != target ||
                         _timeProvider.GetElapsedTime(previous.SentAt, now) >= RefreshInterval;
        return (target, shouldSend);
    }

    public (int BitrateKbps, bool ShouldSend) RecordQueuePressure(PublisherKey publisher, int viewerSlot,
        long viewerHandle, long subscriptionRevision, int configuredBitrateKbps,
        ReadOnlySpan<(int Slot, long Handle, long Revision)> activeViewers)
    {
        ReadOnlySpan<(int Slot, long Handle, long Revision)> pressuredViewers =
            [(viewerSlot, viewerHandle, subscriptionRevision)];
        return RecordQueuePressures(publisher, pressuredViewers, configuredBitrateKbps, activeViewers);
    }

    /// <summary>Records pressure for one completed frame and computes its shared target once.</summary>
    public (int BitrateKbps, bool ShouldSend) RecordQueuePressures(PublisherKey publisher,
        ReadOnlySpan<(int Slot, long Handle, long Revision)> pressuredViewers, int configuredBitrateKbps,
        ReadOnlySpan<(int Slot, long Handle, long Revision)> activeViewers)
    {
        var now = _timeProvider.GetTimestamp();
        foreach (var viewer in pressuredViewers)
            RecordQueuePressure(publisher, viewer.Slot, viewer.Handle, viewer.Revision, configuredBitrateKbps, now);
        return GetQueuePressureTarget(publisher, configuredBitrateKbps, activeViewers, now);
    }

    private void RecordQueuePressure(PublisherKey publisher, int viewerSlot, long viewerHandle,
        long subscriptionRevision, int configuredBitrateKbps, long now)
    {
        var key = (publisher.Slot, viewerSlot);
        if (!_queuePressures.TryGetValue(key, out var pressure) ||
            !pressure.Matches(publisher, viewerHandle, subscriptionRevision) ||
            _timeProvider.GetElapsedTime(pressure.LastPressureAt, now) >= PressureExpiration)
        {
            var baseBitrateKbps = GetCurrentBitrate(publisher, viewerSlot, viewerHandle, subscriptionRevision, now,
                configuredBitrateKbps);
            _queuePressures[key] = new QueuePressure(publisher, viewerHandle, subscriptionRevision, now,
                baseBitrateKbps, EventsInWindow: 1, Level: 0);
            return;
        }

        var decayedLevel = GetPressureLevel(pressure, now);
        var eventsInWindow = _timeProvider.GetElapsedTime(pressure.LastPressureAt, now) <= PressureWindow
            ? pressure.EventsInWindow + 1
            : 1;
        var level = decayedLevel;
        if (eventsInWindow >= 2)
        {
            level = Math.Min(3, level + 1);
            eventsInWindow = 0;
        }

        pressure = pressure with
        {
            LastPressureAt = now,
            EventsInWindow = eventsInWindow,
            Level = level,
            ConfirmedSteps = 0,
            RecoveryStartedAt = null
        };
        _queuePressures[key] = pressure;

    }

    private int GetCurrentBitrate(PublisherKey publisher, int viewerSlot, long viewerHandle, long revision, long now,
        int configuredBitrateKbps)
    {
        if (_viewers.TryGetValue((publisher.Slot, viewerSlot), out var estimate) &&
            estimate.Publisher == publisher && estimate.ViewerHandle == viewerHandle &&
            estimate.SubscriptionRevision == revision &&
            _timeProvider.GetElapsedTime(estimate.ReceivedAt, now) < estimate.ValidFor)
            return estimate.BitrateKbps;

        return _sentTargets.TryGetValue(publisher.Slot, out var previous) && previous.Key == publisher
            ? Math.Min(configuredBitrateKbps, previous.BitrateKbps)
            : configuredBitrateKbps;
    }

    private (int BitrateKbps, bool ShouldSend) GetQueuePressureTarget(PublisherKey publisher,
        int configuredBitrateKbps, ReadOnlySpan<(int Slot, long Handle, long Revision)> activeViewers, long now)
    {
        var target = 0;
        foreach (var active in activeViewers)
        {
            var bitrate = GetCurrentBitrate(publisher, active.Slot, active.Handle, active.Revision, now,
                configuredBitrateKbps);
            target = Math.Max(target, bitrate);
        }

        var pressureTarget = GetActivePressureCap(publisher, configuredBitrateKbps, activeViewers, now);
        if (pressureTarget == 0) return (target == 0 ? configuredBitrateKbps : target, false);
        target = Math.Min(target, pressureTarget);
        if (_sentTargets.TryGetValue(publisher.Slot, out var previous) && previous.Key == publisher)
            target = Math.Min(target, previous.BitrateKbps);
        var shouldSend = !_sentTargets.TryGetValue(publisher.Slot, out previous) ||
                         previous.Key != publisher || previous.BitrateKbps != target ||
                         _timeProvider.GetElapsedTime(previous.SentAt, now) >= RefreshInterval;
        return (target, shouldSend);
    }

    private int GetActivePressureCap(PublisherKey publisher, int configuredBitrateKbps,
        ReadOnlySpan<(int Slot, long Handle, long Revision)> activeViewers, long now)
    {
        var pressureTarget = 0;
        foreach (var active in activeViewers)
        {
            if (!_queuePressures.TryGetValue((publisher.Slot, active.Slot), out var pressure) ||
                !pressure.Matches(publisher, active.Handle, active.Revision)) continue;

            var level = GetPressureLevel(pressure, now);
            if (level == 0) continue;
            var reduced = Math.Max(Math.Min(300, configuredBitrateKbps),
                (int)(pressure.BaseBitrateKbps * GetPressureScale(level)));
            pressureTarget = pressureTarget == 0 ? reduced : Math.Min(pressureTarget, reduced);
        }

        return pressureTarget;
    }

    private int GetPressureLevel(in QueuePressure pressure, long now)
    {
        var elapsed = _timeProvider.GetElapsedTime(pressure.LastPressureAt, now);
        if (elapsed >= PressureExpiration) return 0;
        var recoverySteps = elapsed <= PressureHold ? 0 :
            (int)((elapsed - PressureHold).Ticks / PressureRecoveryInterval.Ticks);
        return Math.Max(0, pressure.Level - Math.Max(recoverySteps, pressure.ConfirmedSteps));
    }

    private void UpdateConfirmedRecovery(int viewerSlot, in ViewerEstimate estimate, bool clearMediaAck)
    {
        var key = (estimate.Publisher.Slot, viewerSlot);
        if (!_queuePressures.TryGetValue(key, out var pressure) ||
            !pressure.Matches(estimate.Publisher, estimate.ViewerHandle, estimate.SubscriptionRevision) ||
            GetPressureLevel(pressure, estimate.ReceivedAt) == 0) return;

        var now = estimate.ReceivedAt;
        if (_timeProvider.GetElapsedTime(pressure.LastPressureAt, now) < PressureRecoveryQuietPeriod) return;

        // Only consecutive valid observations from this subscription can shorten the normal hold.
        if (!clearMediaAck || estimate.ValidFor <= TimeSpan.Zero || estimate.BitrateKbps < pressure.BaseBitrateKbps)
            _queuePressures[key] = pressure with { RecoveryStartedAt = null };
        else if (pressure.RecoveryStartedAt is not { } start || !_viewers.TryGetValue(key, out var previous) ||
                 previous.NetworkEpoch != estimate.NetworkEpoch ||
                 !pressure.Matches(previous.Publisher, previous.ViewerHandle, previous.SubscriptionRevision) ||
                 _timeProvider.GetElapsedTime(previous.ReceivedAt, now) >= previous.ValidFor)
            _queuePressures[key] = pressure with { RecoveryStartedAt = now };
        else if (_timeProvider.GetElapsedTime(start, now) >= ConfirmedRecoveryInterval)
            _queuePressures[key] = pressure with { ConfirmedSteps = pressure.ConfirmedSteps + 1, RecoveryStartedAt = now };
    }

    private static double GetPressureScale(int level) => level switch
    {
        1 => 0.75,
        2 => 0.5,
        _ => 0.35
    };

    public void MarkSent(PublisherKey publisher, int bitrateKbps) =>
        _sentTargets[publisher.Slot] = (publisher, bitrateKbps, _timeProvider.GetTimestamp());

    public readonly record struct PublisherKey(int Slot, long Handle, long Epoch, long Generation, long Revision);

    private readonly record struct ViewerEstimate(
        PublisherKey Publisher,
        long ViewerHandle,
        long SubscriptionRevision,
        int BitrateKbps,
        long ReceivedAt,
        TimeSpan ValidFor,
        int NetworkEpoch);

    private readonly record struct QueuePressure(
        PublisherKey Publisher,
        long ViewerHandle,
        long SubscriptionRevision,
        long LastPressureAt,
        int BaseBitrateKbps,
        int EventsInWindow,
        int Level,
        int ConfirmedSteps = 0,
        long? RecoveryStartedAt = null)
    {
        public bool Matches(PublisherKey publisher, long viewerHandle, long revision) =>
            Publisher == publisher && ViewerHandle == viewerHandle && SubscriptionRevision == revision;
    }
}
