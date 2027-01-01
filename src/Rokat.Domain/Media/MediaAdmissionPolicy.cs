using Rokat.Domain.Channels;
using Rokat.Domain.Security;

namespace Rokat.Domain.Media;

/// <summary>Decides media admission from authenticated session, channel and restriction facts supplied by a coordinator.</summary>
public static class MediaAdmissionPolicy
{
    public static MediaAdmissionDecision Evaluate(AuthSession? session, long passwordVersion, Channel? channel,
        ChannelPermission permissions, IEnumerable<MediaRestriction> restrictions, DateTimeOffset now)
    {
        if (session is null || !IsSessionUsable(session, passwordVersion, now))
            return new MediaAdmissionDecision(MediaAdmissionDenial.SessionRevoked);
        return EvaluateAuthorized(channel, permissions, restrictions, now);
    }

    public static bool IsSessionUsable(AuthSession session, long passwordVersion, DateTimeOffset now)
        => session.PasswordVersion == passwordVersion && session.IsUsable(now);

    /// <summary>Applies the same room and moderation rules after a machine or human session has been authenticated.</summary>
    public static MediaAdmissionDecision EvaluateAuthorized(Channel? channel, ChannelPermission permissions,
        IEnumerable<MediaRestriction> restrictions, DateTimeOffset now)
    {
        if (channel is null) return new MediaAdmissionDecision(MediaAdmissionDenial.ChannelNotFound);
        if (channel.IsArchived) return new MediaAdmissionDecision(MediaAdmissionDenial.ArchivedChannel);
        if (channel.Type != ChannelType.Voice || channel.IsAfk ||
            (permissions & (ChannelPermission.ViewChannel | ChannelPermission.Connect)) !=
            (ChannelPermission.ViewChannel | ChannelPermission.Connect))
            return new MediaAdmissionDecision(MediaAdmissionDenial.Forbidden);
        ArgumentNullException.ThrowIfNull(restrictions);
        var denyJoin = false;
        var deniedSources = MediaPublishSources.None;
        foreach (var restriction in restrictions)
        {
            if (!restriction.IsActive(now)) continue;
            denyJoin |= restriction.DenyJoin;
            deniedSources |= restriction.DeniedSources;
        }

        if (denyJoin) return new MediaAdmissionDecision(MediaAdmissionDenial.MediaJoinRestricted);
        var sources = (permissions.HasFlag(ChannelPermission.Speak) ? MediaPublishSources.Microphone : 0) |
                      (permissions.HasFlag(ChannelPermission.StartStreams)
                          ? MediaPublishSources.Camera | MediaAdmission.ScreenSources
                          : 0);
        return new MediaAdmissionDecision(MediaAdmissionDenial.None, sources & ~deniedSources);
    }

    public static bool IsFull(int? maximumParticipants, int activeAdmissions)
    {
        return maximumParticipants is { } maximum && activeAdmissions >= maximum;
    }

    public static bool IsForbiddenPublication(MediaPublishSources source, MediaPublishSources allowedSources)
    {
        return source == MediaPublishSources.None || (source & MediaAdmission.ScreenSources) == 0 &&
            !allowedSources.HasFlag(source);
    }

    public static bool RejectScreenPublication(MediaPublishSources source, int width, int height,
        ScreenPublicationQuality? authorization)
    {
        return (source & MediaAdmission.ScreenSources) != 0 &&
               (authorization is null || source == MediaPublishSources.Screen &&
                   (width > authorization.Width || height > authorization.Height));
    }
}

public enum MediaAdmissionDenial
{
    None,
    SessionRevoked,
    ChannelNotFound,
    ArchivedChannel,
    Forbidden,
    MediaJoinRestricted
}

public sealed record MediaAdmissionDecision(
    MediaAdmissionDenial Denial,
    MediaPublishSources Sources = MediaPublishSources.None);
