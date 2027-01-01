using Rokat.Application.Media;
using Rokat.Server.Security;

namespace Rokat.Server.Channels;

/// <summary>Exposes permitted voice presence and separately authorized owner/user moderation.</summary>
public static class VoiceModerationEndpoints
{
    public static void MapVoiceModerationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        Map(endpoints, "/api/v1/channels", false);
        Map(endpoints, "/api/v1/admin/channels", true);
    }

    private static void Map(IEndpointRouteBuilder endpoints, string prefix, bool owner)
    {
        var stateEndpoint = endpoints.MapGet(prefix + "/{channelId:guid}/voice-state",
            async (HttpContext context, Guid channelId, VoiceModerationService service,
                Application.Media.IMediaRoomControl mediaRoom, CancellationToken ct) =>
            {
                var state = owner
                    ? await service.GetOwnerStateAsync(Token(context), channelId, ct)
                    : await service.GetStateAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context),
                        channelId, ct);
                return Results.Ok(new VoiceChannelStateResponse(state.ChannelId, state.RoomId, state.State,
                    (long)state.Permissions,
                    (VoiceParticipantResponse[])[.. state.Participants.Select(Participant)],
                    (VoiceRestrictionResponse[])[.. state.Restrictions.Select(Restriction)], state.ActiveCount, state.MaxParticipants,
                    state.MicrophoneBitrateKbps, state.EffectiveMicrophoneBitrateKbps,
                    state.MaximumMicrophoneBitrateKbps, state.Epoch, state.Revision,
                    mediaRoom.RoomCapacity, mediaRoom.MaximumParticipantsPerRoom ?? mediaRoom.RoomCapacity));
            });
        var moderation = endpoints.MapPost(prefix + "/{channelId:guid}/voice-moderation",
            async (HttpContext context, Guid channelId, VoiceModerationService service, CancellationToken ct) =>
            {
                var request = await context.Request.ReadFromJsonAsync<ModerateVoiceRequest>(ct) ??
                              throw new ArgumentException("A moderation request is required.");
                if (request.ChannelId != channelId) throw new ArgumentException("Invalid channel identity.");
                ApiProblemResults.SetRequestId(context, request.RequestId);
                var command = new VoiceModerationCommand(request.RequestId, request.ChannelId, request.UserId,
                    (Application.Media.VoiceModerationAction)request.Action,
                    (Application.Media.VoiceReentryMode)request.ReentryMode,
                    request.ExpiresAt, MediaSourceNames.FromNames(request.PublishSources), request.Reason,
                    request.RestrictionId,
                    request.ExpectedVersion, request.TargetAdmissionId);
                var result = owner
                    ? await service.ModerateAsOwnerAsync(Token(context), command, ct)
                    : await service.ModerateAsync(Token(context), command, ct);
                return Results.Ok(new VoiceModerationResponse(result is null ? null : Restriction(result)));
            });
        if (!owner) return;

        stateEndpoint.WithMetadata(new AdministrationEndpointAccess("voiceState"));
        moderation.WithMetadata(new AdministrationEndpointAccess("members"));
    }

    private static string Token(HttpContext context)
    {
        return AccessCredentials.BearerToken(context.Request)
               ?? string.Empty;
    }

    internal static VoiceParticipantResponse Participant(VoiceParticipantSnapshot value)
    {
        return new VoiceParticipantResponse(value.UserId,
            value.DisplayName,
            value.SessionId, value.Identity, value.AvatarVersion, value.MicState, value.PublishedSources ?? [],
            value.IsDeafened, value.WatchingScreenIdentity, value.IsBot, value.ReceiveSources, value.MediaAccessState,
            value.BotInstallationId);
    }

    private static VoiceRestrictionResponse Restriction(VoiceRestrictionSnapshot value)
    {
        return new VoiceRestrictionResponse(value.Id, value.UserId,
            value.ChannelId,
            value.DenyJoin, MediaSourceNames.ToNames(value.DeniedSources), value.ExpiresAt, value.Reason, value.Version,
            value.DisplayName);
    }
}
