namespace Rokat.Domain.Media;

/// <summary>Owns one profile's admission, confirmed presence and explicitly authorized screen publication.</summary>
public sealed class MediaAdmission
{
    public const MediaPublishSources ScreenSources = MediaPublishSources.Screen | MediaPublishSources.ScreenAudio;

    public MediaAdmission(Guid id, Guid userId, Guid authSessionId, Guid channelId, string roomId,
        MediaPublishSources sources, DateTimeOffset now)
    {
        if (id == Guid.Empty || userId == Guid.Empty || authSessionId == Guid.Empty || channelId == Guid.Empty)
            throw new ArgumentException("Admission, profile, session and channel identities are required.");
        ArgumentException.ThrowIfNullOrWhiteSpace(roomId);
        Id = id;
        UserId = userId;
        AuthSessionId = authSessionId;
        ChannelId = channelId;
        RoomId = roomId;
        Sources = sources & ~ScreenSources;
        PendingExpiresAt = now.AddMinutes(1);
    }

    public Guid Id { get; }
    public Guid UserId { get; }
    public Guid AuthSessionId { get; }
    public Guid ChannelId { get; }
    public string RoomId { get; }
    public string Identity => $"u{UserId:N}s{Id:N}";
    public MediaPublishSources Sources { get; private set; }
    public ScreenPublicationQuality? ScreenQuality { get; private set; }
    public string? ScreenStopReason { get; private set; }
    private DateTimeOffset PendingExpiresAt { get; }
    public DateTimeOffset? LastPresentAt { get; private set; }
    private DateTimeOffset? AbsentSince { get; set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public string? Reason { get; private set; }
    public Guid? MoveRequestId { get; private set; }
    public Guid? MovedToChannelId { get; private set; }
    public string? MovedToChannelName { get; private set; }
    public bool Present { get; private set; }
    public bool IsDeafened { get; private set; }
    public string? WatchingScreenIdentity { get; private set; }

    public bool CanAutomaticallyReenter => RevokedAt is not null && Reason is not
        ("Afk" or "Excluded" or "Left" or "Banned" or "Kicked" or "SessionReplaced" or "PublishViolation");

    public bool Revoke(DateTimeOffset now, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (RevokedAt is not null) return false;
        RevokedAt = now;
        Reason = reason;
        ScreenQuality = null;
        Sources &= ~ScreenSources;
        Present = false;
        WatchingScreenIdentity = null;
        return true;
    }

    /// <summary>Prevents a retired admission from automatically replacing a newer explicit session.</summary>
    public void RecordSessionReplacement()
    {
        if (RevokedAt is null) throw new InvalidOperationException("Only a retired admission can be superseded.");
        Reason = "SessionReplaced";
        MovedToChannelId = null;
        MovedToChannelName = null;
    }

    public void RecordMove(Guid requestId, Guid channelId, string channelName)
    {
        if (requestId == Guid.Empty || channelId == Guid.Empty || channelId == ChannelId)
            throw new ArgumentException("A move requires a request and a different destination.");
        ArgumentException.ThrowIfNullOrWhiteSpace(channelName);
        RequireActive();
        MoveRequestId = requestId;
        MovedToChannelId = channelId;
        MovedToChannelName = channelName;
    }

    public void ChangeDeafened(bool deafened)
    {
        RequireActive();
        IsDeafened = deafened;
    }

    /// <summary>Records explicit screen viewing after the room owner has verified the target publication.</summary>
    public void WatchScreen(MediaAdmission? publisher)
    {
        RequireActive();
        if (publisher is not null && (publisher.Id == Id || publisher.RoomId != RoomId ||
                                      publisher.ChannelId != ChannelId || publisher.RevokedAt is not null ||
                                      !publisher.Present || !publisher.Sources.HasFlag(MediaPublishSources.Screen)))
            throw new InvalidOperationException("A viewer requires another active screen publisher in the same room.");
        WatchingScreenIdentity = publisher?.Identity;
    }

    public ScreenPublicationDecision AuthorizeScreen(ScreenPublicationQuality quality,
        ScreenPublicationQuality ceiling, MediaPublishSources allowedSources)
    {
        RequireActive();
        if (!quality.IsWithin(ceiling)) return ScreenPublicationDecision.QualityExceeded;
        if ((allowedSources & ScreenSources) == 0) return ScreenPublicationDecision.Forbidden;
        if (ScreenQuality is not null && ScreenQuality != quality) return ScreenPublicationDecision.Conflict;
        ScreenQuality = quality;
        ScreenStopReason = null;
        return ScreenPublicationDecision.Authorized;
    }

    public void StopScreen(string? reason)
    {
        ScreenQuality = null;
        ScreenStopReason = reason;
        Sources &= ~ScreenSources;
    }

    public void ApplyPublicationRules(MediaPublishSources allowedSources, ScreenPublicationQuality ceiling)
    {
        if (RevokedAt is not null) return;
        if (ScreenQuality is not null &&
            ((allowedSources & ScreenSources) == 0 || !ScreenQuality.IsWithin(ceiling)))
            StopScreen((allowedSources & ScreenSources) == 0 ? "AccessLost" : "QualityLimitReduced");
        Sources = allowedSources & (ScreenQuality is null ? ~ScreenSources : ~MediaPublishSources.None);
    }

    public void ConfirmPresence(DateTimeOffset now)
    {
        RequireActive();
        Present = true;
        LastPresentAt = now;
        AbsentSince = null;
    }

    public void ObserveAbsence(DateTimeOffset now)
    {
        Present = false;
        WatchingScreenIdentity = null;
        if (LastPresentAt is not null) AbsentSince ??= now;
    }

    public string? ExpirationReason(DateTimeOffset now, bool temporaryRoom, TimeSpan absenceGrace)
    {
        return RevokedAt is not null ? null :
            LastPresentAt is null && PendingExpiresAt <= now ? "AdmissionExpired" :
            AbsentSince is { } absent && (temporaryRoom || now - absent >= absenceGrace) ? "ParticipantAbsent" : null;
    }

    private void RequireActive()
    {
        if (RevokedAt is not null) throw new InvalidOperationException("The admission has been revoked.");
    }
}

public enum ScreenPublicationDecision
{
    Authorized,
    QualityExceeded,
    Forbidden,
    Conflict
}

/// <summary>Describes validated screen pixels, frame rate and bitrate without a dependency on network contracts.</summary>
public sealed record ScreenPublicationQuality
{
    public ScreenPublicationQuality(int width, int height, int framesPerSecond, int bitrateKbps)
    {
        if (width is <= 0 or > 3840 || height is <= 0 or > 2160 || framesPerSecond is <= 0 or > 60 ||
            bitrateKbps is <= 0 or > 25000) throw new ArgumentOutOfRangeException(nameof(width));
        Width = width;
        Height = height;
        FramesPerSecond = framesPerSecond;
        BitrateKbps = bitrateKbps;
    }

    public int Width { get; }
    public int Height { get; }
    public int FramesPerSecond { get; }
    public int BitrateKbps { get; }

    public bool IsWithin(ScreenPublicationQuality ceiling)
    {
        return Width <= ceiling.Width && Height <= ceiling.Height &&
               FramesPerSecond <= ceiling.FramesPerSecond &&
               BitrateKbps <= ceiling.BitrateKbps;
    }
}
