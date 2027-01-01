using Microsoft.EntityFrameworkCore;
using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Domain.Media;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Media;

/// <summary>Owns room-local admission and reconciliation; a participant failure never replaces a healthy shared room.</summary>
public sealed partial class RuntimeMediaSessionStore(
    RokatDbContext database,
    MediaRuntimeState state,
    IMediaRoomControl control,
    TimeProvider clock,
    TemporaryRoomPurger? temporaryRooms = null,
    BotMediaRevocationQueue? botRevocations = null,
    IRealtimeConnectionRegistry? realtime = null,
    Rokat.Application.Operations.ServerRuntimeSettingsControl? runtime = null) : IMediaSessionStore, IScreenShareAuthorizationStore,
    IMediaSignalingAdmissionStore, IAfkStore,
    IMemberVoiceMover, ITemporaryRoomStore
{
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(30);
    private Rokat.Application.Operations.ServerRuntimeSettingsControl Runtime => runtime ?? state.DefaultRuntimeSettings;
    private readonly MediaAdmissionRulesReader _rulesReader = new(database, clock);

    public Task<MediaSessionAccess> EnterAsync(SessionPrincipal principal, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        return EnterCoreAsync(principal, channelId, null, null, cancellationToken);
    }

    public Task<MediaSessionAccess> RecoverAsync(SessionPrincipal principal, Guid channelId, Guid previousSessionId,
        CancellationToken cancellationToken = default)
    {
        return previousSessionId == Guid.Empty || principal.IsBot
            ? throw new MediaAccessException("MediaSessionConflict")
            : EnterCoreAsync(principal, channelId, null, previousSessionId, cancellationToken);
    }

    public Task<MediaSessionAccess> TransferAsync(SessionPrincipal principal, Guid channelId,
        Guid expectedExistingSessionId, CancellationToken cancellationToken = default)
    {
        return expectedExistingSessionId == Guid.Empty
            ? throw new MediaAccessException("MediaSessionConflict")
            : EnterCoreAsync(principal, channelId, expectedExistingSessionId, null, cancellationToken);
    }

    private async Task<MediaSessionAccess> EnterCoreAsync(SessionPrincipal principal, Guid channelId,
        Guid? expectedExistingSessionId, Guid? previousSessionId, CancellationToken cancellationToken)
    {
        using var profile = await state.AcquireProfileAsync(principal.UserId, cancellationToken);
        if (!state.Ready) throw new MediaAccessException("MediaUnavailable");
        var rules = await _rulesReader.ReadAsync(principal, channelId, cancellationToken);
        var current = state.Admissions.Values.SingleOrDefault(x => x.UserId == principal.UserId && x.RevokedAt is null);
        RequireRecovery(principal, channelId, previousSessionId, current);
        if (expectedExistingSessionId.HasValue && current?.Id != expectedExistingSessionId.Value)
            throw new MediaAccessException("MediaSessionConflict");
        if (current is not null && (current.AuthSessionId != principal.SessionId || current.ChannelId != channelId))
        {
            if (!expectedExistingSessionId.HasValue)
                throw new MediaAccessException("MediaSessionConflict");
            return await ReplaceExistingAsync(principal, current, channelId, cancellationToken);
        }

        // An entry intent invalidates a concurrent empty observation before it waits for the room gate.
        using var entry = state.TrackEntry(channelId, out var room);
        await room.WaitAsync(cancellationToken);
        try
        {
            room.IsTemporary = rules.Channel.IsTemporary;
            Expire(room, clock.GetUtcNow());
            await RequireEntryRoomAsync(room);

            current = state.Admissions.Values.SingleOrDefault(x => x.UserId == principal.UserId && x.RevokedAt is null);
            // Waiting for the room or expiring pending participants can invalidate a conditional renewal.
            RequireRecovery(principal, channelId, previousSessionId, current);
            if (expectedExistingSessionId.HasValue && current?.Id != expectedExistingSessionId.Value)
                throw new MediaAccessException("MediaSessionConflict");
            if (current is not null)
            {
                if (current.AuthSessionId != principal.SessionId || current.ChannelId != channelId)
                    throw new MediaAccessException("MediaSessionConflict");
                rules = await _rulesReader.ReadAsync(principal, channelId, cancellationToken);
                await ApplyRulesAsync(current, rules, cancellationToken);
                RemoveAfk(principal.UserId);
                return Access(current, rules);
            }

            await ObserveEntryRoomAsync(room, cancellationToken);

            rules = await _rulesReader.ReadAsync(principal, channelId, cancellationToken);
            var occupied = room.ActiveAdmissions.Count +
                           room.ReservedSeats(clock.GetUtcNow(), principal.UserId, principal.SessionId);
            if (!room.HasMove(principal.UserId, principal.SessionId, clock.GetUtcNow()) &&
                IsRoomFull(rules.Channel.MaxParticipants, occupied))
                throw new MediaAccessException("VoiceChannelFull");
            var admission = new RuntimeAdmission(Guid.NewGuid(), principal.UserId, principal.SessionId, channelId,
                room.Id, rules.Sources & ~MediaRuntimeState.ScreenSources, clock.GetUtcNow(),
                principal.DeviceId ?? Guid.Empty, principal.DeviceName ?? "Unknown device")
            {
                BotInstallationId = principal.BotInstallationId,
                AuthorizationGeneration = principal.AuthorizationGeneration,
                ReceiveSources = rules.ReceiveSources
            };
            RequireRecovery(principal, channelId, previousSessionId, null);
            await AddAdmissionAsync(room, admission, rules.Auth?.AccessExpiresAt, previousSessionId,
                rules.Channel.MaxParticipants, occupied, cancellationToken);
            state.Changed(channelId);
            RemoveAfk(principal.UserId);
            return Access(admission, rules);
        }
        finally
        {
            room.Gate.Release();
        }
    }

    /// <summary>Checks recovery under the profile gate and again after waiting for the destination room.</summary>
    private void RequireRecovery(SessionPrincipal principal, Guid channelId, Guid? previousSessionId, RuntimeAdmission? current)
    {
        if (previousSessionId is not { } previous) return;
        if (state.AfkPlacements.TryGetValue(principal.UserId, out var afk))
        {
            if (current is null && afk.AuthSessionId == principal.SessionId && afk.SessionId == previous &&
                afk.MovedToChannelId == channelId) return;
        }
        else if (state.Recovery.CanRecover(principal, previous, channelId, current?.Id, clock.GetUtcNow()))
            return;
        throw new MediaAccessException("MediaSessionConflict");
    }

    private async Task<MediaSessionAccess> ReplaceExistingAsync(SessionPrincipal principal, RuntimeAdmission previous,
        Guid channelId, CancellationToken ct)
    {
        // Moves and replacements use the same gate order, so reciprocal transitions cannot deadlock.
        using var entry = state.TrackEntry(channelId, out var destination);
        var source = ExistingRoom(previous);
        var rooms = new[] { source, destination }.Distinct().OrderBy(room => room.ChannelId).ToArray();
        var acquired = 0;
        try
        {
            foreach (var room in rooms)
            {
                await room.WaitAsync(ct);
                acquired++;
            }

            var rules = await _rulesReader.ReadAsync(principal, channelId, ct);
            destination.IsTemporary = rules.Channel.IsTemporary;
            Expire(destination, clock.GetUtcNow());
            await RequireEntryRoomAsync(destination);
            await ObserveEntryRoomAsync(destination, ct, rooms);
            if (source != destination) Expire(source, clock.GetUtcNow());
            if (previous.RevokedAt is not null) throw new MediaAccessException("MediaSessionConflict");

            // All target refusals precede retiring the healthy source. Replacing within the same room reuses its seat.
            rules = await _rulesReader.ReadAsync(principal, channelId, ct);
            var occupied = destination.ActiveAdmissions.Count +
                           destination.ReservedSeats(clock.GetUtcNow(), principal.UserId, principal.SessionId) -
                           (previous.RevokedAt is null && previous.RoomId == destination.Id ? 1 : 0);
            if (IsRoomFull(rules.Channel.MaxParticipants, occupied))
                throw new MediaAccessException("VoiceChannelFull");
            var admission = new RuntimeAdmission(Guid.NewGuid(), principal.UserId, principal.SessionId, channelId,
                destination.Id, rules.Sources & ~MediaRuntimeState.ScreenSources, clock.GetUtcNow(),
                principal.DeviceId ?? Guid.Empty, principal.DeviceName ?? "Unknown device")
            {
                BotInstallationId = principal.BotInstallationId,
                AuthorizationGeneration = principal.AuthorizationGeneration,
                ReceiveSources = rules.ReceiveSources
            };

            var replacesActiveAdmission = previous.RevokedAt is null;
            var activeAdmissions = state.Admissions.Values.Where(item => item.RevokedAt is null).ToArray();
            var releasedRoomId = replacesActiveAdmission && source != destination &&
                                 activeAdmissions.Count(item => item.RoomId == source.Id) == 1
                ? source.Id
                : null;
            var reservationId = await ReserveAdmissionAsync(destination.Id, releasedRoomId,
                replacesActiveAdmission ? previous.Id : null, rules.Channel.MaxParticipants, occupied, ct);
            try
            {
                if (replacesActiveAdmission)
                {
                    ct.ThrowIfCancellationRequested();
                    state.Revoke(previous, clock.GetUtcNow(), "SessionReplaced");
                    state.Changed(previous.ChannelId);
                    // Retiring the old admission is irreversible. Finish removing its SFU peer even if
                    // the HTTP request is cancelled after this point, then publish the reserved destination.
                    using var completion = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    await RemoveAsync(source, previous.Identity, completion.Token, source == destination);
                }

                foreach (var retired in state.Admissions.Values.Where(x => x.UserId == principal.UserId &&
                                                                           x.AuthSessionId != principal.SessionId &&
                                                                           x.RevokedAt is not null))
                    retired.Model.RecordSessionReplacement();
                await AddAdmissionAsync(destination, admission, rules.Auth?.AccessExpiresAt, null,
                    rules.Channel.MaxParticipants, occupied, CancellationToken.None, reservationId);
                reservationId = Guid.Empty;
                state.Changed(channelId);
                RemoveAfk(principal.UserId);
                return Access(admission, rules);
            }
            finally
            {
                if (reservationId != Guid.Empty)
                    await ReleaseReservationAsync(reservationId, CancellationToken.None);
            }
        }
        finally
        {
            for (var index = acquired - 1; index >= 0; index--) rooms[index].Gate.Release();
        }
    }

    private async Task AddAdmissionAsync(RuntimeRoom room, RuntimeAdmission admission, DateTimeOffset? expiresAt,
        Guid? previousSessionId, int? channelMaximum, int occupied, CancellationToken cancellationToken,
        Guid existingReservation = default)
    {
        await Runtime.AdmissionGate.WaitAsync(cancellationToken);
        var reservationId = existingReservation;
        try
        {
            if (reservationId == Guid.Empty &&
                !room.HasMove(admission.UserId, admission.AuthSessionId, clock.GetUtcNow()))
            {
                if (IsRoomFull(channelMaximum, occupied))
                    throw new MediaAccessException("VoiceChannelFull");
                reservationId = ReserveAdmissionUnderGate(room.Id, null, null);
            }
            state.AddAdmission(room, admission, expiresAt, previousSessionId);
            room.ConsumeMove(admission.UserId, admission.AuthSessionId);
        }
        finally
        {
            if (reservationId != Guid.Empty) Runtime.ReleaseReservation(reservationId);
            Runtime.AdmissionGate.Release();
        }
    }

    private async Task<Guid> ReserveAdmissionAsync(string targetRoomId, string? releasedRoomId,
        Guid? releasedAdmissionId,
        int? channelMaximum, int occupied, CancellationToken cancellationToken)
    {
        await Runtime.AdmissionGate.WaitAsync(cancellationToken);
        try
        {
            if (IsRoomFull(channelMaximum, occupied)) throw new MediaAccessException("VoiceChannelFull");
            return ReserveAdmissionUnderGate(targetRoomId, releasedRoomId, releasedAdmissionId);
        }
        finally { Runtime.AdmissionGate.Release(); }
    }

    private Guid ReserveAdmissionUnderGate(string targetRoomId, string? releasedRoomId, Guid? releasedAdmissionId)
    {
        var active = state.Admissions.Values.Where(item => item.RevokedAt is null).ToArray();
        var activeRooms = active.Select(item => item.RoomId).ToHashSet(StringComparer.Ordinal);
        var activeIds = active.Select(item => item.Id).ToList();
        var now = clock.GetUtcNow();
        foreach (var room in state.Rooms.Values)
            foreach (var ticket in room.PendingMoveTickets(now))
            {
                activeIds.Add(ticket);
                activeRooms.Add(room.Id);
                if (releasedRoomId == room.Id) releasedRoomId = null;
            }
        if (!Runtime.TryReserveAdmission(activeRooms, activeIds, targetRoomId,
                releasedRoomId, releasedAdmissionId,
                out var reservationId, out var failureCode))
            throw new MediaAccessException(failureCode ?? "MediaUnavailable");
        return reservationId;
    }

    private async Task ReleaseReservationAsync(Guid reservationId, CancellationToken cancellationToken)
    {
        await Runtime.AdmissionGate.WaitAsync(cancellationToken);
        try { Runtime.ReleaseReservation(reservationId); }
        finally { Runtime.AdmissionGate.Release(); }
    }

    private async Task RequireEntryRoomAsync(RuntimeRoom room)
    {
        if (!room.IsTemporary || !room.HasAdmissions || !room.ActiveAdmissions.IsEmpty ||
            room.ReservedSeats(clock.GetUtcNow()) > 0) return;
        await DeleteEmptyTemporaryRoomAsync(room);
        throw new MediaAccessException("ChannelNotFound");
    }

    private async Task ObserveEntryRoomAsync(RuntimeRoom room, CancellationToken ct,
        RuntimeRoom[]? lockedRooms = null)
    {
        var observationVersion = room.ActivityVersion;
        var observed = await NetworkAsync(token => control.GetParticipantsAsync(room.Id, token), ct);
        var missing = room.IsTemporary ? MissingParticipants(room, observed) : null;
        if (missing is { Count: > 0 })
        {
            // A temporary room must still exist before a transfer can revoke its source.
            // Drop both room locks, then restore the caller's lock ownership in the original order.
            var participants = room.Participants;
            lockedRooms ??= [room];
            for (var i = lockedRooms.Length - 1; i >= 0; i--) lockedRooms[i].Gate.Release();
            try
            {
                observed = await ConfirmParticipantsAsync(room, ct);
            }
            finally
            {
                foreach (var held in lockedRooms) await held.Gate.WaitAsync(CancellationToken.None);
            }
            if (state.Rooms.GetValueOrDefault(room.ChannelId) != room)
                throw new MediaAccessException("ChannelNotFound");
            if (room.ActivityVersion != observationVersion || !ReferenceEquals(room.Participants, participants))
                throw new MediaAccessException("MediaTransition");
        }

        await ObserveAsync(room, observed, observationVersion, ct, suspectedMissing: missing);
        await RequireEntryRoomAsync(room);
    }

    private static HashSet<string> MissingParticipants(RuntimeRoom room, IReadOnlyList<MediaParticipantSnapshot> observed)
    {
        var present = observed.Select(participant => participant.Identity).ToHashSet(StringComparer.Ordinal);
        return room.ActiveAdmissions.Values.Where(admission => admission.Present && !present.Contains(admission.Identity))
            .Select(admission => admission.Identity).ToHashSet(StringComparer.Ordinal);
    }

    private async Task<IReadOnlyList<MediaParticipantSnapshot>> ConfirmParticipantsAsync(RuntimeRoom room, CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(300), ct);
        return await NetworkAsync(token => control.GetParticipantsAsync(room.Id, token), ct);
    }

    public async Task LeaveAsync(SessionPrincipal principal, Guid sessionId, CancellationToken ct = default)
    {
        using var profile = await state.AcquireProfileAsync(principal.UserId, ct);
        if (state.AfkPlacements.TryGetValue(principal.UserId, out var placement) &&
            placement.AuthSessionId == principal.SessionId &&
            placement.SessionId == sessionId) RemoveAfk(principal.UserId);
        var admission = Owned(principal, sessionId, true);
        if (admission is null || admission.RevokedAt is not null) return;
        var room = ExistingRoom(admission);
        if (!await room.TryWaitAsync(ct)) return;
        try
        {
            if (admission.RevokedAt is not null) return;
            state.Revoke(admission, clock.GetUtcNow(), "Left");
            state.Changed(admission.ChannelId);
            await RemoveAsync(room, admission.Identity, ct);
        }
        finally
        {
            room.Gate.Release();
        }
    }

    /// <summary>Updates only the authenticated owner's current admission and invalidates its public voice snapshot.</summary>
    public async Task SetPlaybackStateAsync(SessionPrincipal principal, Guid sessionId, bool deafened,
        string? watchingScreenIdentity,
        CancellationToken ct = default)
    {
        if (watchingScreenIdentity is not null &&
            (string.IsNullOrWhiteSpace(watchingScreenIdentity) || watchingScreenIdentity.Length > 256))
            throw new ArgumentException("A bounded screen publisher identity is required.");
        using var profile = await state.AcquireProfileAsync(principal.UserId, ct);
        var admission = Owned(principal, sessionId)!;
        var room = ExistingRoom(admission);
        await room.WaitAsync(ct);
        try
        {
            if (admission.RevokedAt is not null) throw new MediaAccessException("AdmissionExpired");
            await _rulesReader.ReadAsync(principal, admission.ChannelId, ct);
            RuntimeAdmission? publisher = null;
            if (watchingScreenIdentity is not null)
            {
                publisher = room.ActiveAdmissions.Values.FirstOrDefault(candidate =>
                    candidate.Identity == watchingScreenIdentity && candidate.Id != admission.Id &&
                    candidate.Sources.HasFlag(MediaPublishSources.Screen));
                if (publisher is null)
                {
                    if (watchingScreenIdentity == admission.Identity ||
                        state.Admissions.Values.Any(candidate => candidate.Identity == watchingScreenIdentity &&
                                                                 (candidate.ChannelId != admission.ChannelId ||
                                                                  candidate.RoomId != room.Id)))
                        throw new MediaAccessException("Forbidden");
                    throw new MediaAccessException("WatchTargetUnavailable");
                }

                if (!publisher.Present || publisher.Tracks.All(track => track.Source != MediaPublishSources.Screen))
                {
                    var version = room.ActivityVersion;
                    await ObserveAsync(room,
                        await NetworkAsync(token => control.GetParticipantsAsync(room.Id, token), ct), version, ct);
                    if (admission.RevokedAt is not null) throw new MediaAccessException("AdmissionExpired");
                    if (publisher.RevokedAt is not null || !publisher.Present ||
                        !publisher.Sources.HasFlag(MediaPublishSources.Screen) ||
                        publisher.Tracks.All(track => track.Source != MediaPublishSources.Screen))
                        throw new MediaAccessException("WatchTargetUnavailable");
                }
            }

            if (admission.IsDeafened == deafened &&
                admission.WatchingScreenIdentity == watchingScreenIdentity) return;
            admission.Model.WatchScreen(publisher?.Model);
            admission.Model.ChangeDeafened(deafened);
            state.Changed(admission.ChannelId);
        }
        finally
        {
            room.Gate.Release();
        }
    }

    public async Task<MediaSessionStatus> GetStatusAsync(SessionPrincipal principal, Guid sessionId,
        CancellationToken ct = default)
    {
        if (state.AfkPlacements.TryGetValue(principal.UserId, out var silent) &&
            silent.AuthSessionId == principal.SessionId && silent.SessionId == sessionId)
        {
            await RequireAfkSessionAsync(principal, ct);
            return new MediaSessionStatus(sessionId, silent.ChannelId, null, MediaSessionState.Revoked, false, "Afk",
                AfkPlacement: silent.ToDto());
        }

        var admission = Owned(principal, sessionId, true);
        if (admission is null)
            return state.Recovery.LastDecision(principal, sessionId, clock.GetUtcNow()) ??
                   new MediaSessionStatus(sessionId, Guid.Empty, null, MediaSessionState.Revoked, false,
                       "AdmissionExpired", true);
        var room = state.Rooms.TryGetValue(admission.ChannelId, out var found) && found.Id == admission.RoomId
                                                                               && await found.TryWaitAsync(ct)
            ? found
            : null;
        if (room is null && admission.RevokedAt is null) throw new MediaAccessException("AdmissionExpired");
        try
        {
            if (room is not null)
            {
                Expire(room, clock.GetUtcNow());
                await DeleteEmptyTemporaryRoomAsync(room);
            }

            MediaAdmissionRules? rules = null;
            try
            {
                rules = await _rulesReader.ReadAsync(principal, admission.ChannelId, ct);
                if (admission.RevokedAt is null) await ApplyRulesAsync(admission, rules, ct);
            }
            catch (MediaAccessException exception) when (exception.Code is "Forbidden" or "ArchivedChannel"
                                                             or "ChannelNotFound" or "MediaJoinRestricted")
            {
                state.Revoke(admission, clock.GetUtcNow(), "AccessLost");
                if (room is not null) await RemoveAsync(room, admission.Identity, ct);
            }

            var current = admission.RevokedAt is null;
            if (!current && admission.Model.CanAutomaticallyReenter &&
                state.Recovery.LastDecision(principal, sessionId, clock.GetUtcNow()) is { } decision &&
                (decision.RevocationReason != "Moved" || decision.MovedToChannelId != admission.MovedToChannelId))
                return decision;
            return new MediaSessionStatus(admission.Id, admission.ChannelId, admission.RoomId,
                !current ? MediaSessionState.Revoked :
                admission.LastPresentAt is null ? MediaSessionState.Pending : MediaSessionState.Connected,
                current, admission.Reason,
                rules is not null && admission.Model.CanAutomaticallyReenter,
                rules is null ? 64 : Bitrate(rules), rules?.Quality, admission.ScreenQuality,
                admission.ScreenStopReason,
                state.AfkPlacements.TryGetValue(principal.UserId, out var afk) && afk.SessionId == sessionId &&
                afk.AuthSessionId == principal.SessionId
                    ? afk.ToDto()
                    : null, admission.MovedToChannelId, admission.MovedToChannelName);
        }
        finally
        {
            room?.Gate.Release();
        }
    }

    /// <summary>Finds and rechecks the caller's current admission without trusting a media admission ID from the client.</summary>
    public async Task<Guid?> GetCurrentChannelAsync(SessionPrincipal principal, CancellationToken ct = default)
    {
        var admission = state.Admissions.Values.SingleOrDefault(candidate =>
            candidate.UserId == principal.UserId && candidate.AuthSessionId == principal.SessionId &&
            candidate.RevokedAt is null);
        if (admission is null) return null;

        var status = await GetStatusAsync(principal, admission.Id, ct);
        return status.IsCurrent && admission.Present && status.State == MediaSessionState.Connected
            ? status.ChannelId
            : null;
    }

    public async Task<MediaSessionDeviceInfo?> GetCurrentSessionAsync(SessionPrincipal principal,
        CancellationToken ct = default)
    {
        using var profile = await state.AcquireProfileAsync(principal.UserId, ct);
        var current = state.Admissions.Values.SingleOrDefault(x => x.UserId == principal.UserId &&
            x.RevokedAt is null && !x.BotInstallationId.HasValue);
        if (current is null) return null;
        var channel = await database.Channels.AsNoTracking().SingleOrDefaultAsync(x => x.Id == current.ChannelId, ct);
        if (channel is null) return null;
        return new MediaSessionDeviceInfo(current.Id, current.ChannelId, channel.Name,
            current.DeviceId, current.DeviceName);
    }

    public Task<MediaSignalingAccess> AuthorizeSignalingAsync(string identity, string roomName,
        CancellationToken ct = default) => CheckSignalingAsync(identity, roomName, null, ct);

    public Task SynchronizePeerAsync(string identity, string roomName, string connectionId,
        CancellationToken ct = default) => CheckSignalingAsync(identity, roomName, connectionId, ct);

    private async Task<MediaSignalingAccess> CheckSignalingAsync(string identity, string roomName,
        string? attachedConnectionId, CancellationToken ct)
    {
        // MediaAdmission.Identity includes the immutable admission key after its profile ID.
        if (identity is not { Length: 66 } || identity[0] != 'u' || identity[33] != 's' ||
            !Guid.TryParseExact(identity.AsSpan(34), "N", out var admissionId) ||
            !state.Admissions.TryGetValue(admissionId, out var admission) ||
            admission.RoomId != roomName || admission.Identity != identity)
            throw new MediaAccessException("AdmissionExpired");
        var room = ExistingRoom(admission);
        await room.WaitAsync(ct);
        try
        {
            Expire(room, clock.GetUtcNow());
            if (!state.Ready || admission.RevokedAt is not null) throw new MediaAccessException("AdmissionExpired");
            var rules = await _rulesReader.ReadAsync(admission.Principal, admission.ChannelId, ct);
            // A change can land between reading the handshake permit and reserving the peer.
            // Bind applied rules to this connection under the same gate as moderation.
            if (attachedConnectionId is not null && admission.ParticipantSid != attachedConnectionId)
            {
                admission.AppliedSources = null;
                admission.ParticipantSid = attachedConnectionId;
            }
            await ApplyRulesAsync(admission, rules, ct, applySources: attachedConnectionId is not null);
            return new MediaSignalingAccess(Access(admission, rules), admission.SignalingLifetime.Token);
        }
        finally
        {
            room.Gate.Release();
        }
    }

    public Task<MediaSessionAccess> AuthorizeScreenShareAsync(SessionPrincipal principal, Guid sessionId,
        ScreenShareQualityDto quality, CancellationToken ct = default)
    {
        return ScreenAsync(principal, sessionId, quality, ct);
    }

    public Task<MediaSessionAccess> StopScreenShareAsync(SessionPrincipal principal, Guid sessionId,
        CancellationToken ct = default)
    {
        return ScreenAsync(principal, sessionId, null, ct);
    }

    private async Task<MediaSessionAccess> ScreenAsync(SessionPrincipal principal, Guid sessionId,
        ScreenShareQualityDto? quality, CancellationToken ct)
    {
        var admission = Owned(principal, sessionId)!;
        var room = ExistingRoom(admission);
        await room.WaitAsync(ct);
        try
        {
            Expire(room, clock.GetUtcNow());
            if (admission.RevokedAt is not null) throw new MediaAccessException("AdmissionExpired");
            var rules = await _rulesReader.ReadAsync(principal, admission.ChannelId, ct);
            if (quality is not null)
            {
                if (!MediaQualityPolicy.IsValid(quality)) throw new MediaAccessException("InvalidRequest");
                var decision = admission.Model.AuthorizeScreen(RuntimeAdmission.Quality(quality),
                    RuntimeAdmission.Quality(MediaQualityPolicy.GetPreset(rules.Quality.MaximumScreenSharePreset)
                        .Quality),
                    rules.Sources);
                if (decision != ScreenPublicationDecision.Authorized)
                    throw new MediaAccessException(decision switch
                    {
                        ScreenPublicationDecision.QualityExceeded => "MediaQualityExceeded",
                        ScreenPublicationDecision.Forbidden => "Forbidden",
                        _ => "MediaSessionConflict"
                    });
            }
            else
            {
                StopScreen(admission, "Stopped");
            }

            await ApplyRulesAsync(admission, rules, ct);
            return Access(admission, rules);
        }
        finally
        {
            room.Gate.Release();
        }
    }

    public async Task ReconcileAsync(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var timedOut = await database.MemberTimeouts.AsNoTracking().Where(x => x.ExpiresAt > now)
            .Select(x => x.UserId).ToArrayAsync(ct);
        foreach (var userId in timedOut) RemoveAfk(userId);
        if (!state.Ready)
        {
            await state.Gate.WaitAsync(ct);
            try
            {
                if (!state.Ready)
                {
                    state.OwnerPrefix ??= "rokat-" +
                                          (await database.ServerSettings.AsNoTracking().Select(x => x.InstanceId)
                                              .SingleAsync(ct)).ToString("N") + "-";
                    var inventory = await NetworkAsync(control.GetRoomInventoryAsync, ct);
                    if (!inventory.IsComplete) throw new MediaAccessException("MediaUnavailable");
                    var current = state.Rooms.Values.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
                    foreach (var obsolete in inventory.RoomNames.Where(x =>
                                 x.StartsWith(state.OwnerPrefix, StringComparison.Ordinal) && !current.Contains(x)))
                        await NetworkAsync(token => control.DeleteRoomAsync(obsolete, token), ct);
                    state.Ready = true;
                }
            }
            finally
            {
                state.Gate.Release();
            }
        }

        Exception? failure = null;
        foreach (var room in state.Rooms.Values.ToArray())
            try
            {
                await ReconcileChannelCoreAsync(room, true, ct);
            }
            catch (Exception exception) when
                (exception is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failure ??= exception;
            }

        state.Prune(clock.GetUtcNow());
        if (failure is not null) throw new MediaAccessException("MediaUnavailable", failure);
    }

    public async Task ReconcileChannelAsync(Guid channelId, CancellationToken ct = default)
    {
        if (!state.Rooms.TryGetValue(channelId, out var room)) return;
        await ReconcileChannelCoreAsync(room, false, ct);
    }

    private async Task ReconcileChannelCoreAsync(RuntimeRoom room, bool periodic, CancellationToken ct)
    {
        if (!await room.TryWaitAsync(ct)) return;
        var ownsGate = true;
        try
        {
            // The gate also protects admission insertion: a stale idle decision cannot delay a new entrant.
            if (periodic && room.SkipPeriodicReconciliation(clock)) return;
            var now = clock.GetUtcNow();
            Expire(room, now);
            room.ReservedSeats(now);
            var admissions = room.ActiveAdmissions.Values.ToArray();
            IReadOnlyDictionary<Guid, MediaAdmissionRules> rules;
            await using (await DatabaseConnectionLease.OpenAsync(database, ct))
                rules = await _rulesReader.ReadBatchAsync(room.ChannelId, admissions, ct);

            // Apply all local revocations before any SFU request can stall or fail.
            var lostAccess = false;
            foreach (var admission in admissions)
                if (rules.TryGetValue(admission.Id, out var current))
                {
                    if (!RevokeChangedBotConsent(admission, current))
                        await ApplyRulesAsync(admission, current, ct, applySources: false);
                }
                else
                {
                    state.Revoke(admission, clock.GetUtcNow(), "AccessLost");
                    lostAccess = true;
                }

            if (lostAccess) state.Changed(room.ChannelId);
            if (room is { IsTemporary: true, ActiveAdmissions.IsEmpty: true })
            {
                await DeleteEmptyTemporaryRoomAsync(room);
                return;
            }

            foreach (var admission in admissions) await ApplySourcesAsync(admission, ct);
            var observationVersion = room.ActivityVersion;
            var observed = await NetworkAsync(token => control.GetParticipantsAsync(room.Id, token), ct);
            var missing = MissingParticipants(room, observed);

            if (missing.Count > 0)
            {
                var previousParticipants = room.Participants;
                room.Gate.Release();
                ownsGate = false;
                observed = await ConfirmParticipantsAsync(room, ct);
                if (!await room.TryWaitAsync(ct)) return;
                ownsGate = true;
                // A newer admission or publication invalidates both observations.
                if (room.ActivityVersion != observationVersion || !ReferenceEquals(room.Participants, previousParticipants))
                    return;
            }
            await ObserveAsync(room, observed, observationVersion, ct, suspectedMissing: missing);
            await DeleteEmptyTemporaryRoomAsync(room);
            room.LastError = null;
            if (room.IsIdle && !await database.Channels.AsNoTracking()
                    .AnyAsync(channel => channel.Id == room.ChannelId && channel.ArchivedAt == null, ct))
                state.RetireRoom(room);
        }
        catch
        {
            room.Wake();
            room.LastError ??= "ParticipantInventoryUnavailable";
            throw;
        }
        finally
        {
            if (ownsGate) room.Gate.Release();
        }
    }

    private async Task ObserveAsync(RuntimeRoom room, IReadOnlyList<MediaParticipantSnapshot> participants,
        long observationVersion,
        CancellationToken ct, int confirmation = 0, HashSet<string>? suspectedMissing = null)
    {
        var now = clock.GetUtcNow();
        var admissions = room.ActiveAdmissions.Values.ToDictionary(x => x.Identity, StringComparer.Ordinal);
        var presentIdentities = participants.Select(participant => participant.Identity)
            .ToHashSet(StringComparer.Ordinal);
        // A single inventory cannot confirm absence. Only a second observation may do so.
        foreach (var identity in participants.Where(p => !admissions.ContainsKey(p.Identity)).Select(p => p.Identity)
                     .Distinct())
            await RemoveAsync(room, identity, ct);
        var valid = new List<MediaParticipantSnapshot>();
        foreach (var participant in participants.Where(p => admissions.ContainsKey(p.Identity)))
        {
            var admission = admissions[participant.Identity];
            if (participant.Tracks.Any(x => MediaAdmissionPolicy.IsForbiddenPublication(x.Source, admission.Sources)))
            {
                state.Revoke(admission, now, "PublishViolation");
                await RemoveAsync(room, admission.Identity, ct);
                continue;
            }

            if (participant.Tracks.Any(x => MediaAdmissionPolicy.RejectScreenPublication(x.Source,
                    x.Width, x.Height, admission.Model.ScreenQuality)))
            {
                StopScreen(admission, admission.ScreenStopReason ?? "ScreenShareQualityRejected");
                admission.AppliedSources = null;
            }

            if (participant.Tracks.GroupBy(t => t.Source).Any(g => g.Count() > 1 && admission.Sources.HasFlag(g.Key)))
            {
                if (confirmation < 5)
                {
                    // Once a participant reappears, a later omission needs a new confirmation.
                    suspectedMissing?.ExceptWith(presentIdentities);
                    await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
                    var confirmationVersion = room.ActivityVersion;
                    await ObserveAsync(room,
                        await NetworkAsync(token => control.GetParticipantsAsync(room.Id, token), ct),
                        confirmationVersion, ct, confirmation + 1, suspectedMissing);
                    return;
                }

                state.Revoke(admission, now, "DuplicatePublications");
                await RemoveAsync(room, admission.Identity, ct);
                continue;
            }

            if (admission.ParticipantSid != participant.Sid) admission.AppliedSources = null;
            admission.ParticipantSid = participant.Sid;
            var hadScreen = admission.Tracks.Any(track => track.Source == MediaPublishSources.Screen);
            if (admission.LastPresentAt is null) state.Recovery.Confirm(admission);
            admission.ConfirmPresence(now, participant.Tracks);
            if (hadScreen && admission.Tracks.All(track => track.Source != MediaPublishSources.Screen))
                ClearScreenViewers(admission);
            await ApplySourcesAsync(admission, ct);
            valid.Add(participant);
        }

        foreach (var admission in admissions.Values.Where(admission => !presentIdentities.Contains(admission.Identity)))
        {
            if (admission.Present && suspectedMissing?.Contains(admission.Identity) != true)
            {
                var lastObserved = room.Participants.FirstOrDefault(participant =>
                    participant.Identity == admission.Identity);
                if (lastObserved is not null) valid.Add(lastObserved);
                continue;
            }

            var hadScreen = admission.Tracks.Any(track => track.Source == MediaPublishSources.Screen);
            admission.ObserveAbsence(now);
            if (hadScreen) ClearScreenViewers(admission);
        }

        room.Participants = valid;
        state.Changed(room.ChannelId);
        Expire(room, now);
        room.CompleteObservation(observationVersion, clock.GetTimestamp(), participants.Count == 0 && valid.Count == 0);
    }

    private void Expire(RuntimeRoom room, DateTimeOffset now)
    {
        foreach (var admission in room.ActiveAdmissions.Values)
            if (admission.Model.ExpirationReason(now, room.IsTemporary, Grace) is { } reason)
                state.Revoke(admission, now, reason);
    }

    private async Task ApplyRulesAsync(RuntimeAdmission admission, MediaAdmissionRules rules, CancellationToken ct,
        bool applySources = true)
    {
        if (admission.RevokedAt is not null) return;
        if (RevokeChangedBotConsent(admission, rules)) throw new MediaAccessException("AdmissionExpired");
        admission.ReceiveSources = rules.ReceiveSources;
        var hadScreenPermission = admission.Sources.HasFlag(MediaPublishSources.Screen);
        admission.Model.ApplyPublicationRules(rules.Sources,
            RuntimeAdmission.Quality(MediaQualityPolicy.GetPreset(rules.Quality.MaximumScreenSharePreset).Quality));
        if (hadScreenPermission && !admission.Sources.HasFlag(MediaPublishSources.Screen))
            ClearScreenViewers(admission);
        if (applySources) await ApplySourcesAsync(admission, ct);
    }

    private async Task ApplySourcesAsync(RuntimeAdmission admission, CancellationToken ct)
    {
        if (admission.RevokedAt is not null || admission.AppliedSources == admission.Sources) return;
        try
        {
            await NetworkAsync(
                token => admission.BotInstallationId.HasValue
                    ? control.UpdateBotParticipantAsync(admission.RoomId, admission.Identity, admission.Sources,
                        admission.ReceiveSources != MediaPublishSources.None, token)
                    : control.UpdateParticipantAsync(admission.RoomId, admission.Identity, admission.Sources, token),
                ct);
        }
        catch (MediaAccessException)
        {
            ExistingRoom(admission).LastError = "ParticipantUpdateUnavailable";
            throw;
        }

        admission.AppliedSources = admission.Sources;
    }

    private bool IsRoomFull(int? channelCapacity, int participants) =>
        MediaAdmissionPolicy.IsFull(channelCapacity, participants) ||
        MediaAdmissionPolicy.IsFull(control.MaximumParticipantsPerRoom, participants);

    private async Task RemoveAsync(RuntimeRoom room, string identity, CancellationToken ct,
        bool preserveEmptyTemporaryRoom = false)
    {
        try
        {
            await NetworkAsync(token => control.RemoveParticipantAsync(room.Id, identity, token), ct);
            foreach (var retired in state.Admissions.Values.Where(x => x.RoomId == room.Id && x.Identity == identity &&
                                                                       x.RevokedAt.HasValue))
                retired.RevocationConfirmed = true;
        }
        catch
        {
            room.LastError = "ParticipantRemovalPending";
            throw;
        }
        finally
        {
            if (!preserveEmptyTemporaryRoom) await DeleteEmptyTemporaryRoomAsync(room);
        }
    }

    private void StopScreen(RuntimeAdmission admission, string? reason)
    {
        admission.Model.StopScreen(reason);
        ClearScreenViewers(admission);
    }

    private void ClearScreenViewers(RuntimeAdmission publisher)
    {
        if (!state.Rooms.TryGetValue(publisher.ChannelId, out var room) || room.Id != publisher.RoomId) return;
        foreach (var viewer in room.ActiveAdmissions.Values.Where(viewer => viewer.RevokedAt is null &&
                                                                            viewer.WatchingScreenIdentity ==
                                                                            publisher.Identity))
            viewer.Model.WatchScreen(null);
    }

    private RuntimeAdmission? Owned(SessionPrincipal principal, Guid sessionId, bool allowMissing = false)
    {
        if (!state.Admissions.TryGetValue(sessionId, out var admission))
        {
            return allowMissing ? null : throw new MediaAccessException("AdmissionExpired");
        }

        if (admission.UserId != principal.UserId || admission.AuthSessionId != principal.SessionId)
            throw new MediaAccessException("Forbidden");
        return admission;
    }

    private RuntimeRoom ExistingRoom(RuntimeAdmission admission)
    {
        return state.Rooms.TryGetValue(admission.ChannelId, out var room) && room.Id == admission.RoomId
            ? room
            : throw new MediaAccessException("AdmissionExpired");
    }

    private static int Bitrate(MediaAdmissionRules rules)
    {
        return MediaQualityPolicy.EffectiveMicrophoneBitrate(rules.Channel.MicrophoneBitrateKbps,
            rules.Quality.MaximumMicrophoneBitrateKbps);
    }

    private static MediaSessionAccess Access(RuntimeAdmission admission, MediaAdmissionRules rules)
    {
        return new MediaSessionAccess(admission.Id,
            admission.UserId, admission.AuthSessionId,
            admission.ChannelId, admission.RoomId, admission.Identity, admission.RoomId, rules.PasswordVersion,
            admission.Sources, rules.Sources,
            Bitrate(rules), rules.Quality, admission.ScreenQuality, admission.ScreenStopReason,
            rules.ReceiveSources != MediaPublishSources.None, rules.BotInstallationId, rules.ReceiveSources);
    }

    private static async Task<T> NetworkAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            return await action(deadline.Token);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new MediaAccessException("MediaUnavailable", exception);
        }
    }

    private static Task<bool> NetworkAsync(Func<CancellationToken, Task> action, CancellationToken ct)
    {
        return NetworkAsync(
            async token =>
            {
                await action(token);
                return true;
            }, ct);
    }

    public async Task CloseAllAsync(CancellationToken ct = default)
    {
        foreach (var room in state.Rooms.Values.ToArray())
        {
            if (!await room.TryWaitAsync(ct)) continue;
            try
            {
                foreach (var admission in room.ActiveAdmissions.Values)
                    state.Revoke(admission, clock.GetUtcNow(), "MediaDisabled");
                try
                {
                    await NetworkAsync(token => control.DeleteRoomAsync(room.Id, token), ct);
                }
                finally
                {
                    await DeleteEmptyTemporaryRoomAsync(room);
                }
            }
            finally
            {
                room.Gate.Release();
            }
        }
    }

    public Task RevokeForBanAsync(IReadOnlyCollection<Guid> authSessionIds, CancellationToken ct = default)
    {
        return RevokeSessionsAsync(authSessionIds, "Banned", ct);
    }

    public Task RevokeForKickAsync(IReadOnlyCollection<Guid> authSessionIds, CancellationToken ct = default)
    {
        return RevokeSessionsAsync(authSessionIds, "Kicked", ct);
    }

    private async Task RevokeSessionsAsync(IReadOnlyCollection<Guid> authSessionIds, string reason,
        CancellationToken ct)
    {
        if (authSessionIds.Count == 0) return;
        var sessions = authSessionIds.ToHashSet();
        var failures = new Dictionary<Guid, Exception>();
        foreach (var group in state.Admissions.Values
                     .Where(x => !x.RevocationConfirmed && sessions.Contains(x.AuthSessionId))
                     .GroupBy(x => (x.ChannelId, x.RoomId)).ToArray())
        {
            if (!state.Rooms.TryGetValue(group.Key.ChannelId, out var room) || room.Id != group.Key.RoomId ||
                !await room.TryWaitAsync(ct))
            {
                foreach (var admission in group)
                    await ConfirmRevocationWithoutRoomAsync(admission, reason, failures, ct).ConfigureAwait(false);
                continue;
            }
            try
            {
                // A previous attempt can have retired the admission without confirming its removal from the SFU.
                var pending = group.Where(admission => !admission.RevocationConfirmed).ToArray();
                if (pending.Length == 0) continue;
                foreach (var admission in pending) state.Revoke(admission, clock.GetUtcNow(), reason);
                foreach (var admission in pending)
                {
                    try
                    {
                        await RemoveAsync(room, admission.Identity, ct, preserveEmptyTemporaryRoom: true)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        failures[admission.Id] = exception;
                    }
                }
                try
                {
                    await DeleteEmptyTemporaryRoomAsync(room).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    foreach (var admission in pending.Where(admission => !admission.RevocationConfirmed))
                        failures[admission.Id] = exception;
                }
                state.Changed(room.ChannelId);
            }
            finally
            {
                room.Gate.Release();
            }
        }

        var unresolved = state.Admissions.Values.Where(admission => sessions.Contains(admission.AuthSessionId) &&
            admission is { RevokedAt: not null, RevocationConfirmed: false }).ToArray();
        if (unresolved.Length > 0)
        {
            var unresolvedFailures = unresolved.Select(admission => failures.GetValueOrDefault(admission.Id) ??
                new IOException("The revoked media session is waiting for its room to become available.")).ToArray();
            if (unresolvedFailures.Length == 1) throw unresolvedFailures[0];
            throw new AggregateException("One or more media admissions are still awaiting SFU removal.",
                unresolvedFailures);
        }
    }

    private async Task ConfirmRevocationWithoutRoomAsync(RuntimeAdmission admission, string reason,
        Dictionary<Guid, Exception> failures, CancellationToken token)
    {
        state.Revoke(admission, clock.GetUtcNow(), reason);
        try
        {
            await NetworkAsync(ct => control.RemoveParticipantAsync(admission.RoomId, admission.Identity, ct), token)
                .ConfigureAwait(false);
            admission.RevocationConfirmed = true;
            state.Changed(admission.ChannelId);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            failures[admission.Id] = exception;
        }
    }
}
