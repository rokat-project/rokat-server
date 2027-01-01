using Rokat.Application.Media;
using Rokat.Domain.Channels;

namespace Rokat.Application.Channels;

/// <summary>Reads visible channel settings without projecting individual roles or effective user permissions into common restrictions.</summary>
public sealed class ChannelSettingsService(
    ITextChannelStore channels,
    IChannelManagementReadStore overwrites,
    IServerMediaQualityStore quality)
{
    public async Task<ChannelSettingsDto> ReadAsync(Guid actorId, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        var channel = await channels.GetChannelAsync(actorId, channelId, cancellationToken)
                      ?? throw new TextChannelException("Forbidden", "The channel is unavailable.");
        if (channel.IsAfk)
            throw new TextChannelException("Forbidden", "The AFK room has no channel settings.");
        var common = (await overwrites.GetOverwritesAsync(channelId, cancellationToken))
            .SingleOrDefault(item => item.RoleId == ChannelDefaults.EveryoneRoleId);
        var denied = common is null
            ? Contracts.Channels.ChannelPermission.None
            : (Contracts.Channels.ChannelPermission)common.Deny;
        var voice = channel.Type == TextChannelKind.Voice;
        int? effective = voice
            ? MediaQualityPolicy.EffectiveMicrophoneBitrate(channel.MicrophoneBitrateKbps,
                (await quality.ReadAsync(cancellationToken)).MaximumMicrophoneBitrateKbps)
            : null;

        return new ChannelSettingsDto(channel.Id, channel.Version, (Contracts.Channels.ChannelType)channel.Type,
            channel.ArchivedAt.HasValue,
            denied,
            voice ? channel.MaxParticipants : null, voice ? channel.MicrophoneBitrateKbps : null, effective,
            voice && effective != channel.MicrophoneBitrateKbps);
    }
}
