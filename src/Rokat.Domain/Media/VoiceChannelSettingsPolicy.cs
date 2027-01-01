using Rokat.Domain.Channels;

namespace Rokat.Domain.Media;

/// <summary>Preserves existing channel limits above a lowered server ceiling and rejects new excessive selections.</summary>
public static class VoiceChannelSettingsPolicy
{
    public static VoiceSettingsDecision Evaluate(Channel channel, long expectedVersion, int? maxParticipants,
        int microphoneBitrateKbps, int maximumMicrophoneBitrateKbps, int maximumParticipantsPerRoom = 16)
    {
        if (maxParticipants is <= 0 || microphoneBitrateKbps is not (32 or 64 or 96 or 128 or 192 or 256))
            return VoiceSettingsDecision.InvalidRequest;
        if (channel.IsAfk) return VoiceSettingsDecision.Forbidden;
        if (channel.Type != ChannelType.Voice) return VoiceSettingsDecision.InvalidRequest;
        if (channel.Version != expectedVersion) return VoiceSettingsDecision.Conflict;
        if (maxParticipants > maximumParticipantsPerRoom && maxParticipants != channel.MaxParticipants)
            return VoiceSettingsDecision.InvalidRequest;
        return microphoneBitrateKbps > maximumMicrophoneBitrateKbps &&
               microphoneBitrateKbps != channel.MicrophoneBitrateKbps
            ? VoiceSettingsDecision.MediaQualityExceeded
            : VoiceSettingsDecision.Allowed;
    }
}

public enum VoiceSettingsDecision
{
    Allowed,
    InvalidRequest,
    Forbidden,
    Conflict,
    MediaQualityExceeded
}
