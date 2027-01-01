using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Contracts;
using Rokat.Domain.Channels;
using Rokat.Domain.Media;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;
using MediaQualityPolicy = Rokat.Contracts.Media.MediaQualityPolicy;
using VoiceModerationAction = Rokat.Application.Media.VoiceModerationAction;
using VoiceReentryMode = Rokat.Application.Media.VoiceReentryMode;

namespace Rokat.Infrastructure.Media;

/// <summary>Enforces current voice permissions and persists restrictions and audit while reading current process-local presence.</summary>
public sealed class SqliteVoiceModerationStore(
    RokatDbContext database,
    MediaRuntimeState runtime,
    IMediaSessionStore media,
    TimeProvider? timeProvider = null,
    IRealtimeConnectionRegistry? realtime = null) : IVoiceModerationStore, IMemberModerationPresenceReader
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    public async Task<VoiceChannelSnapshot> GetStateAsync(SessionPrincipal? user, AdministrationPrincipal? owner,
        Guid channelId, CancellationToken ct = default)
    {
        var (channel, permissions) = await RequireAsync(user, owner, channelId, ct);
        var now = _clock.GetUtcNow();
        var snapshot = (await ReadPresenceAsync([channel],
            new Dictionary<Guid, ChannelPermission> { [channelId] = permissions }, now, ct)).Single();
        var machineMetadata = user?.IsBot == true;
        var restrictions = await database.MediaRestrictions.AsNoTracking().Where(x => x.ChannelId == channelId &&
            x.RevokedAt == null &&
            (x.ExpiresAt == null || x.ExpiresAt > now) &&
            (machineMetadata ||
             (permissions & (ChannelPermission.ModerateVoice | ChannelPermission.MuteMembers)) != 0 ||
             x.UserId == (user != null ? user.UserId : owner!.UserId))).ToListAsync(ct);
        if (restrictions.Count == 0) return snapshot;
        var restrictedUserIds = restrictions.Select(x => x.UserId).Distinct().ToArray();
        var profiles = await database.Users.AsNoTracking().Where(x => Enumerable.Contains(restrictedUserIds, x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.DisplayName, ct);
        return snapshot with
        {
            Restrictions = (VoiceRestrictionSnapshot[])[.. restrictions.Select(x => Snapshot(x, profiles.GetValueOrDefault(x.UserId)))]
        };
    }

    public async Task<IReadOnlyList<VoiceChannelSnapshot>> GetPresenceAsync(SessionPrincipal user,
        CancellationToken ct = default)
    {
        var now = _clock.GetUtcNow();
        await RequireCurrentSessionAsync(user, now, ct);
        var channels = await VoiceChannelsAsync(ct);
        var authorization = await new SqliteChannelAuthorizationStore(database)
            .GetEffectiveBatchAsync([user.UserId], (Guid[])[.. channels.Select(x => x.Id)], ct);
        return await ReadAuthorizedPresenceAsync(user, channels, authorization, now, ct);
    }

    public async Task<VoiceModerationPresenceContext> ReadAsync(SessionPrincipal user, Guid targetUserId,
        CancellationToken ct = default)
    {
        var now = _clock.GetUtcNow();
        await RequireCurrentSessionAsync(user, now, ct);
        var channels = await database.Channels.AsNoTracking().Where(channel =>
                channel.Type == ChannelType.Voice && channel.ArchivedAt == null)
            .OrderBy(channel => channel.Position).ThenBy(channel => channel.Id).ToListAsync(ct);
        var authorization = await new SqliteChannelAuthorizationStore(database)
            .GetEffectiveBatchAsync([user.UserId, targetUserId], (Guid[])[.. channels.Select(x => x.Id)], ct);
        var presence = await ReadAuthorizedPresenceAsync(user, channels, authorization, now, ct);
        return new VoiceModerationPresenceContext(channels, authorization, presence);
    }

    private async Task<IReadOnlyList<VoiceChannelSnapshot>> ReadAuthorizedPresenceAsync(SessionPrincipal user,
        IReadOnlyList<Channel> channels, ChannelPermissionBatch authorization, DateTimeOffset now,
        CancellationToken ct)
    {
        var visible = new List<Channel>();
        var permissions = new Dictionary<Guid, ChannelPermission>();
        foreach (var channel in channels)
        {
            var effective = authorization.GetEffective(user.UserId, channel.Id);
            if (!effective.Has(ChannelPermission.ViewChannel)) continue;
            visible.Add(channel);
            permissions[channel.Id] = effective.Permissions;
        }

        var result = await ReadPresenceAsync(visible, permissions, now, ct);
        return result;
    }

    private async Task RequireCurrentSessionAsync(SessionPrincipal user, DateTimeOffset now, CancellationToken ct)
    {
        var auth = await database.AuthSessions.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == user.SessionId && x.UserId == user.UserId, ct);
        if (auth is null || !auth.IsUsable(now)) throw new SessionRevokedException();
    }

    public async Task<IReadOnlyList<VoicePresenceRevision>> GetPresenceRevisionsAsync(SessionPrincipal user,
        CancellationToken ct = default)
    {
        var now = _clock.GetUtcNow();
        var authSession = await database.AuthSessions.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == user.SessionId && x.UserId == user.UserId, ct);
        if (authSession is null || !authSession.IsUsable(now)) throw new SessionRevokedException();
        var channels = await VoiceChannelsAsync(ct);
        var authorization = await new SqliteChannelAuthorizationStore(database)
            .GetEffectiveBatchAsync([user.UserId], (Guid[])[.. channels.Select(x => x.Id)], ct);
        await runtime.Gate.WaitAsync(ct);
        try
        {
            return (VoicePresenceRevision[])[.. channels.Where(channel => authorization.GetEffective(user.UserId, channel.Id)
                    .Has(ChannelPermission.ViewChannel))
                .Select(channel => new VoicePresenceRevision(channel.Id, runtime.PresenceEpoch,
                    runtime.PublicRevision(channel.Id)))
                .Where(channel => channel.Revision > 0)];
        }
        finally
        {
            runtime.Gate.Release();
        }
    }

    public async Task<IReadOnlyList<VoicePresenceObservation>> GetPresenceObservationsForPublisherAsync(
        IReadOnlyCollection<Guid>? channelIds, CancellationToken ct = default)
    {
        if (channelIds is { Count: 0 }) return [];
        await using var connection = await DatabaseConnectionLease.OpenAsync(database, ct);
        var channels = new List<Channel>();
        if (channelIds is null)
        {
            var observedThrough = runtime.LatestPublicPresenceRevision;
            channels = await VoiceChannelsAsync(ct);
            await runtime.Gate.WaitAsync(ct);
            try
            {
                runtime.ForgetMissingPublicPresence(channels.Select(channel => channel.Id).ToHashSet(), observedThrough);
            }
            finally
            {
                runtime.Gate.Release();
            }
        }
        else
            foreach (var batch in channelIds.Where(x => x != Guid.Empty).Distinct().Chunk(128))
                channels.AddRange(await database.Channels.AsNoTracking()
                    .Where(x => x.Type == ChannelType.Voice && Enumerable.Contains(batch, x.Id)).ToListAsync(ct));
        var result = new List<VoicePresenceObservation>(channels.Count);
        var now = _clock.GetUtcNow();
        foreach (var batch in channels.Chunk(128))
            result.AddRange(
                await ReadPresenceObservationsAsync(batch, new Dictionary<Guid, ChannelPermission>(), now, ct));
        return result;
    }

    private Task<List<Channel>> VoiceChannelsAsync(CancellationToken ct)
    {
        return database.Channels.AsNoTracking()
            .Where(x => x.Type == ChannelType.Voice).OrderBy(x => x.Position).ThenBy(x => x.Id).ToListAsync(ct);
    }

    private async Task<IReadOnlyList<VoiceChannelSnapshot>> ReadPresenceAsync(IReadOnlyList<Channel> channels,
        IReadOnlyDictionary<Guid, ChannelPermission> permissions, DateTimeOffset now, CancellationToken ct)
    {
        return (VoiceChannelSnapshot[])[.. (await ReadPresenceObservationsAsync(channels, permissions, now, ct)).Select(x => x.Snapshot)];
    }

    private async Task<IReadOnlyList<VoicePresenceObservation>> ReadPresenceObservationsAsync(
        IReadOnlyList<Channel> channels,
        IReadOnlyDictionary<Guid, ChannelPermission> permissions, DateTimeOffset now, CancellationToken ct)
    {
        await runtime.Gate.WaitAsync(ct);
        try
        {
            await using var connection = await DatabaseConnectionLease.OpenAsync(database, ct);
            var channelIds = channels.Select(x => x.Id).ToHashSet();
            var afkPlacements = runtime.AfkPlacements.Values
                .Where(x => x.MovedToChannelId is null && channelIds.Contains(x.ChannelId)).ToArray();
            var authIds = runtime.Admissions.Values.Where(x => x.RevokedAt is null && channelIds.Contains(x.ChannelId))
                .Select(x => x.AuthSessionId).Concat(afkPlacements.Select(x => x.AuthSessionId)).Distinct().ToArray();
            var profiles = new Dictionary<Guid, Rokat.Domain.Security.User>();
            var auth = new Dictionary<Guid, Rokat.Domain.Security.AuthSession>();
            foreach (var batch in authIds.Chunk(128))
            {
                var participants = await (from session in database.AuthSessions.AsNoTracking()
                                          where Enumerable.Contains(batch, session.Id)
                                          join profile in database.Users.AsNoTracking() on session.UserId equals profile.Id
                                          select new { Session = session, Profile = profile }).ToListAsync(ct);
                foreach (var participant in participants)
                {
                    profiles[participant.Profile.Id] = participant.Profile;
                    auth[participant.Session.Id] = participant.Session;
                }
            }

            var maximum = await database.ServerSettings.AsNoTracking().Select(x => x.MaximumMicrophoneBitrateKbps)
                .SingleAsync(ct);
            var machines = runtime.Admissions.Values.Where(x => x.BotInstallationId.HasValue &&
                                                                channelIds.Contains(x.ChannelId) &&
                                                                (!x.RevokedAt.HasValue || !x.RevocationConfirmed))
                .ToArray();
            foreach (var batch in machines.Select(x => x.UserId).Distinct().Chunk(128))
                foreach (var profile in await database.Users.AsNoTracking().Where(x => Enumerable.Contains(batch, x.Id))
                             .ToListAsync(ct))
                    profiles[profile.Id] = profile;
            var botRules = new Dictionary<Guid, MediaAdmissionRules>();
            foreach (var channel in channels)
                foreach (var pair in await new MediaAdmissionRulesReader(database, _clock).ReadBatchAsync(channel.Id,
                             (RuntimeAdmission[])[.. machines.Where(x => x.ChannelId == channel.Id && !x.RevokedAt.HasValue)], ct))
                    botRules[pair.Key] = pair.Value;
            return (VoicePresenceObservation[])[.. channels.Select(channel =>
            {
                if (channel.IsAfk)
                {
                    var silent = afkPlacements.Where(x => !channel.IsArchived && x.ChannelId == channel.Id &&
                                                          x.LastSeenAt + PresenceConstants
                                                              .OnlineTimeToLive > now &&
                                                          auth.TryGetValue(x.AuthSessionId, out var session) &&
                                                          session.IsUsable(now) && profiles.ContainsKey(x.UserId))
                        .Select(x => new VoiceParticipantSnapshot(x.UserId, profiles[x.UserId].DisplayName, x.SessionId,
                            $"afk-{x.SessionId:N}", profiles[x.UserId].AvatarVersion, "unpublished", []))
                        .OrderBy(x => x.UserId).ToArray();
                    var expiry = afkPlacements
                        .Where(x => x.ChannelId == channel.Id && auth.ContainsKey(x.AuthSessionId))
                        .Select(x => (DateTimeOffset?)new[]
                        {
                            auth[x.AuthSessionId].AccessExpiresAt,
                            x.LastSeenAt + PresenceConstants.OnlineTimeToLive
                        }.Min()).Where(x => x > now).Min();
                    var afkSnapshot = new VoiceChannelSnapshot(channel.Id, null, "Active",
                        permissions.GetValueOrDefault(channel.Id),
                        silent, [], silent.Length);
                    return new VoicePresenceObservation(runtime.VersionSnapshot(afkSnapshot), expiry);
                }

                runtime.Rooms.TryGetValue(channel.Id, out var room);
                var present = runtime.Admissions.Values.Where(x => !channel.IsArchived && room is not null &&
                                                                   x.RoomId == room.Id &&
                                                                   profiles.ContainsKey(x.UserId) &&
                                                                   (x.BotInstallationId.HasValue
                                                                       ? x.RevokedAt.HasValue
                                                                           ? !x.RevocationConfirmed
                                                                           : botRules.ContainsKey(x.Id)
                                                                       : x.RevokedAt is null && x.Present &&
                                                                         x.LastPresentAt > now.AddSeconds(-30) &&
                                                                         auth.TryGetValue(x.AuthSessionId,
                                                                             out var session) && session.IsUsable(now)))
                    .ToArray();
                var screenPublishers = present.Where(publisher =>
                        publisher.Sources.HasFlag(MediaPublishSources.Screen) &&
                        publisher.Tracks.Any(track => track.Source == MediaPublishSources.Screen))
                    .Select(publisher => publisher.Identity).ToHashSet(StringComparer.Ordinal);
                var participants = present.Select(x =>
                {
                    var tracks = x.Tracks.Where(t => x.Sources.HasFlag(t.Source)).ToArray();
                    var mic = tracks.Where(t => t.Source == MediaPublishSources.Microphone).ToArray();
                    var names = MediaSourceNames.ToNames(tracks.Aggregate(MediaPublishSources.None,
                        (sources, track) => sources | track.Source));
                    var profile = profiles[x.UserId];
                    return new VoiceParticipantSnapshot(x.UserId, profile.DisplayName, x.Id, x.Identity,
                        profile.AvatarVersion,
                        mic.Length == 0 ? "unpublished" :
                        mic.Any(t => t.Muted == false) ? "active" :
                        mic.All(t => t.Muted == true) ? "muted" : "unknown", names,
                        x.IsDeafened,
                        x.WatchingScreenIdentity is { } watched && screenPublishers.Contains(watched)
                            ? watched
                            : null, x.BotInstallationId.HasValue,
                        x.BotInstallationId.HasValue ? MediaSourceNames.ToNames(x.ReceiveSources) : [],
                        x.RevokedAt.HasValue ? "RevocationPending" : "Active", x.BotInstallationId);
                }).OrderBy(x => x.UserId).ThenBy(x => x.SessionId).ToArray();
                var refreshAt = present.Select(x =>
                        x.BotInstallationId.HasValue
                            ? now.AddSeconds(1)
                            : (DateTimeOffset?)new[]
                                { x.LastPresentAt!.Value.AddSeconds(30), auth[x.AuthSessionId].AccessExpiresAt }.Min())
                    .Min();
                var snapshot = new VoiceChannelSnapshot(channel.Id, room?.Id,
                    runtime.Ready ? "Active" : "Unavailable",
                    permissions.GetValueOrDefault(channel.Id), participants, [], participants.Length,
                    channel.MaxParticipants,
                    channel.MicrophoneBitrateKbps,
                    MediaQualityPolicy.EffectiveMicrophoneBitrate(channel.MicrophoneBitrateKbps, maximum), maximum);
                return new VoicePresenceObservation(runtime.VersionSnapshot(snapshot), refreshAt);
            })];
        }
        finally
        {
            runtime.Gate.Release();
        }
    }

    public async Task<VoiceRestrictionSnapshot?> ModerateAsync(SessionPrincipal? user, AdministrationPrincipal? owner,
        VoiceModerationCommand command, CancellationToken ct = default)
    {
        if (command.RequestId == Guid.Empty || command.UserId == Guid.Empty || !Enum.IsDefined(command.Action) ||
            !Enum.IsDefined(command.ReentryMode))
            throw new ArgumentException("Invalid voice moderation command.");

        var (restriction, now, _, actions) = await PersistModerationAsync(user, owner, command, false,
            null, ct);
        // Accepted effects belong to the service and outlive the incoming HTTP request.
        using var completion = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var disconnected = false;
        Guid? disconnectedSessionId = null;
        if (IsKickOnly(command))
        {
            var actorId = owner?.UserId ?? user!.UserId;
            var room = runtime.Room(command.ChannelId);
            await room.WaitAsync(completion.Token);
            try
            {
                if (runtime.Admissions.TryGetValue(command.TargetAdmissionId!.Value, out var target) &&
                    target.UserId == command.UserId && target.ChannelId == command.ChannelId &&
                    target.RevokedAt is null)
                {
                    var channelName = await database.Channels.Where(channel => channel.Id == command.ChannelId)
                        .Select(channel => channel.Name).FirstOrDefaultAsync(completion.Token);
                    AuditModeration(actorId, owner is not null, command, now, channelName);
                    await database.SaveChangesAsync(completion.Token);
                    runtime.Revoke(target, now, "Excluded");
                    runtime.Changed(target.ChannelId);
                    disconnected = true;
                    disconnectedSessionId = target.AuthSessionId;
                }
            }
            finally
            {
                room.Gate.Release();
            }
        }

        if (disconnected) actions = [.. actions, MemberModerationNoticeKind.VoiceDisconnected];
        var visibleChannelName = actions.Count > 0
            ? await GetVisibleChannelNameAsync(command.UserId, command.ChannelId, completion.Token)
            : null;
        var reconciliation = media.ReconcileChannelAsync(command.ChannelId, completion.Token);
        var notification = Task.CompletedTask;
        if (actions.Count > 0)
        {
            var notice = new MemberModerationNotice(command.RequestId, actions, visibleChannelName);
            if (disconnectedSessionId is { } sessionId)
                notification = realtime?.NotifyModerationSessionsAsync([sessionId], notice, CancellationToken.None) ??
                               Task.CompletedTask;
            else
                notification = realtime?.NotifyModerationAsync(command.UserId, notice, CancellationToken.None) ??
                               Task.CompletedTask;
        }
        await Task.WhenAll(reconciliation, notification);
        var displayName = await database.Users.Where(x => x.Id == command.UserId).Select(x => x.DisplayName)
            .SingleAsync(completion.Token);
        return restriction is null ? null : Snapshot(restriction, displayName);
    }

    public async Task SetMemberMicrophoneAsync(SessionPrincipal? user, AdministrationPrincipal? owner, Guid userId,
        MemberMicrophoneRequest request, CancellationToken ct = default)
    {
        if (userId == Guid.Empty || request.RequestId == Guid.Empty || request.AdmissionId == Guid.Empty ||
            request.ChannelId == Guid.Empty)
            throw new ArgumentException("A current voice admission is required.");

        var command = new VoiceModerationCommand(request.RequestId, request.ChannelId, userId,
            request.Muted ? VoiceModerationAction.RestrictPublishing : VoiceModerationAction.LiftRestriction,
            Sources: MediaPublishSources.Microphone, RestrictionId: request.Muted ? request.RequestId : null,
            ExpectedVersion: request.Muted ? 0 : null, TargetAdmissionId: request.AdmissionId);

        // Match the room-before-database order used by admission and reconciliation. Hold the gate until commit.
        runtime.Rooms.TryGetValue(request.ChannelId, out var room);
        if (room is not null && !await room.TryWaitAsync(ct)) room = null;
        bool reconcile;
        IReadOnlyList<MemberModerationNoticeKind> actions;
        try
        {
            (_, _, reconcile, actions) = await PersistModerationAsync(user, owner, command, true, room, ct);
        }
        catch (DbUpdateConcurrencyException exception)
        {
            throw new MediaAccessException("Conflict", exception);
        }
        catch (DbUpdateException exception) when (exception.Entries.Any(entry => entry.Entity is MediaCommandReceipt))
        {
            // Requests for different rooms can race on the same actor/request key on MariaDB.
            var actorId = owner?.UserId ?? user!.UserId;
            if (!await database.MediaCommandReceipts.AsNoTracking().AnyAsync(receipt =>
                    receipt.ActorId == actorId && receipt.RequestId == command.RequestId &&
                    receipt.ChannelId != command.ChannelId, ct))
                throw;
            throw new MediaAccessException("Conflict", exception);
        }
        finally
        {
            room?.Gate.Release();
        }

        using var completion = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var visibleChannelName = actions.Count > 0
            ? await GetVisibleChannelNameAsync(userId, request.ChannelId, CancellationToken.None)
            : null;
        var reconciliation = reconcile
            ? media.ReconcileChannelAsync(command.ChannelId, completion.Token)
            : Task.CompletedTask;
        var notification = Task.CompletedTask;
        if (actions.Count > 0)
        {
            notification = realtime?.NotifyModerationAsync(userId,
                new MemberModerationNotice(request.RequestId, actions, visibleChannelName), CancellationToken.None) ??
                           Task.CompletedTask;
        }
        await Task.WhenAll(reconciliation, notification);
    }

    private async Task<(MediaRestriction? Restriction, DateTimeOffset At, bool Reconcile,
        IReadOnlyList<MemberModerationNoticeKind> Actions)> PersistModerationAsync(
        SessionPrincipal? user, AdministrationPrincipal? owner, VoiceModerationCommand command, bool memberMicrophone,
        RuntimeRoom? room, CancellationToken ct)
    {
        await using var transaction = await database.BeginChannelMutationAsync(ct);
        var actorId = owner?.UserId ?? user?.UserId ?? throw new SessionRevokedException();
        await SessionMutationAccess.LockUsersAsync(database, [actorId, command.UserId], ct);
        await MediaWriteCoordinator.LockChannelsAsync(database, [command.ChannelId], ct);
        var (moderatedChannel, actorPermissions) = await RequireAsync(user, owner, command.ChannelId, ct,
            command.Action switch
            {
                VoiceModerationAction.LiftRestriction => "members.unmute",
                VoiceModerationAction.Exclude => "members.move",
                _ => "members.mute"
            });
        var actor = actorId;
        await new AdministrationProtection(database).RequireAsync(actor, command.UserId, ct: ct);
        if (moderatedChannel.IsAfk) throw new MediaAccessException("Forbidden");

        if (memberMicrophone || command.Action != VoiceModerationAction.LiftRestriction)
            RequireAction(command.Sources, command.Action == VoiceModerationAction.Exclude);
        var now = _clock.GetUtcNow();
        if (!await database.Users.AnyAsync(x => x.Id == command.UserId && !x.IsAnonymized, ct))
            throw new MediaAccessException("ProfileNotFound");
        var payloadHash = ModerationHash(command);
        var receipt = await database.MediaCommandReceipts.AsNoTracking().SingleOrDefaultAsync(
            x => x.ActorId == actor && x.RequestId == command.RequestId, ct);
        if (receipt is not null)
        {
            if (!receipt.Matches(payloadHash))
                throw new MediaAccessException("Conflict");

            if (memberMicrophone)
            {
                await transaction.CommitAsync(ct);
                return (null, now, receipt.RestrictionId.HasValue, []);
            }
        }

        var beforeEffects = await ReadActiveRestrictionEffectsAsync(command.UserId, command.ChannelId, now, ct);

        if (memberMicrophone)
        {
            await RequireCurrentMemberAdmissionAsync(moderatedChannel, room, command, ct);
            if (command.Action == VoiceModerationAction.LiftRestriction)
            {
                var active = await database.MediaRestrictions.AsNoTracking().Where(x =>
                    x.ChannelId == command.ChannelId && x.UserId == command.UserId && !x.DenyJoin &&
                    x.DeniedSources == MediaPublishSources.Microphone && x.RevokedAt == null &&
                    (x.ExpiresAt == null || x.ExpiresAt > now)).ToListAsync(ct);
                foreach (var microphone in MediaWriteCoordinator.RefreshTracked(database, active, x => x.Id))
                {
                    microphone.Revoke(now);
                    AuditModeration(actor, owner is not null, command, now, moderatedChannel.Name);
                }

                // Keep one changed restriction as proof that a retry may need to finish SFU reconciliation.
                var changedRestrictionId = active.FirstOrDefault()?.Id;
                database.MediaCommandReceipts.Add(new MediaCommandReceipt(actor, command.RequestId, command.ChannelId,
                    payloadHash, now,
                    changedRestrictionId));
                await database.SaveChangesAsync(ct);
                var afterEffects = await ReadActiveRestrictionEffectsAsync(command.UserId, command.ChannelId, now, ct);
                await transaction.CommitAsync(ct);
                return (null, now, changedRestrictionId.HasValue,
                    GetRestrictionTransitionActions(beforeEffects, afterEffects));
            }
        }

        if (moderatedChannel.IsArchived && command.Action != VoiceModerationAction.LiftRestriction)
            throw new MediaAccessException("ArchivedChannel");
        MediaRestriction? restriction = null;
        var changed = false;
        if (IsKickOnly(command))
        {
            if (command.TargetAdmissionId is null || command.TargetAdmissionId == Guid.Empty ||
                command.ExpiresAt is not null || command.RestrictionId is not null)
                throw new ArgumentException("An exclusion requires the exact target admission.");
        }
        else
        {
            if (command.RestrictionId is not { } id || id == Guid.Empty ||
                command.ExpectedVersion is not { } expected || expected < 0)
                throw new ArgumentException(
                    "A restriction identity and expected version are required; new restrictions use version zero.");
            restriction =
                Fresh(await database.MediaRestrictions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct),
                    x => x.Id);
            if (restriction is not null &&
                (restriction.UserId != command.UserId || restriction.ChannelId != command.ChannelId))
                throw new MediaAccessException("Conflict");
            // Replacing a restriction also removes its previous effects, which requires their permissions.
            if (restriction is not null) RequireAction(restriction.DeniedSources, restriction.DenyJoin);
            if (command.Action == VoiceModerationAction.LiftRestriction)
            {
                if (restriction is null) throw new MediaAccessException("RestrictionNotFound");
                var result = restriction.RevokeExpected(expected, now);
                if (result == MediaRestrictionChange.Conflict) throw new MediaAccessException("Conflict");
                changed = result == MediaRestrictionChange.Changed;
            }
            else
            {
                var denyJoin = command.Action == VoiceModerationAction.Exclude;
                if (denyJoin && (command.ReentryMode, command.ExpiresAt) is
                    (VoiceReentryMode.Temporary, null) or (VoiceReentryMode.UntilRevoked, not null))
                    throw new ArgumentException("Invalid reentry expiry.");
                var sources = denyJoin ? MediaPublishSources.None : command.Sources;
                switch (restriction)
                {
                    case null when expected == 0:
                        {
                            restriction = new MediaRestriction(id, command.UserId, command.ChannelId, denyJoin, sources,
                                command.ExpiresAt,
                                command.Reason, now);
                            database.MediaRestrictions.Add(restriction);
                            changed = true;
                        }
                        break;
                    case null:
                        {
                            throw new MediaAccessException("Conflict");
                        }
                    default:
                        {
                            var result = restriction.UpdateExpected(expected, denyJoin, sources, command.ExpiresAt,
                                command.Reason, now);
                            if (result == MediaRestrictionChange.Conflict) throw new MediaAccessException("Conflict");
                            changed = result == MediaRestrictionChange.Changed;
                        }
                        break;
                }
            }
        }

        if (changed)
            AuditModeration(actor, owner is not null, command, now, moderatedChannel.Name);
        if (receipt is null)
            database.MediaCommandReceipts.Add(new MediaCommandReceipt(actor, command.RequestId, command.ChannelId,
                payloadHash, now,
                command.RestrictionId));
        await database.SaveChangesAsync(ct);
        var changedEffects = await ReadActiveRestrictionEffectsAsync(command.UserId, command.ChannelId, now, ct);
        await transaction.CommitAsync(ct);
        return (restriction, now, true, GetRestrictionTransitionActions(beforeEffects, changedEffects));

        void RequireAction(MediaPublishSources sources, bool denyJoin)
        {
            if (!VoiceModerationPolicy.Allows(actorPermissions, sources, denyJoin))
                throw new MediaAccessException("Forbidden");
        }
    }

    private async Task<(MediaPublishSources Sources, bool EntryDenied)> ReadActiveRestrictionEffectsAsync(
        Guid userId, Guid channelId, DateTimeOffset now, CancellationToken ct)
    {
        var restrictions = await database.MediaRestrictions.AsNoTracking().Where(value =>
                value.UserId == userId && value.ChannelId == channelId &&
                value.RevokedAt == null && (value.ExpiresAt == null || value.ExpiresAt > now))
            .Select(value => new { value.DenyJoin, value.DeniedSources }).ToArrayAsync(ct);
        var sources = restrictions.Where(value => !value.DenyJoin)
            .Aggregate(MediaPublishSources.None, (current, value) => current | value.DeniedSources);
        return (sources, restrictions.Any(value => value.DenyJoin));
    }

    private static List<MemberModerationNoticeKind> GetRestrictionTransitionActions(
        (MediaPublishSources Sources, bool EntryDenied) before, (MediaPublishSources Sources, bool EntryDenied) after)
    {
        var actions = new List<MemberModerationNoticeKind>();
        AddTransition(before.Sources, after.Sources, MediaPublishSources.Microphone,
            MemberModerationNoticeKind.MicrophoneDisabled,
            MemberModerationNoticeKind.MicrophoneEnabled);
        AddTransition(before.Sources, after.Sources, MediaPublishSources.Camera,
            MemberModerationNoticeKind.CameraBlocked,
            MemberModerationNoticeKind.CameraAllowed);
        AddTransition(before.Sources, after.Sources, MediaPublishSources.Screen | MediaPublishSources.ScreenAudio,
            MemberModerationNoticeKind.ScreenBlocked, MemberModerationNoticeKind.ScreenAllowed);
        if (before.EntryDenied != after.EntryDenied)
            actions.Add(after.EntryDenied ? MemberModerationNoticeKind.VoiceEntryBlocked :
                MemberModerationNoticeKind.VoiceEntryAllowed);
        return actions;

        void AddTransition(MediaPublishSources prior, MediaPublishSources current,
            MediaPublishSources sources, MemberModerationNoticeKind blocked,
            MemberModerationNoticeKind allowed)
        {
            var wasDenied = (prior & sources) != MediaPublishSources.None;
            var isDenied = (current & sources) != MediaPublishSources.None;
            if (wasDenied == isDenied) return;
            actions.Add(isDenied ? blocked : allowed);
        }
    }

    private async Task RequireCurrentMemberAdmissionAsync(Channel channel, RuntimeRoom? room,
        VoiceModerationCommand command, CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        if (channel.IsArchived || room is null ||
            !room.ActiveAdmissions.TryGetValue(command.TargetAdmissionId!.Value, out var admission) ||
            admission.UserId != command.UserId || admission.RevokedAt is not null || !admission.Present ||
            admission.LastPresentAt is not { } lastPresent || lastPresent <= now.AddSeconds(-30) ||
            !await database.AuthSessions.AsNoTracking().AnyAsync(x => x.Id == admission.AuthSessionId &&
                                                                      x.UserId == command.UserId &&
                                                                      x.RevokedAt == null && x.AccessExpiresAt > now,
                ct))
            throw new MediaAccessException("Conflict");
    }

    private void AuditModeration(Guid actor, bool administrator, VoiceModerationCommand command, DateTimeOffset now,
        string? channelName)
    {
        database.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), actor,
            (administrator ? "Admin." : "User.") + "Voice" + command.Action, command.UserId, now, null, channelName));
    }

    private static bool IsKickOnly(VoiceModerationCommand command)
    {
        return command is { Action: VoiceModerationAction.Exclude, ReentryMode: VoiceReentryMode.None };
    }

    private static string ModerationHash(VoiceModerationCommand command)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(
            command with { ExpiresAt = command.ExpiresAt?.ToUniversalTime(), Reason = command.Reason?.Trim() }))));
    }

    private T? Fresh<T, TKey>(T? snapshot, Func<T, TKey> key) where T : class where TKey : notnull
    {
        return snapshot is null ? null : MediaWriteCoordinator.RefreshTracked(database, [snapshot], key)[0];
    }

    private async Task<(Channel Channel, ChannelPermission Permissions)> RequireAsync(SessionPrincipal? user,
        AdministrationPrincipal? owner, Guid channelId, CancellationToken ct, string? machineAction = null)
    {
        var channel = await database.Channels.AsNoTracking().SingleOrDefaultAsync(x => x.Id == channelId, ct) ??
                      throw new MediaAccessException("ChannelNotFound");
        if (channel.Type != ChannelType.Voice) throw new MediaAccessException("Forbidden");
        var permissions =
            await new MediaActorAuthorization(database, _clock).GetPermissionsAsync(user, owner, channelId, ct,
                machineAction);
        return (channel, permissions);
    }

    private async Task<string?> GetVisibleChannelNameAsync(Guid userId, Guid channelId, CancellationToken ct)
    {
        try
        {
            var channelPermissions = await new SqliteChannelAuthorizationStore(database)
                .GetEffectiveAsync(userId, channelId, ct);
            if (!channelPermissions.Has(ChannelPermission.ViewChannel)) return null;
            return await database.Channels.AsNoTracking().Where(channel => channel.Id == channelId)
                .Select(channel => channel.Name).SingleOrDefaultAsync(ct);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static VoiceRestrictionSnapshot Snapshot(MediaRestriction restriction, string? displayName = null)
    {
        return new VoiceRestrictionSnapshot(
            restriction.Id, restriction.UserId,
            restriction.ChannelId, restriction.DenyJoin, restriction.DeniedSources, restriction.ExpiresAt,
            restriction.Reason, restriction.Version, displayName);
    }
}
