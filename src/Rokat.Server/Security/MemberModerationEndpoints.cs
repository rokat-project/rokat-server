using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Media;
using Rokat.Application.Security;
using Rokat.Domain.Media;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Diagnostics;
using Permission = Rokat.Domain.Channels.ChannelPermission;

namespace Rokat.Server.Security;

/// <summary>Exposes member-scoped moderation through current profile sessions and role grants.</summary>
public static class MemberModerationEndpoints
{
    public static void MapMemberModerationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        foreach (var administrator in new[] { false, true })
        {
            var prefix = $"/api/v1/{(administrator ? "admin/" : "")}members/{{userId:guid}}";
            var moderation = endpoints.MapGet(prefix + "/moderation", async (HttpContext context, Guid userId,
                RokatDbContext database, IMemberModerationPresenceReader presenceReader, TimeProvider clock,
                CancellationToken ct) =>
            {
                var (user, owner) = Principals(context, administrator);
                await RequireTargetAsync(database, userId, ct);
                var actor = user ?? new SessionPrincipal(owner!.UserId, owner.SessionId, 0);
                if (actor.UserId == userId ||
                    !await new AdministrationProtection(database).CanActAsync(
                        actor.UserId, userId, ct: ct))
                    return Results.Ok(new MemberModerationContextDto(ChannelPermission.None, [], []));
                var (channels, batch, presence) = await presenceReader.ReadAsync(actor, userId, ct);
                var serverPermissions = batch.GetServerPermissions(actor.UserId);
                var permissions = serverPermissions &
                                  (Permission.KickMembers | Permission.BanMembers | Permission.ModerateMembers);
                if ((serverPermissions &
                     (Permission.OpenAdminPanel | Permission.RemoveMembers)) ==
                    (Permission.OpenAdminPanel | Permission.RemoveMembers))
                    permissions |= Permission.RemoveMembers;
                var rooms = new List<MemberVoiceTargetDto>();
                var now = clock.GetUtcNow();
                ILookup<Guid, MediaRestriction>? restrictions = null;
                foreach (var channel in channels)
                {
                    var effective = batch.GetEffective(actor.UserId, channel.Id);
                    if (!effective.Has(Permission.ViewChannel)) continue;
                    var participant = presence.FirstOrDefault(state => state.ChannelId == channel.Id)?.Participants
                        .FirstOrDefault(participant => participant.UserId == userId);
                    if (participant is null) continue;
                    var canMute = !channel.IsAfk && effective.Has(Permission.MuteMembers);
                    var canMove = effective.Has(Permission.MoveMembers);
                    if (!canMute && !canMove) continue;
                    restrictions ??= (await database.MediaRestrictions.AsNoTracking().Where(value =>
                        value.UserId == userId && value.RevokedAt == null &&
                        (value.DenyJoin || value.DeniedSources == MediaPublishSources.Microphone) &&
                        (value.ExpiresAt == null || value.ExpiresAt > now)).ToListAsync(ct))
                        .ToLookup(value => value.ChannelId);
                    var mutes = canMute ? restrictions[channel.Id].Where(value => !value.DenyJoin) : [];
                    rooms.Add(new MemberVoiceTargetDto(channel.Id, channel.Name, participant.SessionId, canMute,
                        canMove,
                        (VoiceRestrictionResponse[])[.. mutes.Select(value => new VoiceRestrictionResponse(value.Id, userId, channel.Id,
                            false, ["microphone"], value.ExpiresAt, value.Reason, value.Version))]));
                    if (canMute) permissions |= Permission.MuteMembers;
                    if (canMove) permissions |= Permission.MoveMembers;
                }

                var destinations = restrictions is not null && rooms.Any(room => room.CanMove)
                    ? channels.Where(channel =>
                        {
                            if (!batch.GetEffective(actor.UserId, channel.Id)
                                    .Has(Permission.ViewChannel | Permission.MoveMembers)) return false;
                            var member = batch.GetEffective(userId, channel.Id);
                            // AFK is a silent placement with its own move rules, outside media admission.
                            if (channel.IsAfk) return member.Has(Permission.ViewChannel | Permission.Connect);
                            return MediaAdmissionPolicy.EvaluateAuthorized(channel, member.Permissions,
                                restrictions[channel.Id], now).Denial == MediaAdmissionDenial.None;
                        })
                        .Select(channel => new MemberMoveChannelDto(channel.Id, channel.Name)).ToArray()
                    : [];
                return Results.Ok(new MemberModerationContextDto((ChannelPermission)permissions, rooms,
                    destinations));
            });

            var kick = endpoints.MapPost(prefix + "/kick", async (HttpContext context, Guid userId,
                MemberKickRequest request,
                ChannelAuthorizationService authorization, RokatDbContext database, ProfileKickService kicks,
                CancellationToken ct) =>
            {
                var (user, owner) = Principals(context, administrator);
                await AuthorizeAsync(authorization, database, user, owner, userId, Permission.KickMembers, ct);
                ApiProblemResults.SetRequestId(context, request.RequestId);
                await PostCommitModerationLogging.RunAsync(context, "ProfileKick", () => kicks.KickAsync(
                    new ProfileKickCommand(request.RequestId, userId, owner?.SessionId ?? user!.SessionId), ct));
                return Results.NoContent();
            });

            var ban = endpoints.MapPost(prefix + "/ban", async (HttpContext context, Guid userId,
                MemberBanRequest request,
                ChannelAuthorizationService authorization, RokatDbContext database, IBanManagement bans,
                IRealtimeConnectionRegistry realtime, IMediaSessionStore media, TimeProvider clock,
                CancellationToken ct) =>
            {
                var (user, owner) = Principals(context, administrator);
                await AuthorizeAsync(authorization, database, user, owner, userId, Permission.BanMembers, ct);
                var now = clock.GetUtcNow();
                if (request.RequestId == Guid.Empty || request.Reason?.Length > 512)
                    throw new ArgumentException("Invalid member ban.");
                ApiProblemResults.SetRequestId(context, request.RequestId);
                var result = await bans.CreateAsync(new CreateBanCommand(request.RequestId, userId, null, null,
                    request.ExpiresAt,
                    request.Reason, owner?.UserId ?? user!.UserId,
                    true,
                    ActorSessionId: owner?.SessionId ?? user!.SessionId), now, ct);
                await PostCommitModerationLogging.RunAsync(context, "BanSessionRevocation", () =>
                    BanSessionRevocation.RevokeAsync(request.RequestId, result, realtime, media));
                return Results.NoContent();
            });

            var move = endpoints.MapPost(prefix + "/move", async (HttpContext context, Guid userId,
                MoveMemberVoiceRequest request,
                IMemberVoiceMover moves, CancellationToken ct) =>
            {
                var (user, owner) = Principals(context, administrator);
                ApiProblemResults.SetRequestId(context, request.RequestId);
                await moves.MoveAsync(user, owner, userId, request, ct);
                return Results.NoContent();
            });

            var microphone = endpoints.MapPost(prefix + "/microphone", async (HttpContext context, Guid userId,
                MemberMicrophoneRequest request, IVoiceModerationStore voice, CancellationToken ct) =>
            {
                var (user, owner) = Principals(context, administrator);
                if (user?.UserId == userId) throw new MediaAccessException("Forbidden");
                ApiProblemResults.SetRequestId(context, request.RequestId);
                await voice.SetMemberMicrophoneAsync(user, owner, userId, request, ct);
                return Results.NoContent();
            });
            if (!administrator) continue;

            moderation.WithMetadata(new AdministrationEndpointAccess("members"));
            kick.WithMetadata(new AdministrationEndpointAccess("members", Permission.KickMembers));
            ban.WithMetadata(new AdministrationEndpointAccess("members", Permission.BanMembers));
            move.WithMetadata(new AdministrationEndpointAccess("members", Permission.MoveMembers));
            microphone.WithMetadata(new AdministrationEndpointAccess("members", Permission.MuteMembers));
            endpoints.MapPost(prefix + "/remove", RemoveProfileAsync)
                .WithMetadata(new AdministrationEndpointAccess("members", Permission.RemoveMembers));
        }

    }

    private static async Task<IResult> RemoveProfileAsync(HttpContext context, Guid userId,
        RemoveMemberRequest request, ProfileAdminRemovalService profiles, ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        var (_, owner) = Principals(context, true);
        ApiProblemResults.SetRequestId(context, request.RequestId);
        var logger = loggerFactory.CreateLogger("ProfileAdminRemoval");
        using var requestScope = logger.BeginScope(new Dictionary<string, object?>
        { ["RequestId"] = ApiProblemResults.GetRequestId(context) });
        try
        {
            await profiles.RemoveAsync(new ProfileAdminRemovalCommand(request.RequestId, userId, owner!.SessionId), ct);
        }
        catch (Exception exception) when
            (exception.Data[ProfileAdminRemovalDiagnostics.FailedPhasesDataKey] is string phases)
        {
            SafeExceptionLogging.Write(context, exception, logger, "ProfileAdminRemoval", "PostCommit." + phases,
                levelOverride: LogLevel.Error);
            throw;
        }

        return Results.NoContent();
    }

    private static (SessionPrincipal? User, AdministrationPrincipal? Owner) Principals(HttpContext context,
        bool administrator)
    {
        return administrator
            ? (null,
                context.Items[typeof(AdministrationPrincipal)] as AdministrationPrincipal ??
                throw new SessionRevokedException())
            : (RokatAccessAuthenticationHandler.RequirePrincipal(context), null);
    }

    private static async Task RequireTargetAsync(RokatDbContext database, Guid userId, CancellationToken ct)
    {
        if (userId == Guid.Empty || !await database.Users.AsNoTracking()
                .AnyAsync(user => user.Id == userId && !user.IsAnonymized, ct))
            throw new MediaAccessException("ProfileNotFound");
    }

    private static async Task AuthorizeAsync(ChannelAuthorizationService authorization, RokatDbContext database,
        SessionPrincipal? user, AdministrationPrincipal? owner, Guid target, Permission permission,
        CancellationToken ct)
    {
        await RequireTargetAsync(database, target, ct);
        await new AdministrationProtection(database).RequireAsync(
            owner?.UserId ?? user?.UserId ?? throw new SessionRevokedException(), target, ct: ct);
        if (owner is not null)
        {
            if (!owner.Permissions.HasFlag(permission))
                throw new MediaAccessException("Forbidden");
            return;
        }

        if (user is null || user.UserId == target) throw new MediaAccessException("Forbidden");
        await authorization.RequireServerAsync(user.UserId, permission, ct);
    }
}
