using System.Collections.Immutable;
using System.Diagnostics;
using Rokat.Application.Media;
using Rokat.Domain.Media;

namespace Rokat.Application.Diagnostics;

/// <summary>Publishes complete, bounded SFU counts while preserving missing and failed observations.</summary>
public sealed class ServerMediaMetricsReader(
    MediaOptions options,
    IMediaRoomInventory inventory,
    TimeProvider clock,
    ServerMetricsOptions? settings = null)
{
    private readonly ServerMetricsOptions _settings = settings ?? new ServerMetricsOptions();
    private long _attempts;
    private long _failures;
    public MediaInventoryCollectionMetrics? LastCollection { get; private set; }

    public async Task<IReadOnlyList<MetricReading>> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!options.Enabled) return Missing(MetricAvailability.NotAvailable);

        var started = Stopwatch.GetTimestamp();
        var requests = 0;
        var complete = false;
        string? failureReason = null;
        _attempts++;
        using var deadline =
            new CancellationTokenSource(TimeSpan.FromSeconds(_settings.MediaInventoryDeadlineSeconds), clock);
        using var collection = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        try
        {
            requests++;
            var rooms = await inventory.GetRoomsAsync(collection.Token).ConfigureAwait(false);
            var counts = new long[Names.Length];
            counts[0] = rooms.Count;
            var roomCounts = new long[rooms.Count][];
            await Parallel.ForEachAsync(Enumerable.Range(0, rooms.Count), new ParallelOptions
            {
                MaxDegreeOfParallelism = _settings.MediaInventoryConcurrency,
                CancellationToken = collection.Token
            }, async (roomIndex, token) =>
            {
                Interlocked.Increment(ref requests);
                var participants = await inventory.GetParticipantsAsync(rooms[roomIndex].Name, token)
                    .ConfigureAwait(false);
                var values = new long[Names.Length];
                values[1] = participants.Count;
                foreach (var participant in participants)
                    foreach (var track in participant.Tracks)
                    {
                        values[2] = checked(values[2] + 1);
                        var index = track.Source switch
                        {
                            MediaPublishSources.Microphone => 3,
                            MediaPublishSources.Camera => 4,
                            MediaPublishSources.Screen => 5,
                            MediaPublishSources.ScreenAudio => 6,
                            _ => 7
                        };
                        values[index] = checked(values[index] + 1);
                    }

                roomCounts[roomIndex] = values;
            }).ConfigureAwait(false);
            foreach (var values in roomCounts)
                for (var index = 1; index < counts.Length; index++)
                    counts[index] = checked(counts[index] + values[index]);
            // SFU may return an empty participant list for a deleted room.
            // Validate room incarnations again instead of treating that as zero.
            requests++;
            var currentRooms = await inventory.GetRoomsAsync(collection.Token).ConfigureAwait(false);
            collection.Token.ThrowIfCancellationRequested();
            if (rooms.Count != currentRooms.Count || !rooms.ToHashSet().SetEquals(currentRooms))
            {
                failureReason = "RoomInventoryChanged";
                return Missing(MetricAvailability.Failed);
            }
            var observedAt = clock.GetUtcNow();
            complete = true;
            return (MetricReading[])[.. Names.Select((name, index) => new MetricReading(name, inventory.MetricSource, "count",
                counts[index], observedAt, MetricAvailability.Available))];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // A failed or disappeared room invalidates the aggregate: a partial
            // total would understate real load, and a previous value would be stale.
            failureReason = deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested
                ? "DeadlineExceeded"
                : "DependencyUnavailable";
            return Missing(MetricAvailability.Failed);
        }
        finally
        {
            if (!complete && !cancellationToken.IsCancellationRequested) _failures++;
            LastCollection = new MediaInventoryCollectionMetrics(clock.GetUtcNow(),
                Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                _attempts, _failures, requests, complete, failureReason);
        }
    }

    private MetricReading[] Missing(MetricAvailability availability)
    {
        return [.. Names.Select(name => new MetricReading(name, inventory.MetricSource, "count", null, null, availability))];
    }

    private static readonly ImmutableArray<string> Names =
    [
        "sfu.rooms", "sfu.participants", "sfu.publications",
        "sfu.publications.microphone", "sfu.publications.camera",
        "sfu.publications.screen", "sfu.publications.screen_audio", "sfu.publications.unknown"
    ];
}
