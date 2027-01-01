using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Rokat.Application.Concurrency;
using Rokat.Application.Media;
using Rokat.Domain.Media;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Media;

/// <summary>Owns process-local admissions; room locks isolate SFU work and short profile leases serialize explicit entry.</summary>
public sealed class MediaRuntimeState(
    PresenceChangeJournal journal,
    ILogger<MediaRuntimeState>? logger = null,
    BotMediaRevocationQueue? botRevocations = null)
    : IDisposable
{
    internal Rokat.Application.Operations.ServerRuntimeSettingsControl DefaultRuntimeSettings { get; } =
        new(new Rokat.Application.Operations.ServerRuntimeSettingsDefaults());
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    private string BootId { get; } = Guid.NewGuid().ToString("N");
    internal string? OwnerPrefix { get; set; }
    private volatile bool _ready;

    internal bool Ready
    {
        get => _ready;
        set => _ready = value;
    }

    internal ConcurrentDictionary<Guid, RuntimeRoom> Rooms { get; } = new();
    private readonly Dictionary<Guid, (byte[] Projection, long Revision)> _publicPresence = [];
    private long _publicPresenceRevision;
    internal long LatestPublicPresenceRevision => Volatile.Read(ref _publicPresenceRevision);
    internal Guid PresenceEpoch { get; } = Guid.NewGuid();
    internal ConcurrentDictionary<Guid, RuntimeAdmission> Admissions { get; } = new();
    public (int ActiveRooms, int ActivePeers) ReadActiveCapacity()
    {
        var active = Admissions.Values.Where(admission => admission.RevokedAt is null).ToArray();
        return (active.Select(admission => admission.RoomId).Distinct(StringComparer.Ordinal).Count(), active.Length);
    }
    internal MediaRecoveryHistory Recovery { get; } = new();
    internal SemaphoreSlim AfkGate { get; } = new(1, 1);
    internal ConcurrentDictionary<Guid, RuntimeAfkPlacement> AfkPlacements { get; } = new();
    private readonly KeyedOperationGate<Guid> _profileGates = new();
    internal const MediaPublishSources ScreenSources = MediaAdmission.ScreenSources;

    internal RuntimeRoom Room(Guid channelId)
    {
        if (Rooms.TryGetValue(channelId, out var room)) return room;
        if (OwnerPrefix is null) throw new MediaAccessException("MediaUnavailable");
        room = Rooms.GetOrAdd(channelId,
            id => new RuntimeRoom(id, OwnerPrefix + BootId + "-" + Guid.NewGuid().ToString("N")));
        if (logger?.IsEnabled(LogLevel.Information) == true)
            logger.LogInformation("Media room created: ChannelId={ChannelId} RoomId={RoomId}", channelId, room.Id);
        return room;
    }

    internal IDisposable TrackEntry(Guid channelId, out RuntimeRoom room)
    {
        while (true)
        {
            room = Room(channelId);
            if (room.TryTrackEntry() is { } entry) return entry;
            // A caller may have read the old room just before its retirement.
            // Remove only that generation, then reserve an intent on the replacement.
            Rooms.TryRemove(new KeyValuePair<Guid, RuntimeRoom>(channelId, room));
        }
    }

    internal void Revoke(RuntimeAdmission admission, DateTimeOffset now, string reason)
    {
        var wasScreenPublisher = admission.Sources.HasFlag(MediaPublishSources.Screen);
        if (!admission.Revoke(now, reason)) return;
        Recovery.Revoke(admission);
        if (Rooms.TryGetValue(admission.ChannelId, out var room))
        {
            room.ActiveAdmissions.TryRemove(admission.Id, out _);
            if (wasScreenPublisher)
                foreach (var viewer in room.ActiveAdmissions.Values.Where(viewer => viewer.RevokedAt is null &&
                             viewer.WatchingScreenIdentity == admission.Identity))
                    viewer.Model.WatchScreen(null);
            room.Wake();
        }

        admission.SignalingLifetime.Cancel();
        if (admission.BotInstallationId.HasValue) botRevocations?.Schedule(admission.Id);
        if (logger?.IsEnabled(LogLevel.Information) == true)
            logger.LogInformation(
                "Media admission revoked: ChannelId={ChannelId} RoomId={RoomId} AdmissionId={AdmissionId} Reason={Reason}",
                admission.ChannelId, admission.RoomId, admission.Id, reason);
    }

    internal void AddAdmission(RuntimeRoom room, RuntimeAdmission admission, DateTimeOffset? loginExpiresAt,
        Guid? recoveredFrom = null)
    {
        if (!Admissions.TryAdd(admission.Id, admission))
            throw new InvalidOperationException("Duplicate admission identity.");
        if (loginExpiresAt.HasValue)
        {
            var moveName = recoveredFrom.HasValue && AfkPlacements.TryGetValue(admission.UserId, out var afk) &&
                           afk.SessionId == recoveredFrom && afk.AuthSessionId == admission.AuthSessionId
                ? afk.MovedToChannelName : null;
            Recovery.Admit(admission, loginExpiresAt.Value, recoveredFrom, moveName);
        }
        room.ActiveAdmissions[admission.Id] = admission;
        room.HasAdmissions = true;
        room.Wake();
    }

    internal void RetireRoom(RuntimeRoom room)
    {
        if (!room.TryRetire()) return;
        Rooms.TryRemove(new KeyValuePair<Guid, RuntimeRoom>(room.ChannelId, room));
        // Already queued callers can still reference the semaphore. They observe
        // retirement after acquiring it; the managed gate is collected with them.
    }

    internal void Prune(DateTimeOffset now)
    {
        Recovery.Prune(now);
        foreach (var placement in AfkPlacements.Where(x =>
                     x.Value.LastSeenAt + PresenceConstants.OnlineTimeToLive <= now))
            if (AfkPlacements.TryRemove(placement))
                Changed(placement.Value.ChannelId);
        var terminal = Admissions.Values.Where(x => x.RevokedAt is not null).OrderByDescending(x => x.RevokedAt)
            .ToArray();
        foreach (var admission in terminal.Where(x => !x.BotInstallationId.HasValue || x.RevocationConfirmed)
                     .Where((x, index) => index >= 4096 || x.RevokedAt < now.AddMinutes(-10)))
            if (Admissions.TryRemove(admission.Id, out _))
                admission.SignalingLifetime.Dispose();
    }

    internal void Changed(Guid channelId)
    {
        var change = new PresenceChangeSet();
        change.Channel(channelId);
        journal.Commit(change);
    }

    /// <summary>Assigns a version to the exact public projection while the caller holds the runtime gate.</summary>
    internal VoiceChannelSnapshot VersionSnapshot(VoiceChannelSnapshot snapshot)
    {
        var projection = JsonSerializer.SerializeToUtf8Bytes(snapshot with
        {
            Permissions = ChannelPermission.None,
            Restrictions = [],
            Epoch = Guid.Empty,
            Revision = 0
        });
        if (_publicPresence.TryGetValue(snapshot.ChannelId, out var previous) &&
            previous.Projection.AsSpan().SequenceEqual(projection))
            return snapshot with { Epoch = PresenceEpoch, Revision = previous.Revision };

        var revision = Interlocked.Increment(ref _publicPresenceRevision);
        _publicPresence[snapshot.ChannelId] = (projection, revision);
        return snapshot with { Epoch = PresenceEpoch, Revision = revision };
    }

    /// <summary>Forgets removed channels observed before a complete channel inventory.</summary>
    internal void ForgetMissingPublicPresence(IReadOnlySet<Guid> channels, long observedThrough)
    {
        foreach (var entry in _publicPresence.Where(entry => entry.Value.Revision <= observedThrough &&
                                                              !channels.Contains(entry.Key)).ToArray())
            _publicPresence.Remove(entry.Key);
    }

    /// <summary>Returns versions of previously observed public projections without materializing participant data.</summary>
    internal long PublicRevision(Guid channelId) =>
        _publicPresence.TryGetValue(channelId, out var snapshot) ? snapshot.Revision : 0;

    internal ValueTask<IDisposable> AcquireProfileAsync(Guid userId, CancellationToken ct)
    {
        return _profileGates.EnterAsync(userId, ct);
    }

    public void Dispose()
    {
        Gate.Dispose();
        AfkGate.Dispose();
        foreach (var room in Rooms.Values) room.Gate.Dispose();
        foreach (var admission in Admissions.Values)
        {
            admission.SignalingLifetime.Cancel();
            admission.SignalingLifetime.Dispose();
        }
    }
}

/// <summary>Owns current admissions, versioned wakeups and the monotonic schedule of a confirmed empty physical room.</summary>
internal sealed class RuntimeRoom(Guid channelId, string id)
{
    public bool IsTemporary { get; set; }
    public bool HasAdmissions { get; set; }

    /// <summary>Closes queued entry operations after the channel has been permanently removed.</summary>
    public void RetireDeleted()
    {
        Volatile.Write(ref _retired, true);
    }

    private static readonly TimeSpan IdleReconciliationInterval = TimeSpan.FromSeconds(30);
    private long _activityVersion;
    private long _observedVersion = -1;
    private long _observedTimestamp;
    private bool _idle;
    private int _pendingEntries;
    private bool _retired;
    private readonly object _lifetimeSync = new();
    public SemaphoreSlim Gate { get; } = new(1, 1);
    public ConcurrentDictionary<Guid, RuntimeAdmission> ActiveAdmissions { get; } = new();

    // Mutations require the room gate. The count also protects idle observations.
    // Global admission checks read pending moves without taking another room's gate.
    private readonly ConcurrentDictionary<Guid, (Guid SessionId, DateTimeOffset ExpiresAt, Guid Ticket)> _moveReservations = new();
    private int _reservationCount;

    public int ReservedSeats(DateTimeOffset now, Guid userId = default, Guid sessionId = default)
    {
        if (_moveReservations.Count == 0) return 0;
        foreach (var (key, reservation) in _moveReservations)
            if (reservation.ExpiresAt <= now) _moveReservations.TryRemove(key, out _);
        Volatile.Write(ref _reservationCount, _moveReservations.Count);
        return _moveReservations.Count - (_moveReservations.TryGetValue(userId, out var own) &&
            own.SessionId == sessionId ? 1 : 0);
    }

    public bool HasMove(Guid userId, Guid sessionId, DateTimeOffset now) =>
        _moveReservations.TryGetValue(userId, out var move) && move.SessionId == sessionId && move.ExpiresAt > now;

    public IEnumerable<Guid> PendingMoveTickets(DateTimeOffset now)
    {
        if (Volatile.Read(ref _reservationCount) == 0) yield break;
        foreach (var move in _moveReservations.Values)
            if (move.ExpiresAt > now) yield return move.Ticket;
    }

    public void ReserveMove(Guid userId, Guid sessionId, DateTimeOffset expiresAt)
    {
        _moveReservations[userId] = (sessionId, expiresAt, Guid.NewGuid());
        Volatile.Write(ref _reservationCount, _moveReservations.Count);
        Wake();
    }

    public void ConsumeMove(Guid userId, Guid sessionId)
    {
        if (!_moveReservations.TryGetValue(userId, out var own) || own.SessionId != sessionId) return;

        _moveReservations.TryRemove(userId, out _);
        Volatile.Write(ref _reservationCount, _moveReservations.Count);
        Wake();
    }

    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        if (!await TryWaitAsync(cancellationToken)) throw new MediaAccessException("MediaTransition");
    }

    public async Task<bool> TryWaitAsync(CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            await Gate.WaitAsync(cancellationToken);
            if (!Volatile.Read(ref _retired)) return true;
            Gate.Release();
            return false;
        }
        finally
        {
            RequestOperationTiming.Current?.RoomWait(Stopwatch.GetElapsedTime(started));
        }
    }

    public bool TryRetire()
    {
        lock (_lifetimeSync)
        {
            if (_retired || !IsIdle || Participants.Count != 0) return false;
            Volatile.Write(ref _retired, true);
            return true;
        }
    }

    public Guid ChannelId { get; } = channelId;
    public string Id { get; } = id;
    public long ActivityVersion => Interlocked.Read(ref _activityVersion);
    private bool Dirty => ActivityVersion != Interlocked.Read(ref _observedVersion);

    public bool IsIdle => Volatile.Read(ref _idle) && !Dirty && ActiveAdmissions.IsEmpty &&
                          Volatile.Read(ref _pendingEntries) == 0 && Volatile.Read(ref _reservationCount) == 0;

    public string? LastError { get; set; }
    public IReadOnlyList<MediaParticipantSnapshot> Participants { get; set; } = [];

    public void Wake()
    {
        Interlocked.Increment(ref _activityVersion);
    }

    public IDisposable? TryTrackEntry()
    {
        lock (_lifetimeSync)
        {
            if (_retired) return null;
            Interlocked.Increment(ref _pendingEntries);
            Wake();
            return new EntryLease(this);
        }
    }

    public void CompleteObservation(long version, long timestamp, bool empty)
    {
        Interlocked.Exchange(ref _observedTimestamp, timestamp);
        Interlocked.Exchange(ref _observedVersion, version);
        Volatile.Write(ref _idle,
            empty && ActiveAdmissions.IsEmpty && Volatile.Read(ref _pendingEntries) == 0 &&
            Volatile.Read(ref _reservationCount) == 0 && ActivityVersion == version);
    }

    public bool SkipPeriodicReconciliation(TimeProvider clock)
    {
        return IsIdle && LastError is null &&
               clock.GetElapsedTime(
                   Interlocked.Read(ref _observedTimestamp)) <
               IdleReconciliationInterval;
    }

    /// <summary>Keeps queued entry intents active even if an empty inventory finishes before their admission is inserted.</summary>
    private sealed class EntryLease(RuntimeRoom room) : IDisposable
    {
        private RuntimeRoom? _owner = room;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is not { } current) return;
            lock (current._lifetimeSync)
            {
                Interlocked.Decrement(ref current._pendingEntries);
                current.Wake();
            }
        }
    }
}

/// <summary>Holds a bounded admission lease, confirmed presence and one explicit screen authorization.</summary>
internal sealed class RuntimeAdmission(
    Guid id,
    Guid userId,
    Guid authSessionId,
    Guid channelId,
    string roomId,
    MediaPublishSources sources,
    DateTimeOffset now,
    Guid deviceId = default,
    string deviceName = "Unknown device")
{
    public MediaAdmission Model { get; } = new(id, userId, authSessionId, channelId, roomId, sources, now);
    public Guid Id => Model.Id;
    public Guid UserId => Model.UserId;
    public Guid AuthSessionId => Model.AuthSessionId;
    public Guid DeviceId { get; } = deviceId;
    public string DeviceName { get; } = deviceName;
    public Guid? BotInstallationId { get; init; }
    public long AuthorizationGeneration { get; init; }

    public Rokat.Application.Security.SessionPrincipal Principal => new(UserId, AuthSessionId, 0,
        BotInstallationId, AuthorizationGeneration, DeviceId: DeviceId, DeviceName: DeviceName);

    public MediaPublishSources ReceiveSources { get; set; } = MediaPublishSources.Microphone |
                                                              MediaPublishSources.Camera | MediaPublishSources.Screen |
                                                              MediaPublishSources.ScreenAudio;

    public bool RevocationConfirmed { get; set; }
    public Guid ChannelId => Model.ChannelId;
    public string RoomId => Model.RoomId;
    public string Identity => Model.Identity;
    public CancellationTokenSource SignalingLifetime { get; } = new();
    public MediaPublishSources Sources => Model.Sources;
    public MediaPublishSources? AppliedSources { get; set; }
    public string? ParticipantSid { get; set; }

    public ScreenShareQualityDto? ScreenQuality => Model.ScreenQuality is { } quality
        ? new ScreenShareQualityDto(quality.Width, quality.Height, quality.FramesPerSecond, quality.BitrateKbps)
        : null;

    public string? ScreenStopReason => Model.ScreenStopReason;
    public DateTimeOffset? LastPresentAt => Model.LastPresentAt;
    public DateTimeOffset? RevokedAt => Model.RevokedAt;
    public string? Reason => Model.Reason;
    public Guid? MoveRequestId => Model.MoveRequestId;
    public Guid? MovedToChannelId => Model.MovedToChannelId;
    public string? MovedToChannelName => Model.MovedToChannelName;
    public bool Present => Model.Present;
    public bool IsDeafened => Model.IsDeafened;
    public string? WatchingScreenIdentity => Model.WatchingScreenIdentity;
    public IReadOnlyList<MediaPublishedTrack> Tracks { get; private set; } = [];

    public bool Revoke(DateTimeOffset observedAt, string reason)
    {
        if (!Model.Revoke(observedAt, reason)) return false;
        Tracks = [];
        return true;
    }

    public void ConfirmPresence(DateTimeOffset observedAt, IReadOnlyList<MediaPublishedTrack> observed)
    {
        var snapshot = SnapshotTracks(Tracks, observed, Sources);
        Model.ConfirmPresence(observedAt);
        Tracks = snapshot;
    }

    private static IReadOnlyList<MediaPublishedTrack> SnapshotTracks(IReadOnlyList<MediaPublishedTrack> previous,
        IReadOnlyList<MediaPublishedTrack> observed, MediaPublishSources sources)
    {
        var count = 0;
        var unchanged = true;
        foreach (var track in observed)
        {
            if (!sources.HasFlag(track.Source)) continue;
            if (unchanged && (count >= previous.Count || previous[count] != track)) unchanged = false;
            count++;
        }

        if (unchanged && count == previous.Count) return previous;
        if (count == 0) return [];

        var snapshot = new MediaPublishedTrack[count];
        var next = 0;
        foreach (var track in observed)
        {
            if (sources.HasFlag(track.Source)) snapshot[next++] = track;
        }
        return Array.AsReadOnly(snapshot);
    }

    public void ObserveAbsence(DateTimeOffset observedAt)
    {
        Model.ObserveAbsence(observedAt);
        Tracks = [];
    }

    public static ScreenPublicationQuality Quality(ScreenShareQualityDto quality)
    {
        return new ScreenPublicationQuality(quality.Width, quality.Height, quality.FramesPerSecond,
            quality.BitrateKbps);
    }
}

internal sealed record RuntimeAfkPlacement(
    Guid UserId,
    Guid AuthSessionId,
    Guid ChannelId,
    string Name,
    Guid SessionId,
    DateTimeOffset LastSeenAt,
    Guid? MoveRequestId = null,
    Guid? MovedToChannelId = null,
    string? MovedToChannelName = null)
{
    public AfkPlacementDto ToDto()
    {
        return new AfkPlacementDto(ChannelId, Name, SessionId);
    }
}
