using Rokat.Application.Media;
using Rokat.Server.Security;

namespace Rokat.Server.Channels;

/// <summary>Exposes permission-checked voice limits with optimistic channel version checks.</summary>
public static class VoiceChannelSettingsEndpoints
{
    public static void MapVoiceChannelSettingsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/channels/{channelId:guid}/voice-settings", async (HttpContext context, Guid channelId,
            VoiceChannelSettingsService service, CancellationToken ct) =>
            Results.Ok(ToContract(await service.GetAsync(Token(context), channelId, ct))));
        endpoints.MapPut("/api/v1/channels/{channelId:guid}/voice-settings", async (HttpContext context, Guid channelId,
            VoiceChannelSettingsService service, CancellationToken ct) =>
        {
            var request = await context.Request.ReadFromJsonAsync<UpdateVoiceChannelSettingsRequest>(ct)
                          ?? throw new ArgumentException("A request is required.");
            ApiProblemResults.SetRequestId(context, request.RequestId);
            return Results.Ok(ToContract(await service.UpdateAsync(Token(context),
                new UpdateVoiceChannelSettingsCommand(request.RequestId, channelId,
                    request.MaxParticipants, request.ExpectedVersion, request.MicrophoneBitrateKbps), ct)));
        });
    }

    private static VoiceChannelSettingsDto ToContract(VoiceChannelSettings settings)
    {
        return new VoiceChannelSettingsDto(settings.ChannelId, settings.MaxParticipants, settings.Version,
            settings.MicrophoneBitrateKbps,
            settings.EffectiveMicrophoneBitrateKbps, settings.MaximumMicrophoneBitrateKbps,
            settings.VoiceRoomCapacity, settings.MaximumVoiceParticipantsPerRoom);
    }

    private static string Token(HttpContext context)
    {
        return AccessCredentials.BearerToken(context.Request) ?? string.Empty;
    }
}
