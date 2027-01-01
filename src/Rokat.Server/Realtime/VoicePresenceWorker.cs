using Rokat.Application.Media;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Channels;

namespace Rokat.Server.Realtime;

/// <summary>Publishes versioned room presence snapshots when committed source observations change.</summary>
public sealed class VoicePresenceWorker(
    IServiceScopeFactory scopeFactory,
    ILogger<VoicePresenceWorker> logger,
    TimeProvider? timeProvider = null,
    PresenceChangeJournal? changeJournal = null) : BackgroundService
{
    private readonly Dictionary<Guid, VoicePresenceObservation> _observations = [];
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly PresenceChangeJournal _changes = changeJournal ?? new PresenceChangeJournal();
    private readonly SemaphoreSlim _observationGate = new(1, 1);
    private DateTimeOffset _nextFullRefresh = DateTimeOffset.MinValue;
    private DateTimeOffset? _lastObservedAt;
    private long _revision;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _changes.WaitForVoiceChangeAsync(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await PollAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Diagnostics.SafeWorkerFailure.Write(logger, exception, "VoicePresenceInvalidation");
            }
        }
    }

    /// <summary>Observes committed dirty rooms or reached liveness deadlines, with periodic recovery from missed changes.</summary>
    private async Task PollAsync(CancellationToken cancellationToken = default)
    {
        await _observationGate.WaitAsync(cancellationToken);
        try
        {
            await PollCoreAsync(cancellationToken);
        }
        finally
        {
            _observationGate.Release();
        }
    }

    private async Task PollCoreAsync(CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var pending = _changes.CaptureVoice(_revision);
        var fullRefresh = pending.FullRefresh || now >= _nextFullRefresh || now < _lastObservedAt;
        var dirtyIds = pending.DirtyIds.Concat(_observations.Where(x => x.Value.RefreshAt <= now)
            .Select(x => x.Key)).Distinct().ToArray();
        if (!fullRefresh && dirtyIds.Length == 0)
        {
            _lastObservedAt = now;
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IVoiceModerationStore>();
        var publisher = scope.ServiceProvider.GetRequiredService<VoicePresencePublisher>();
        var current =
            await store.GetPresenceObservationsForPublisherAsync(fullRefresh ? null : dirtyIds, cancellationToken);
        foreach (var observation in current)
        {
            var snapshot = observation.Snapshot;
            // Inventory heartbeats change liveness deadlines without changing the public room snapshot.
            if (!_observations.TryGetValue(snapshot.ChannelId, out var old) ||
                old.Snapshot.Epoch != snapshot.Epoch || old.Snapshot.Revision != snapshot.Revision)
                await publisher.PublishAsync(new VoicePresenceChanged(snapshot.ChannelId, snapshot.RoomId,
                    ToPresence(snapshot)), cancellationToken);
            _observations[snapshot.ChannelId] = observation;
        }

        var currentIds = current.Select(x => x.Snapshot.ChannelId).ToHashSet();
        var queriedIds = fullRefresh ? (Guid[])[.. _observations.Keys] : dirtyIds;
        foreach (var removed in queriedIds.Where(id => !currentIds.Contains(id))) _observations.Remove(removed);
        // Advance only after every publication succeeds so failed reads and deliveries retain their dirty revision.
        _revision = pending.Revision;
        if (fullRefresh) _nextFullRefresh = now.AddSeconds(30);
        _lastObservedAt = now;
    }

    private static VoiceChannelPresenceDto ToPresence(VoiceChannelSnapshot snapshot)
    {
        return new VoiceChannelPresenceDto(snapshot.ChannelId, snapshot.RoomId, snapshot.State,
            snapshot.ActiveCount, snapshot.MaxParticipants,
            (VoiceParticipantResponse[])[.. snapshot.Participants.Select(VoiceModerationEndpoints.Participant)], snapshot.Epoch,
            snapshot.Revision);
    }
}
