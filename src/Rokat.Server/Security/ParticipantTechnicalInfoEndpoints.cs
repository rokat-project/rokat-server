using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Domain.Media;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;
using Rokat.Server.Realtime;
using Permission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Security;

/// <summary>Projects a participant's technical information for administrators with diagnostics access.</summary>
internal static class ParticipantTechnicalInfoEndpoints
{
    internal static void MapParticipantTechnicalInfoEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/admin/profiles/{userId:guid}/technical-info", ReadAsync)
            .WithMetadata(new AdministrationEndpointAccess("diagnostics"));
    }

    private static async Task<IResult> ReadAsync(Guid userId, HttpContext context, RokatDbContext database,
        IChannelAuthorizationStore authorization, IVoiceModerationStore voice, IProfileDeviceHistory devices,
        ISessionTechnicalInfoReader sessions, RealtimeConnectionRegistry realtime, ProfileActivityRegistry activity,
        TimeProvider clock, CancellationToken cancellationToken)
    {
        var actor = context.Items[typeof(AdministrationPrincipal)] as AdministrationPrincipal
                    ?? throw new SessionRevokedException();
        var query = new ProfileTechnicalInfoQuery(database);
        var now = clock.GetUtcNow();
        context.Response.Headers.CacheControl = "no-store";

        await using var transaction = await database.BeginReadSnapshotAsync(cancellationToken);
        var profile = await database.Users.AsNoTracking().SingleOrDefaultAsync(user =>
            user.Id == userId && !user.IsAnonymized && user.BotInstallationId == null &&
            user.IncomingWebhookId == null && database.ProfileCredentials.Any(credential => credential.UserId == userId),
            cancellationToken);
        if (profile is null) throw new MediaAccessException("ProfileNotFound");

        var channels = await database.Channels.AsNoTracking().Select(channel => new { channel.Id, channel.Name })
            .ToArrayAsync(cancellationToken);
        var permissions = await authorization.GetEffectiveBatchAsync([actor.UserId],
            (Guid[])[.. channels.Select(channel => channel.Id)], cancellationToken);
        const Permission required = Permission.OpenAdminPanel | Permission.ViewDiagnostics;
        if ((permissions.GetServerPermissions(actor.UserId) & required) != required)
            throw new ConnectionSecurityException("Participant diagnostics are not permitted.", ApiErrorCodes.Forbidden);
        var isCreator = actor.IsCreator && permissions.CreatorId == actor.UserId;
        var visibleChannels = channels.Where(channel =>
                permissions.GetEffective(actor.UserId, channel.Id).Has(Permission.ViewChannel))
            .ToDictionary(channel => channel.Id, channel => channel.Name);

        var stored = await query.ReadStorageTotalsAsync(userId, cancellationToken);
        var messageCount = await query.ReadMessageCountAsync(userId,
            isCreator ? null : visibleChannels.Keys, cancellationToken);
        var restrictions = ToRestrictions(await query.ReadActiveRestrictionsAsync(userId, now, cancellationToken),
            visibleChannels);
        var observedSessions = await sessions.ListSessionsAsync(userId, cancellationToken);
        var connectedSessions = realtime.GetConnectedSessionIds(userId);
        var clientVersion = observedSessions.FirstOrDefault(session =>
                connectedSessions.Contains(session.SessionId) && session.ClientVersion is not null)?.ClientVersion
            ?? observedSessions.FirstOrDefault(session => session.ClientVersion is not null)?.ClientVersion;
        var deviceHistory = isCreator
            ? ToDevices(await devices.ListDevicesAsync(userId, cancellationToken),
                [.. observedSessions.Where(session => connectedSessions.Contains(session.SessionId) &&
                                                      session.ProfileDeviceId.HasValue)
                    .Select(session => session.ProfileDeviceId!.Value)])
            : null;
        await transaction.CommitAsync(cancellationToken);

        var participantVoice = await ReadVoiceAsync(voice, actor, userId, visibleChannels, cancellationToken);
        var presence = activity.Resolve(userId, profile.PresencePreference, profile.LastSeenAt, now,
            actor.UserId == userId);
        return Results.Ok(new ParticipantTechnicalInfoDto(userId, profile.DisplayName, profile.JoinedAt,
            profile.LastVisibleSeenAt, presence, clientVersion, participantVoice, deviceHistory,
            ToStorage(stored, messageCount), restrictions));
    }

    private static async Task<ParticipantVoiceInfoDto?> ReadVoiceAsync(IVoiceModerationStore voice,
        AdministrationPrincipal actor, Guid userId, Dictionary<Guid, string> visibleChannels,
        CancellationToken cancellationToken)
    {
        var rooms = await voice.GetPresenceAsync(new SessionPrincipal(actor.UserId, actor.SessionId, 0),
            cancellationToken);
        foreach (var room in rooms)
        {
            if (!visibleChannels.TryGetValue(room.ChannelId, out var name)) continue;
            var participant = room.Participants.FirstOrDefault(candidate => candidate.UserId == userId);
            if (participant is not null)
                return new ParticipantVoiceInfoDto(room.ChannelId, name, participant.Identity, participant.MicState,
                    participant.IsDeafened, participant.PublishedSources ?? []);
        }

        return null;
    }

    private static ProfileDeviceDto[] ToDevices(IReadOnlyList<ProfileDeviceSnapshot> snapshots,
        HashSet<Guid> connectedDeviceIds)
    {
        return [.. snapshots.Select(device => new ProfileDeviceDto(device.Id, (HardwarePlatform)device.Platform,
            device.FirstSeenAt, device.LastSeenAt, (HardwareComponentDto[])[.. device.DisplayComponents.Select(component =>
                new HardwareComponentDto(HardwareFingerprintPolicy.ParseKind(component.Key), component.Value))], device.IsBlocked, connectedDeviceIds.Contains(device.Id)))];
    }

    private static ParticipantStorageDto ToStorage(IReadOnlyList<ProfileStorageCategoryTotal> totals, long messageCount)
    {
        var categories = totals.Select(row => new AdminStorageCategoryDto(row.StorageCategory, row.FileCount, row.Bytes))
            .ToArray();
        return new ParticipantStorageDto(categories.Sum(item => item.Bytes),
            categories.Where(item => item.Id is not ("previews" or "avatar" or "banner")).Sum(item => item.Count),
            messageCount, categories);
    }

    private static List<ParticipantRestrictionDto> ToRestrictions(ProfileActiveRestrictions restrictions,
        Dictionary<Guid, string> visibleChannels)
    {
        var rows = new List<ParticipantRestrictionDto>();
        if (restrictions.Timeout is { } timeout)
            rows.Add(new ParticipantRestrictionDto("timeout", null, null, timeout.ExpiresAt, timeout.Reason));

        foreach (var restriction in restrictions.VoiceRestrictions)
        {
            if (!visibleChannels.TryGetValue(restriction.ChannelId, out var channelName)) continue;
            if (restriction.DenyJoin)
                rows.Add(new ParticipantRestrictionDto("denyJoin", restriction.ChannelId, channelName,
                    restriction.ExpiresAt, restriction.Reason));
            if (restriction.DeniedSources.HasFlag(MediaPublishSources.Microphone))
                rows.Add(new ParticipantRestrictionDto("serverMute", restriction.ChannelId, channelName,
                    restriction.ExpiresAt, restriction.Reason));
        }

        return rows;
    }
}
