namespace Rokat.Domain.Security;

/// <summary>Represents a local user profile stored by the server.</summary>
public sealed class User
{
    private User()
    {
    }

    public User(Guid id, string displayName)
    {
        if (id == Guid.Empty) throw new ArgumentException("User identity is required.", nameof(id));
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        if (displayName.Trim().Length > 128) throw new ArgumentOutOfRangeException(nameof(displayName));
        Id = id;
        DisplayName = displayName.Trim();
    }

    public Guid Id { get; private set; }
    public Guid? BotInstallationId { get; private init; }
    public bool IsBot => BotInstallationId.HasValue;
    public Guid? IncomingWebhookId { get; private init; }

    /// <summary>Creates the permanent author identity of an independently revocable incoming webhook.</summary>
    public static User CreateWebhook(Guid id, string displayName, Guid webhookId)
    {
        return webhookId == Guid.Empty
            ? throw new ArgumentException("Webhook identity is required.")
            : new User(id, displayName) { IncomingWebhookId = webhookId };
    }

    /// <summary>Creates the permanent author identity of one externally operated installation.</summary>
    public static User CreateBot(Guid id, string displayName, Guid installationId)
    {
        return installationId == Guid.Empty
            ? throw new ArgumentException("Installation identity is required.")
            : new User(id, displayName) { BotInstallationId = installationId };
    }

    public string DisplayName { get; private set; } = string.Empty;
    public bool IsAnonymized { get; private set; }
    public DateTimeOffset? LastSeenAt { get; private set; }
    public DateTimeOffset? LastVisibleSeenAt { get; private set; }
    public PresencePreference PresencePreference { get; private set; } = PresencePreference.Online;

    /// <summary>Changes the persistent presence preference without exposing invisible activity.</summary>
    public void SetPresence(PresencePreference preference)
    {
        if (!Enum.IsDefined(preference)) throw new ArgumentOutOfRangeException(nameof(preference));
        if (PresencePreference == preference) return;
        var nextVersion = checked(ProfileVersion + 1);
        PresencePreference = preference;
        ProfileVersion = nextVersion;
    }

    public long AvatarVersion { get; private set; }
    public string? AvatarStorageKey { get; private set; }
    public string? AvatarContentType { get; private set; }
    public long AvatarSize { get; private set; }
    public long BannerVersion { get; private set; }
    public string? BannerStorageKey { get; private set; }
    public string? BannerContentType { get; private set; }
    public long BannerSize { get; private set; }
    public long ProfileVersion { get; private set; }
    public string? AboutMe { get; private set; }
    public string? CustomStatus { get; private set; }
    public string? AccentColor { get; private set; }
    public string LinksJson { get; private set; } = "[]";
    public string? AvatarCropJson { get; private set; }
    public string? BannerCropJson { get; private set; }
    public DateTimeOffset? JoinedAt { get; private set; }
    /// <summary>Indicates that the first successful human connection source was recorded.</summary>
    public bool JoinedSourceRecorded { get; private set; }
    /// <summary>The tracked connection reference used on the first successful connection, if any.</summary>
    public Guid? JoinedConnectionLinkId { get; private set; }

    /// <summary>Validates a complete profile edit before applying any of its independently versioned fields.</summary>
    public void EditProfile(ProfileEdit edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (edit.DisplayName is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(edit.DisplayName);
            if (edit.DisplayName.Trim().Length > 128) throw new ArgumentOutOfRangeException(nameof(edit));
        }

        if (edit is { RemoveAvatar: true, Avatar: not null } or { RemoveBanner: true, Banner: not null })
            throw new ArgumentException("Image replacement and removal cannot be requested together.", nameof(edit));
        ValidateImage(edit.Avatar);
        ValidateImage(edit.Banner);
        ProfileDecoration.Validate(edit.AboutMe, edit.CustomStatus, edit.AccentColor, edit.LinksJson,
            edit.AvatarCropJson, edit.BannerCropJson);
        var avatarChanged = edit.RemoveAvatar || edit.Avatar is not null;
        var bannerChanged = edit.RemoveBanner || edit.Banner is not null;
        // All version arithmetic precedes mutation so a rejected compound edit cannot leave an earlier field changed.
        _ = checked(ProfileVersion + 1 + (edit.DisplayName is null ? 0 : 1) +
                    (avatarChanged ? 1 : 0) + (bannerChanged ? 1 : 0));
        if (avatarChanged) _ = checked(AvatarVersion + 1);
        if (bannerChanged) _ = checked(BannerVersion + 1);
        if (edit.DisplayName is not null) Rename(edit.DisplayName);
        if (edit.RemoveAvatar) ClearAvatar(AvatarVersion);
        else if (edit.Avatar is { } avatar)
            ReplaceAvatar(avatar.StorageKey, avatar.ContentType, avatar.Size, AvatarVersion);
        if (edit.RemoveBanner) ClearBanner();
        else if (edit.Banner is { } banner) ReplaceBanner(banner.StorageKey, banner.ContentType, banner.Size);
        ApplyDecoration(edit.AboutMe, edit.CustomStatus, edit.AccentColor, edit.LinksJson,
            edit.RemoveAvatar ? string.Empty : edit.AvatarCropJson,
            edit.RemoveBanner ? string.Empty : edit.BannerCropJson);
    }

    private static void ValidateImage(ProfileImageReplacement? image)
    {
        if (image is null) return;
        ArgumentException.ThrowIfNullOrWhiteSpace(image.StorageKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(image.ContentType);
        if (image.Size < 0) throw new ArgumentOutOfRangeException(nameof(image));
    }

    /// <summary>Records the profile's first successful server connection.</summary>
    public void RecordJoinedAt(DateTimeOffset joinedAt)
    {
        JoinedAt ??= joinedAt.ToUniversalTime();
    }

    /// <summary>Records the source of a new human profile's first successful connection exactly once.</summary>
    public void RecordJoinSource(Guid? connectionLinkId)
    {
        if (connectionLinkId == Guid.Empty)
            throw new ArgumentException("Connection link identity cannot be empty.", nameof(connectionLinkId));
        if (JoinedSourceRecorded) return;
        if (IsBot || IncomingWebhookId.HasValue || IsAnonymized)
            throw new InvalidOperationException("Only an active human profile can record a join source.");
        JoinedConnectionLinkId = connectionLinkId;
        JoinedSourceRecorded = true;
    }

    private void ApplyDecoration(string? aboutMe, string? customStatus, string? accentColor, string? linksJson,
        string? avatarCropJson, string? bannerCropJson)
    {
        var nextVersion = checked(ProfileVersion + 1);
        if (aboutMe is not null) AboutMe = EmptyToNull(aboutMe);
        if (customStatus is not null) CustomStatus = EmptyToNull(customStatus);
        if (accentColor is not null) AccentColor = EmptyToNull(accentColor);
        if (linksJson is not null) LinksJson = linksJson;
        if (avatarCropJson is not null) AvatarCropJson = EmptyToNull(avatarCropJson);
        if (bannerCropJson is not null) BannerCropJson = EmptyToNull(bannerCropJson);
        ProfileVersion = nextVersion;
    }

    /// <summary>Replaces the immutable banner and advances its cache identity.</summary>
    public void ReplaceBanner(string key, string contentType, long size)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        var nextBannerVersion = checked(BannerVersion + 1);
        var nextProfileVersion = checked(ProfileVersion + 1);
        BannerStorageKey = key;
        BannerContentType = contentType;
        BannerSize = size;
        BannerVersion = nextBannerVersion;
        ProfileVersion = nextProfileVersion;
    }

    /// <summary>Removes the banner and invalidates existing cached images.</summary>
    public void ClearBanner()
    {
        var nextBannerVersion = checked(BannerVersion + 1);
        var nextProfileVersion = checked(ProfileVersion + 1);
        BannerStorageKey = null;
        BannerContentType = null;
        BannerCropJson = null;
        BannerSize = 0;
        BannerVersion = nextBannerVersion;
        ProfileVersion = nextProfileVersion;
    }

    /// <summary>Erases decoration without changing membership dates, roles or historical authorship.</summary>
    public void ClearDecoration()
    {
        _ = checked(AvatarVersion + 1);
        _ = checked(BannerVersion + 1);
        _ = checked(ProfileVersion + 3);
        ClearAvatar(AvatarVersion);
        ClearBanner();
        AboutMe = null;
        CustomStatus = null;
        AccentColor = null;
        LinksJson = "[]";
        AvatarCropJson = null;
        BannerCropJson = null;
        ProfileVersion = checked(ProfileVersion + 1);
    }

    private static string? EmptyToNull(string value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>Erases profile metadata while retaining an anonymous author identity for existing shared history.</summary>
    public void ForgetProfile()
    {
        if (IsBot) throw new InvalidOperationException("Bot authorship is retained by its installation.");
        ClearDecoration();
        IsAnonymized = true;
        DisplayName = "Удалённый пользователь";
        LastSeenAt = null;
        LastVisibleSeenAt = null;
        JoinedAt = null;
        JoinedSourceRecorded = false;
        JoinedConnectionLinkId = null;
    }

    /// <summary>Changes the public display name of this local profile.</summary>
    public void Rename(string displayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        var normalized = displayName.Trim();
        if (normalized.Length > 128) throw new ArgumentOutOfRangeException(nameof(displayName));
        var nextVersion = checked(ProfileVersion + 1);
        DisplayName = normalized;
        ProfileVersion = nextVersion;
    }

    /// <summary>Replaces an avatar only against the currently observed profile version.</summary>
    public void ReplaceAvatar(string storageKey, string contentType, long size, long expectedVersion)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentType);
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        if (expectedVersion != AvatarVersion)
            throw new InvalidOperationException("The profile avatar changed while it was being edited.");
        var nextAvatarVersion = checked(expectedVersion + 1);
        var nextProfileVersion = checked(ProfileVersion + 1);
        AvatarStorageKey = storageKey;
        AvatarContentType = contentType;
        AvatarSize = size;
        AvatarVersion = nextAvatarVersion;
        ProfileVersion = nextProfileVersion;
    }

    /// <summary>Removes the avatar while preserving the local profile and advancing its version.</summary>
    public void ClearAvatar(long expectedVersion)
    {
        if (expectedVersion != AvatarVersion)
            throw new InvalidOperationException("The profile avatar changed while it was being edited.");
        var nextAvatarVersion = checked(expectedVersion + 1);
        var nextProfileVersion = checked(ProfileVersion + 1);
        AvatarStorageKey = null;
        AvatarContentType = null;
        AvatarSize = 0;
        AvatarVersion = nextAvatarVersion;
        AvatarCropJson = null;
        ProfileVersion = nextProfileVersion;
    }

    /// <summary>Records a successful session observation without replacing newer profile activity.</summary>
    public void RecordActivity(DateTimeOffset observedAt)
    {
        var utc = observedAt.ToUniversalTime();
        if (LastSeenAt is null || utc > LastSeenAt)
            LastSeenAt = utc;
        if (PresencePreference != PresencePreference.Invisible &&
            (LastVisibleSeenAt is null || utc > LastVisibleSeenAt))
            LastVisibleSeenAt = utc;
    }
}
