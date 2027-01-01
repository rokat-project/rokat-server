using Rokat.Application.Media;
using Rokat.Server.Security;

namespace Rokat.Server.Channels;

/// <summary>Returns a current batch of voice presence after server-side authentication and channel visibility checks.</summary>
public static class VoicePresenceEndpoints
{
    public static void MapVoicePresenceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/voice-presence",
            async (HttpContext context, VoiceModerationService service, CancellationToken ct) =>
            {
                var presence =
                    await service.GetPresenceAsync(AccessCredentials.BearerToken(context.Request) ?? string.Empty,
                        ct);
                return Results.Ok(new VoicePresenceResponse((VoiceChannelPresenceDto[])[.. presence.Select(channel =>
                    new VoiceChannelPresenceDto(channel.ChannelId,
                        channel.RoomId, channel.State, channel.ActiveCount, channel.MaxParticipants,
                        (VoiceParticipantResponse[])[.. channel.Participants.Select(VoiceModerationEndpoints.Participant)],
                        channel.Epoch, channel.Revision))]));
            });
        endpoints.MapGet("/api/v1/voice-presence/revisions",
            async (HttpContext context, VoiceModerationService service, CancellationToken ct) =>
            {
                var revisions = await service.GetPresenceRevisionsAsync(
                    AccessCredentials.BearerToken(context.Request) ?? string.Empty, ct);
                return Results.Ok(new VoicePresenceRevisionsResponse((VoicePresenceRevisionDto[])[.. revisions.Select(channel =>
                    new VoicePresenceRevisionDto(channel.ChannelId, channel.Epoch, channel.Revision))]));
            });
    }
}
