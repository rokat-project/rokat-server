using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Rokat.Application.Security;
using Rokat.Infrastructure.Persistence;
using Rokat.Server.Realtime;

namespace Rokat.Server.Security;

/// <summary>Serves authenticated partial profile updates and profile image reads.</summary>
public static class ProfileEndpoints
{
    private const int MaximumUpdateBodyBytes =
        AvatarConstants.MaximumUploadBytes + ProfileConstants.MaximumBannerUploadBytes + 64 * 1024;

    public static void MapProfileEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(ProtocolConstants.ProfilePath, ReadAsync);
        endpoints.MapPut(ProtocolConstants.ProfilePath, UpdateAsync);
        // The durable profile secret proves ownership even after the access session has expired.
        endpoints.MapPost(ProtocolConstants.DeleteProfilePath, DeleteAsync).AllowAnonymous();
        endpoints.MapGet(ProtocolConstants.UserAvatarPath, AvatarAsync);
        endpoints.MapGet(ProtocolConstants.UserBannerPath, BannerAsync);
        endpoints.MapGet("/api/v1/profiles/me/device-notifications", ReadDeviceNotificationModeAsync);
        endpoints.MapPut("/api/v1/profiles/me/device-notifications", UpdateDeviceNotificationModeAsync);
        endpoints.MapProfileSyncEndpoints();
    }

    private static async Task<IResult> ReadDeviceNotificationModeAsync(HttpContext context, ProfileSyncStore settings,
        CancellationToken cancellationToken)
    {
        var principal = RequireDevicePrincipal(context);
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(await settings.GetDeviceNotificationModeAsync(principal.UserId, principal.DeviceId!.Value,
            cancellationToken));
    }

    private static async Task<IResult> UpdateDeviceNotificationModeAsync(HttpContext context,
        UpdateDeviceNotificationModeRequest request, RealtimeConnectionRegistry realtime, ProfileSyncStore settings,
        RokatDbContext database, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(request.Mode)) throw new ArgumentException("The device notification mode is invalid.");
        var principal = RequireDevicePrincipal(context);
        context.Response.Headers.CacheControl = "no-store";
        var saved = await settings.SetDeviceNotificationModeAsync(principal, request.Mode, cancellationToken,
            request.TargetDeviceId);
        await realtime.NotifyDeviceRoutingAsync(principal.UserId, database, clock.GetUtcNow(), settingsChanged: true);
        return Results.Ok(saved);
    }

    private static SessionPrincipal RequireDevicePrincipal(HttpContext context)
    {
        var principal = RokatAccessAuthenticationHandler.RequirePrincipal(context);
        if (principal.IsBot || principal.DeviceId is null)
            throw new ConnectionSecurityException("A registered device session is required.",
                ApiErrorCodes.Forbidden);
        return principal;
    }

    private static async Task<IResult> DeleteAsync(HttpContext context, ProfileRemovalService profiles,
        CancellationToken cancellationToken)
    {
        var request = await context.Request.ReadFromJsonAsync<DeleteProfileRequest>(cancellationToken);
        if (request is null) throw new ArgumentException("RequestId is required.");
        ApiRequestReader.RequireRequestId(context, request.RequestId);
        await profiles.RemoveAsync(request.InstanceId, request.ProfileSecret, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> ReadAsync(HttpContext context, IProfileStore profiles,
        CancellationToken cancellationToken)
    {
        return Results.Ok(ToContract(
            await profiles.ReadAsync(RokatAccessAuthenticationHandler.RequirePrincipal(context),
                cancellationToken)));
    }

    private static async Task<IResult> UpdateAsync(HttpContext context, IProfileStore profiles,
        CancellationToken cancellationToken)
    {
        if (!context.Request.HasFormContentType)
            throw new ArgumentException("A multipart profile update is required.");
        if (context.Request.ContentLength is > MaximumUpdateBodyBytes)
            throw new ProfileException("The profile update is too large.", ApiErrorCodes.AvatarTooLarge);
        using var processing = await ProfileImageProcessingGate.EnterUpdateAsync(cancellationToken);
        var update = await ReadUpdateAsync(context.Request, cancellationToken);
        ApiProblemResults.SetRequestId(context, update.RequestId);
        return Results.Ok(ToContract(await profiles.UpdateAsync(
            RokatAccessAuthenticationHandler.RequirePrincipal(context), update.Data, cancellationToken)));
    }

    private static Task<IResult> AvatarAsync(Guid userId, long version, HttpContext context,
        IProfileStore profiles, CancellationToken cancellationToken)
    {
        return ReadProfileImageAsync(userId, version, context, profiles.ReadAvatarAsync, cancellationToken);
    }

    private static Task<IResult> BannerAsync(Guid userId, long version, HttpContext context,
        IProfileStore profiles, CancellationToken cancellationToken)
    {
        return ReadProfileImageAsync(userId, version, context, profiles.ReadBannerAsync, cancellationToken);
    }

    private static async Task<IResult> ReadProfileImageAsync(Guid userId, long version, HttpContext context,
        Func<SessionPrincipal, Guid, long, CancellationToken, Task<AvatarContent>> read,
        CancellationToken cancellationToken)
    {
        var image = await read(RokatAccessAuthenticationHandler.RequirePrincipal(context), userId, version,
            cancellationToken);
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Bytes(image.Data, image.ContentType);
    }

    private static ProfileDto ToContract(ProfileRecord profile)
    {
        return new ProfileDto(profile.UserId, profile.DisplayName,
            profile.AvatarVersion, profile.HasAvatar, profile.IsOnline, profile.BannerVersion, profile.HasBanner,
            profile.AboutMe, profile.CustomStatus, profile.AccentColor, profile.Links, profile.AvatarCrop,
            profile.BannerCrop,
            profile.JoinedAt, profile.LastSeenAt, profile.ProfileVersion, profile.Presence, profile.SelectedPresence,
            profile.IsBot, profile.DecorationExpiredVersion);
    }

    private static async Task<ParsedProfileUpdate> ReadUpdateAsync(HttpRequest request,
        CancellationToken cancellationToken)
    {
        var form = await request.ReadFormAsync(new FormOptions
        {
            MultipartBodyLengthLimit = MaximumUpdateBodyBytes,
            ValueLengthLimit = 16 * 1024,
            MemoryBufferThreshold = 64 * 1024
        }, cancellationToken);
        if (!Guid.TryParse(form["requestId"].ToString(), out var requestId) || requestId == Guid.Empty)
            throw new ArgumentException("A request identity is required.");
        long? expectedVersion = null;
        if (form.TryGetValue("expectedProfileVersion", out var versionField))
        {
            if (!long.TryParse(versionField.ToString(), NumberStyles.None, CultureInfo.InvariantCulture,
                    out var version) || version < 0)
                throw new ArgumentException("The expected profile version is invalid.");
            expectedVersion = version;
        }
        var hasDisplayName = form.TryGetValue("displayName", out var displayNameValue);
        var displayName = hasDisplayName ? displayNameValue.ToString() : null;
        if (hasDisplayName && (string.IsNullOrWhiteSpace(displayName) || displayName.Trim().Length > 128))
            throw new ArgumentException("The display name is invalid.");
        var removeAvatar = false;
        if (form.TryGetValue("removeAvatar", out var removeAvatarValue) &&
            !bool.TryParse(removeAvatarValue.ToString(), out removeAvatar))
            throw new ArgumentException("The avatar removal flag is invalid.");
        var removeBanner = false;
        if (form.TryGetValue("removeBanner", out var removeBannerValue) &&
            !bool.TryParse(removeBannerValue.ToString(), out removeBanner))
            throw new ArgumentException("The banner removal flag is invalid.");
        var files = form.Files.GetFiles("avatar");
        if (files.Count > 1) throw new ArgumentException("Only one avatar may be uploaded.");
        var file = files.SingleOrDefault();
        var banners = form.Files.GetFiles("banner");
        if (banners.Count > 1 || form.Files.Any(x => x.Name is not ("avatar" or "banner")))
            throw new ArgumentException("Only one avatar and one banner may be uploaded.");
        var banner = banners.SingleOrDefault();
        if (file is not null && removeAvatar)
            throw new ArgumentException("Avatar upload and removal cannot be combined.");
        if (banner is not null && removeBanner)
            throw new ArgumentException("Banner upload and removal cannot be combined.");
        var about = Field("aboutMe");
        var status = Field("customStatus");
        var accent = Field("accentColor");
        var links = Parse<ProfileLinkDto[]>("links");
        var avatarCrop = Parse<ProfileCropDto>("avatarCrop");
        var bannerCrop = Parse<ProfileCropDto>("bannerCrop");
        if (!hasDisplayName && file is null && !removeAvatar && banner is null && !removeBanner &&
            about is null && status is null && accent is null && links is null && avatarCrop is null &&
            bannerCrop is null)
            throw new ArgumentException("At least one profile field must be provided.");
        var avatar = file is null
            ? null
            : await ReadImageAsync(file, AvatarConstants.MaximumUploadBytes, cancellationToken);
        var bannerData = banner is null
            ? null
            : await ReadImageAsync(banner, ProfileConstants.MaximumBannerUploadBytes, cancellationToken);
        return new ParsedProfileUpdate(requestId, new ProfileUpdateData(displayName, avatar, file?.ContentType,
            removeAvatar,
            bannerData, banner?.ContentType, removeBanner, about, status, accent, links, avatarCrop, bannerCrop,
            expectedVersion));

        string? Field(string name)
        {
            return form.TryGetValue(name, out var value) ? value.ToString() : null;
        }

        T? Parse<T>(string name) where T : class
        {
            if (!form.TryGetValue(name, out var value)) return null;
            try
            {
                return JsonSerializer.Deserialize<T>(value.ToString(), JsonSerializerOptions.Web) ??
                       throw new ArgumentException($"{name} cannot be null.");
            }
            catch (JsonException)
            {
                throw new ArgumentException($"{name} contains invalid JSON.");
            }
        }
    }

    private static async Task<byte[]> ReadImageAsync(IFormFile file, int maximumBytes,
        CancellationToken cancellationToken)
    {
        var length = file.Length;
        var byteCount = length > 0 && length <= maximumBytes
            ? checked((int)length)
            : throw new ProfileException("The avatar exceeds the upload limit.", ApiErrorCodes.AvatarTooLarge);
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = new byte[byteCount];
        await using var source = file.OpenReadStream();
        try
        {
            await source.ReadExactlyAsync(bytes, cancellationToken);
        }
        catch (EndOfStreamException)
        {
            throw new ProfileException("The profile image length is invalid.", ApiErrorCodes.AvatarTypeUnsupported);
        }

        return await source.ReadAsync(new byte[1], cancellationToken) != 0
            ? throw new ProfileException("The profile image length is invalid.", ApiErrorCodes.AvatarTypeUnsupported)
            : bytes;
    }

    private sealed record ParsedProfileUpdate(Guid RequestId, ProfileUpdateData Data);
}
