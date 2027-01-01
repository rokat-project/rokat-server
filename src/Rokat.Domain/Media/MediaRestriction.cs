namespace Rokat.Domain.Media;

/// <summary>Stores a profile's room-scoped join or publication restriction until server expiry or explicit revocation.</summary>
public sealed class MediaRestriction
{
    private MediaRestriction()
    {
    }

    public MediaRestriction(Guid id, Guid userId, Guid channelId, bool denyJoin, MediaPublishSources deniedSources,
        DateTimeOffset? expiresAt, string? reason, DateTimeOffset now)
    {
        if (id == Guid.Empty || userId == Guid.Empty || channelId == Guid.Empty)
            throw new ArgumentException("Restriction identities are required.");
        Id = id;
        UserId = userId;
        ChannelId = channelId;
        Update(denyJoin, deniedSources, expiresAt, reason, now);
    }

    public Guid Id { get; private set; }
    public Guid UserId { get; private set; }
    public Guid ChannelId { get; private set; }
    public bool DenyJoin { get; private set; }
    public MediaPublishSources DeniedSources { get; private set; }
    public DateTimeOffset? ExpiresAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public string? Reason { get; private set; }
    public long Version { get; private set; }

    public bool IsActive(DateTimeOffset now)
    {
        return RevokedAt is null && (ExpiresAt is null || now < ExpiresAt);
    }

    private void Update(bool denyJoin, MediaPublishSources sources, DateTimeOffset? expiresAt, string? reason,
        DateTimeOffset now)
    {
        var expiry = CanonicalExpiry(expiresAt);
        const MediaPublishSources supported = MediaPublishSources.Microphone | MediaPublishSources.Camera |
                                              MediaPublishSources.Screen | MediaPublishSources.ScreenAudio;
        if (denyJoin ? sources != MediaPublishSources.None : sources == MediaPublishSources.None || (sources & ~supported) != 0)
            throw new ArgumentException("A restriction must deny either joining or publishing specific sources.");
        if (expiry <= now || reason?.Length > 512)
            throw new ArgumentException("Invalid restriction expiry or reason.");
        var nextVersion = checked(Version + 1);
        DenyJoin = denyJoin;
        DeniedSources = sources;
        ExpiresAt = expiry;
        Reason = reason?.Trim();
        RevokedAt = null;
        Version = nextVersion;
    }

    public void Revoke(DateTimeOffset now)
    {
        if (RevokedAt is not null) return;

        var nextVersion = checked(Version + 1);
        RevokedAt = now;
        Version = nextVersion;
    }

    /// <summary>Distinguishes a repeated accepted update from a concurrent change with different restriction effects.</summary>
    public MediaRestrictionChange UpdateExpected(long expectedVersion, bool denyJoin, MediaPublishSources sources,
        DateTimeOffset? expiresAt, string? reason, DateTimeOffset now)
    {
        var same = RevokedAt is null && DenyJoin == denyJoin && DeniedSources == sources &&
                   ExpiresAt == CanonicalExpiry(expiresAt) && Reason == reason?.Trim();
        if (same && expectedVersion < long.MaxValue && Version == expectedVersion + 1)
            return MediaRestrictionChange.Unchanged;
        if (Version != expectedVersion) return MediaRestrictionChange.Conflict;
        if (same) return MediaRestrictionChange.Unchanged;
        Update(denyJoin, sources, expiresAt, reason, now);
        return MediaRestrictionChange.Changed;
    }

    public MediaRestrictionChange RevokeExpected(long expectedVersion, DateTimeOffset now)
    {
        if (RevokedAt is not null && expectedVersion < long.MaxValue && Version == expectedVersion + 1)
            return MediaRestrictionChange.Unchanged;
        if (Version != expectedVersion) return MediaRestrictionChange.Conflict;
        if (RevokedAt is not null) return MediaRestrictionChange.Unchanged;
        Revoke(now);
        return MediaRestrictionChange.Changed;
    }

    // Moderation deadlines use UTC milliseconds, including equality on a later idempotent retry.
    private static DateTimeOffset? CanonicalExpiry(DateTimeOffset? value)
    {
        return value is { } instant
            ? DateTimeOffset.FromUnixTimeMilliseconds(instant.ToUnixTimeMilliseconds())
            : null;
    }
}

public enum MediaRestrictionChange
{
    Unchanged,
    Changed,
    Conflict
}
