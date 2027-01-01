namespace Rokat.Application.Operations;

public sealed record ServerAppearanceRecord(
    long Version,
    string LightAccentColor,
    string DarkAccentColor,
    string? Description,
    string? Rules = null,
    bool HasBanner = false,
    ProfileCropDto? BannerCrop = null,
    bool HasCover = false,
    ProfileCropDto? CoverCrop = null,
    string? CoverColor = null);

public sealed record PublishServerAppearanceCommand(
    Guid RequestId,
    long ExpectedVersion,
    string LightAccentColor,
    string DarkAccentColor,
    string? Description,
    string? Rules = null,
    byte[]? BannerContent = null,
    bool RemoveBanner = false,
    ProfileCropDto? BannerCrop = null,
    byte[]? CoverContent = null,
    bool RemoveCover = false,
    ProfileCropDto? CoverCrop = null,
    string? CoverColor = null);

public sealed record ServerCoverMedia(byte[] Content, string ContentType);

/// <summary>Reads public server decoration and persists a complete administrator publication atomically.</summary>
public interface IServerAppearanceStore
{
    Task<ServerAppearanceRecord> ReadAsync(CancellationToken cancellationToken = default);
    Task<ServerCoverMedia?> ReadBannerAsync(CancellationToken cancellationToken = default);
    Task<ServerBannerSourceDto?> ReadBannerSourceAsync(CancellationToken cancellationToken = default);
    Task<ServerCoverMedia?> ReadCoverAsync(CancellationToken cancellationToken = default);
    Task<ServerCoverSourceDto?> ReadCoverSourceAsync(CancellationToken cancellationToken = default);

    Task<ServerAppearanceRecord> PublishAsync(Guid adminSessionId, PublishServerAppearanceCommand command,
        CancellationToken cancellationToken = default);
}
