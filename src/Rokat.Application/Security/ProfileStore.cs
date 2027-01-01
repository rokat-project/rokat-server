namespace Rokat.Application.Security;

public sealed record ProfileRecord(
    Guid UserId,
    string DisplayName,
    long AvatarVersion,
    bool HasAvatar,
    bool IsOnline,
    long BannerVersion = 0,
    bool HasBanner = false,
    string? AboutMe = null,
    string? CustomStatus = null,
    string? AccentColor = null,
    IReadOnlyList<ProfileLinkDto>? Links = null,
    ProfileCropDto? AvatarCrop = null,
    ProfileCropDto? BannerCrop = null,
    DateTimeOffset? JoinedAt = null,
    DateTimeOffset? LastSeenAt = null,
    long ProfileVersion = 0,
    PresenceStatus Presence = PresenceStatus.Offline,
    PresenceStatus SelectedPresence = PresenceStatus.Online,
    bool IsBot = false,
    long? DecorationExpiredVersion = null);

public sealed record AvatarContent(byte[] Data, string ContentType);

public sealed record ProfileUpdateData(
    string? DisplayName,
    byte[]? AvatarData,
    string? AvatarContentType,
    bool RemoveAvatar,
    byte[]? BannerData = null,
    string? BannerContentType = null,
    bool RemoveBanner = false,
    string? AboutMe = null,
    string? CustomStatus = null,
    string? AccentColor = null,
    IReadOnlyList<ProfileLinkDto>? Links = null,
    ProfileCropDto? AvatarCrop = null,
    ProfileCropDto? BannerCrop = null,
    long? ExpectedProfileVersion = null);

/// <summary>Describes a profile operation rejection that can be mapped to the protocol error code.</summary>
public sealed class ProfileException(string message, string code, Exception? innerException = null)
    : Exception(message, innerException)
{
    public string Code { get; } = code;
}

/// <summary>Reads and updates profiles for authenticated principals and maintains stored profile content.</summary>
public interface IProfileStore
{
    Task<ProfileRecord> ReadAsync(SessionPrincipal principal, CancellationToken cancellationToken = default);

    Task<ProfileRecord> UpdateAsync(SessionPrincipal principal, ProfileUpdateData update,
        CancellationToken cancellationToken = default);

    Task<AvatarContent> ReadAvatarAsync(SessionPrincipal principal, Guid userId, long version,
        CancellationToken cancellationToken = default);

    Task<AvatarContent> ReadBannerAsync(SessionPrincipal principal, Guid userId, long version,
        CancellationToken cancellationToken = default);

    Task<int> PurgeInactiveAsync(CancellationToken cancellationToken = default);
    Task PurgeOrphanFilesAsync(CancellationToken cancellationToken = default);
}
