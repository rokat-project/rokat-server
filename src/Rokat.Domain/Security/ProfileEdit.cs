namespace Rokat.Domain.Security;

public sealed record ProfileImageReplacement(string StorageKey, string ContentType, long Size);

public sealed record ProfileEdit(
    string? DisplayName,
    bool RemoveAvatar,
    ProfileImageReplacement? Avatar,
    bool RemoveBanner,
    ProfileImageReplacement? Banner,
    string? AboutMe,
    string? CustomStatus,
    string? AccentColor,
    string? LinksJson,
    string? AvatarCropJson,
    string? BannerCropJson);
