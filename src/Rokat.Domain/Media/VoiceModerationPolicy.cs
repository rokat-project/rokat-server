using Rokat.Domain.Channels;

namespace Rokat.Domain.Media;

/// <summary>Calculates the permissions needed to introduce or remove a restriction's exact room effects.</summary>
public static class VoiceModerationPolicy
{
    private static ChannelPermission RequiredPermissions(MediaPublishSources sources, bool denyJoin)
    {
        return denyJoin
            ? ChannelPermission.ModerateVoice
            : ((sources & MediaPublishSources.Microphone) != 0
                  ? ChannelPermission.MuteMembers
                  : ChannelPermission.None) |
              ((sources & ~MediaPublishSources.Microphone) != 0
                  ? ChannelPermission.ModerateVoice
                  : ChannelPermission.None);
    }

    public static bool Allows(ChannelPermission permissions, MediaPublishSources sources, bool denyJoin)
    {
        var required = RequiredPermissions(sources, denyJoin);
        return (permissions & required) == required;
    }
}
