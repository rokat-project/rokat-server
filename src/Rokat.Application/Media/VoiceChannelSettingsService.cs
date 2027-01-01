using Rokat.Application.Security;

namespace Rokat.Application.Media;

public sealed record VoiceChannelSettings(
    Guid ChannelId,
    int? MaxParticipants,
    long Version,
    int MicrophoneBitrateKbps = 64,
    int EffectiveMicrophoneBitrateKbps = 64,
    int MaximumMicrophoneBitrateKbps = 256,
    int VoiceRoomCapacity = 16,
    int MaximumVoiceParticipantsPerRoom = 16);

public sealed record UpdateVoiceChannelSettingsCommand(
    Guid RequestId,
    Guid ChannelId,
    int? MaxParticipants,
    long ExpectedVersion,
    int MicrophoneBitrateKbps = 64);

/// <summary>Persists voice capacity while checking current channel-management rights in the same transaction.</summary>
public interface IVoiceChannelSettingsStore
{
    Task<VoiceChannelSettings> GetAsync(SessionPrincipal principal, Guid channelId,
        CancellationToken cancellationToken = default);

    Task<VoiceChannelSettings> UpdateAsync(SessionPrincipal principal, UpdateVoiceChannelSettingsCommand command,
        CancellationToken cancellationToken = default);

    Task<VoiceChannelSettings> UpdateAdministratorAsync(Guid actorId, UpdateVoiceChannelSettingsCommand command,
        CancellationToken cancellationToken = default);
}

/// <summary>Authenticates the profile before reading or changing a voice channel's participant limit.</summary>
public sealed class VoiceChannelSettingsService(SessionService sessions, IVoiceChannelSettingsStore store)
{
    public async Task<VoiceChannelSettings> GetAsync(string accessToken, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        return await store.GetAsync(await sessions.AuthenticateAccessAsync(accessToken, cancellationToken: cancellationToken), channelId,
            cancellationToken);
    }

    public async Task<VoiceChannelSettings> UpdateAsync(string accessToken, UpdateVoiceChannelSettingsCommand command,
        CancellationToken cancellationToken = default)
    {
        return await store.UpdateAsync(await sessions.AuthenticateAccessAsync(accessToken, cancellationToken: cancellationToken), command,
            cancellationToken);
    }
}
