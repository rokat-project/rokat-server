using Microsoft.EntityFrameworkCore;
using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Contracts;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Channels;

namespace Rokat.Infrastructure.Media;

/// <summary>Retires an exact source admission and supplies its owner with a permission-checked destination for reconnection.</summary>
public sealed partial class RuntimeMediaSessionStore
{
    public async Task MoveAsync(SessionPrincipal? actor, AdministrationPrincipal? owner, Guid userId,
        MoveMemberVoiceRequest request, CancellationToken cancellationToken = default)
    {
        if (userId == Guid.Empty || request.RequestId == Guid.Empty || request.AdmissionId == Guid.Empty ||
            request.SourceChannelId == Guid.Empty || request.DestinationChannelId == Guid.Empty ||
            request.SourceChannelId == request.DestinationChannelId)
            throw new ArgumentException("A current source admission and a different destination are required.");

        // AFK identity survives archiving. Take the settings gate before the profile and room
        // gates, matching activity reports and AFK settings changes.
        var afk = await database.Channels.AsNoTracking().AnyAsync(channel => channel.IsAfk &&
            (channel.Id == request.SourceChannelId || channel.Id == request.DestinationChannelId), cancellationToken);
        if (afk) await state.AfkGate.WaitAsync(cancellationToken);
        try
        {
            await MoveCoreAsync(actor, owner, userId, request, cancellationToken);
        }
        finally
        {
            if (afk) state.AfkGate.Release();
        }
    }

    private async Task MoveCoreAsync(SessionPrincipal? actor, AdministrationPrincipal? owner, Guid userId,
        MoveMemberVoiceRequest request, CancellationToken cancellationToken)
    {
        using var profile = await state.AcquireProfileAsync(userId, cancellationToken);
        var roomIds = new[] { request.SourceChannelId, request.DestinationChannelId }.Order().ToArray();
        var rooms = new RuntimeRoom[roomIds.Length];
        var entries = new IDisposable?[roomIds.Length];
        var acquired = 0;
        (Guid SessionId, string DestinationName)? moved = null;
        try
        {
            for (var index = 0; index < roomIds.Length; index++)
                entries[index] = state.TrackEntry(roomIds[index], out rooms[index]);
            foreach (var room in rooms)
            {
                await room.WaitAsync(cancellationToken);
                acquired++;
            }

            var authorization = new SqliteChannelAuthorizationStore(database);
            var now = clock.GetUtcNow();
            if (owner is null && (actor is null || actor.UserId == userId))
                throw new MediaAccessException("Forbidden");
            var actorAuthorization = new MediaActorAuthorization(database, clock);
            foreach (var channelId in roomIds)
            {
                var permissions =
                    await actorAuthorization.GetPermissionsAsync(actor, owner, channelId, cancellationToken,
                        "members.move");
                if ((permissions & ChannelPermission.MoveMembers) == 0) throw new MediaAccessException("Forbidden");
            }

            var auditActor = owner?.UserId ?? actor?.UserId ?? throw new SessionRevokedException();
            await new AdministrationProtection(database).RequireAsync(auditActor, userId, ct: cancellationToken);

            state.Admissions.TryGetValue(request.AdmissionId, out var admission);
            state.AfkPlacements.TryGetValue(userId, out var afk);
            if (afk is not null && afk.SessionId == request.AdmissionId && afk.MoveRequestId == request.RequestId &&
                afk.ChannelId == request.DestinationChannelId) return;
            var fromAfk = afk is not null && afk.SessionId == request.AdmissionId &&
                          afk.ChannelId == request.SourceChannelId;
            switch (fromAfk)
            {
                case true when afk!.MovedToChannelId is not null:
                    if (afk.MoveRequestId == request.RequestId &&
                        afk.MovedToChannelId == request.DestinationChannelId) return;
                    throw new MediaAccessException("Conflict");
                case false:
                    if (admission is null || admission.UserId != userId || admission.ChannelId != request.SourceChannelId)
                        throw new MediaAccessException("Conflict");
                    if (admission.RevokedAt is not null)
                    {
                        if (admission.Reason == "Moved" && admission.MoveRequestId == request.RequestId &&
                            admission.MovedToChannelId == request.DestinationChannelId) return;
                        throw new MediaAccessException("Conflict");
                    }
                    break;
            }

            var targetSession = fromAfk ? afk!.AuthSessionId : admission!.AuthSessionId;
            var principal = admission?.BotInstallationId.HasValue == true
                ? admission.Principal
                : new SessionPrincipal(userId, targetSession, 0);
            if (!principal.IsBot) await RequireAfkSessionAsync(principal, cancellationToken);
            var targetChannel = await database.Channels.AsNoTracking()
                                    .SingleOrDefaultAsync(channel => channel.Id == request.DestinationChannelId,
                                        cancellationToken)
                                ?? throw new MediaAccessException("ChannelNotFound");
            AfkSettingsDto? afkSettings = null;
            if (targetChannel.IsAfk)
            {
                if (principal.IsBot) throw new MediaAccessException("Forbidden");
                afkSettings = await ReadSettingsAsync(cancellationToken);
                if (afkSettings.ChannelId != targetChannel.Id || targetChannel.IsArchived ||
                    !(await authorization.GetEffectiveAsync(userId, targetChannel.Id, cancellationToken)).Has(
                        ChannelPermission.ViewChannel | ChannelPermission.Connect))
                    throw new MediaAccessException("Forbidden");
            }
            else
            {
                if (!state.Ready) throw new MediaAccessException("MediaUnavailable");
                _ = await _rulesReader.ReadAsync(principal, targetChannel.Id, cancellationToken);
            }

            var destination = rooms.Single(room => room.ChannelId == request.DestinationChannelId);
            Expire(destination, now);
            var occupied = destination.ActiveAdmissions.Count + destination.ReservedSeats(now, userId, targetSession);
            if (IsRoomFull(targetChannel.MaxParticipants, occupied))
                throw new MediaAccessException("VoiceChannelFull");

            // Refuse a full destination before writing the audit entry or touching the source.
            var reservation = Guid.Empty;
            if (afkSettings is null)
            {
                var source = rooms.Single(room => room.ChannelId == request.SourceChannelId);
                var releasedRoom = !fromAfk && source.ActiveAdmissions.Count == 1 ? source.Id : null;
                reservation = await ReserveAdmissionAsync(destination.Id, releasedRoom,
                    fromAfk ? null : admission!.Id, targetChannel.MaxParticipants, occupied, cancellationToken);
            }
            try
            {
                database.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), auditActor,
                    owner is null ? "User.VoiceMoved" : "Admin.VoiceMoved", userId, now,
                    targetChannel.Name));
                await database.SaveChangesAsync(cancellationToken);
                if (reservation != Guid.Empty)
                {
                    // Transfer the slot to the reconnect ticket before releasing the short reservation.
                    await Runtime.AdmissionGate.WaitAsync(CancellationToken.None);
                    try
                    {
                        destination.ReserveMove(userId, targetSession, clock.GetUtcNow() + Grace);
                        if (!fromAfk)
                        {
                            admission!.Model.RecordMove(request.RequestId, targetChannel.Id, targetChannel.Name);
                            state.Revoke(admission, now, "Moved");
                        }
                        Runtime.ReleaseReservation(reservation);
                        reservation = Guid.Empty;
                    }
                    finally { Runtime.AdmissionGate.Release(); }
                }
            }
            finally
            {
                if (reservation != Guid.Empty) await ReleaseReservationAsync(reservation, CancellationToken.None);
            }
            if (fromAfk)
            {
                state.AfkPlacements[userId] = afk! with
                {
                    MoveRequestId = request.RequestId,
                    MovedToChannelId = targetChannel.Id,
                    MovedToChannelName = targetChannel.Name
                };
                state.Changed(request.SourceChannelId);
                moved = (targetSession, targetChannel.Name);
                return;
            }

            if (afkSettings is not null)
            {
                state.Revoke(admission!, now, "Afk");
                state.AfkPlacements[userId] = new RuntimeAfkPlacement(userId, targetSession, targetChannel.Id,
                    afkSettings.Name,
                    admission!.Id, now, request.RequestId);
                state.Changed(admission.ChannelId);
                state.Changed(targetChannel.Id);
                moved = (targetSession, targetChannel.Name);
                using var afkCompletion = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await RemoveAsync(ExistingRoom(admission), admission.Identity, afkCompletion.Token);
                return;
            }

            state.Changed(admission!.ChannelId);
            moved = (targetSession, targetChannel.Name);
            using var completion = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await RemoveAsync(ExistingRoom(admission), admission.Identity, completion.Token);
        }
        finally
        {
            for (var index = acquired - 1; index >= 0; index--) rooms[index].Gate.Release();
            foreach (var entry in entries) entry?.Dispose();
            if (moved is { } move)
                await NotifyMovedAsync(move.SessionId, request.RequestId, move.DestinationName);
        }
    }

    private Task NotifyMovedAsync(Guid sessionId, Guid requestId, string destinationName)
    {
        return realtime?.NotifyModerationSessionsAsync([sessionId],
            new MemberModerationNotice(requestId, [MemberModerationNoticeKind.VoiceMoved], destinationName),
            CancellationToken.None) ?? Task.CompletedTask;
    }
}
