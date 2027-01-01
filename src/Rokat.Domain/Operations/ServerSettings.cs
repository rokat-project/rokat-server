namespace Rokat.Domain.Operations;

/// <summary>Stores singleton server identity, connection settings, start channel and published decoration.</summary>
public sealed class ServerSettings
{
    private static readonly System.Buffers.SearchValues<char> HexDigits = System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");
    public const int MaximumNameLength = 48;
    private const int MaximumDescriptionLength = 1024;
    private const int MaximumRulesLength = 4096;

    private ServerSettings()
    {
    }

    public ServerSettings(Guid instanceId, string name)
    {
        if (instanceId == Guid.Empty)
            throw new ArgumentException("A server instance must have an identity.", nameof(instanceId));
        ValidateName(name);
        InstanceId = instanceId;
        Name = name;
    }

    public int Id { get; private set; } = 1;
    public Guid InstanceId { get; private set; }
    public string TransportIdentityKey { get; private set; } = string.Empty;

    /// <summary>Commits the public signing key when this instance is first created.</summary>
    public void BindTransportIdentity(string publicKey)
    {
        if (TransportIdentityKey.Length != 0 || publicKey is not { Length: 124 })
            throw new InvalidOperationException("Invalid or already assigned transport identity.");
        TransportIdentityKey = publicKey;
    }

    public Guid? CreatorUserId { get; private set; }

    /// <summary>Indicates that the creator has published the initial server configuration.</summary>
    public bool SetupCompleted { get; private set; } = true;

    /// <summary>Stores the creator's current onboarding draft as private server state.</summary>
    public string? SetupDraftJson { get; private set; }

    /// <summary>Tracks draft edits and rejects writes from stale clients.</summary>
    public long SetupDraftRevision { get; private set; }

    /// <summary>Stores an icon uploaded while the server is awaiting initial setup.</summary>
    public byte[]? SetupIconImage { get; private set; }

    public string? SetupIconContentType { get; private set; }

    /// <summary>Stores a banner uploaded while the server is awaiting initial setup.</summary>
    public byte[]? SetupBannerImage { get; private set; }

    public string? SetupBannerContentType { get; private set; }

    /// <summary>Stores only the hash of a proposed shared password until setup is completed.</summary>
    public string? SetupPasswordHash { get; private set; }

    public string? BootstrapPasswordHash { get; private set; }

    /// <summary>Protects the unclaimed server until its first successful profile connection commits.</summary>
    public void InitializeBootstrapPassword(string hash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hash);
        if (CreatorUserId.HasValue || BootstrapPasswordHash is not null)
            throw new InvalidOperationException("Initial setup is already initialized or completed.");
        SetupCompleted = false;
        BootstrapPasswordHash = hash;
    }

    /// <summary>Assigns the first connected profile and permanently consumes the setup password.</summary>
    public bool ClaimCreator(Guid userId)
    {
        if (userId == Guid.Empty) throw new ArgumentException("A creator profile is required.", nameof(userId));
        if (CreatorUserId.HasValue) return false;
        CreatorUserId = userId;
        if (BootstrapPasswordHash is null) return true;

        BootstrapPasswordHash = null;
        PasswordVersion = checked(PasswordVersion + 1);

        return true;
    }

    /// <summary>Reassigns ownership during explicit offline recovery without reopening initial setup.</summary>
    public void RecoverCreator(Guid userId)
    {
        if (userId == Guid.Empty) throw new ArgumentException("A creator profile is required.", nameof(userId));
        CreatorUserId = userId;
        BootstrapPasswordHash = null;
    }

    public string Name { get; private set; } = string.Empty;
    public string? ServerPasswordHash { get; private set; }
    public long PasswordVersion { get; private set; } = 1;
    public int? MessageRetentionDays { get; private set; }
    public int? UserRetentionDays { get; private set; }
    public int AvatarRetentionDays { get; private set; }
    public int LogRetentionDays { get; private set; } = 30;
    public int ServiceRetentionDays { get; private set; } = 1;
    public int MinimumFreeDiskPercent { get; private set; } = 10;
    public int DeviceHistoryRetentionDays { get; private set; } = 90;
    public bool? MetricsCollectionEnabled { get; private set; }

    public void SetDataStorageSettings(DataStoragePolicy policy)
    {
        MessageRetentionDays = policy.MessageDays;
        UserRetentionDays = policy.UserDays;
        AvatarRetentionDays = policy.AvatarDays;
        LogRetentionDays = policy.LogDays;
        ServiceRetentionDays = policy.ServiceDays;
        MinimumFreeDiskPercent = policy.MinimumFreeDiskPercent;
        DeviceHistoryRetentionDays = policy.DeviceHistoryDays;
    }

    /// <summary>Persists the administrator's collection preference independently of host configuration defaults.</summary>
    public void SetMetricsCollectionEnabled(bool enabled)
    {
        MetricsCollectionEnabled = enabled;
    }

    public Guid? StartTextChannelId { get; private set; }
    public string? AppearanceDescription { get; private set; }
    public string? ServerRules { get; private set; }
    private byte[]? _bannerImage;

    public byte[]? BannerImage
    {
        get => _bannerImage?.ToArray();
        private set => _bannerImage = value?.ToArray();
    }

    public string BannerContentType { get; private set; } = "image/jpeg";

    public double BannerCropX { get; private set; } = .5;
    public double BannerCropY { get; private set; } = .5;
    public double BannerCropScale { get; private set; } = 1;
    private byte[]? _coverImage;

    public byte[]? CoverImage
    {
        get => _coverImage?.ToArray();
        private set => _coverImage = value?.ToArray();
    }

    public string? CoverContentType { get; private set; }
    public string? CoverColor { get; private set; }
    public double CoverCropX { get; private set; } = .5;
    public double CoverCropY { get; private set; } = .5;
    public double CoverCropScale { get; private set; } = 1;
    public string LightAccentColor { get; private set; } = "#8E472C";
    public string DarkAccentColor { get; private set; } = "#6DA8D8";
    public long AppearanceVersion { get; private set; } = 1;
    public int MaximumScreenSharePreset { get; private set; } = 5;
    public int MaximumMicrophoneBitrateKbps { get; private set; } = 256;
    public long MediaQualityVersion { get; private set; } = 1;
    public Guid? AfkChannelId { get; private set; }
    public string AfkName { get; private set; } = "АФК";
    public int AfkTimeoutMinutes { get; private set; } = 15;
    public long AfkVersion { get; private set; } = 1;

    /// <summary>Revision shared by the live server limits and bot timezone settings.</summary>
    public long RuntimeSettingsVersion { get; private set; } = 1;
    public int MaximumVoiceParticipantsPerRoom { get; private set; } = 16;
    public int MaximumActiveVoiceRooms { get; private set; } = 128;
    public int MaximumActiveVoicePeers { get; private set; } = 512;
    public int MaximumActiveForumTopics { get; private set; } = 1000;
    public string DefaultBotTimeZone { get; private set; } = "UTC";

    /// <summary>Applies a complete runtime policy and advances its optimistic concurrency version.</summary>
    public void SetRuntimeSettings(int maximumVoiceParticipantsPerRoom, int maximumActiveVoiceRooms,
        int maximumActiveVoicePeers, int maximumActiveForumTopics, string defaultBotTimeZone)
    {
        if (maximumVoiceParticipantsPerRoom is < 2 or > 32 || maximumActiveVoiceRooms is < 1 or > 4096 ||
            maximumActiveVoicePeers is < 1 or > 4096 || maximumActiveForumTopics is < 1 or > 100_000)
            throw new ArgumentOutOfRangeException(nameof(maximumVoiceParticipantsPerRoom));
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultBotTimeZone);
        if (defaultBotTimeZone.Length > 128) throw new ArgumentOutOfRangeException(nameof(defaultBotTimeZone));
        _ = TimeZoneInfo.FindSystemTimeZoneById(defaultBotTimeZone);
        if (MaximumVoiceParticipantsPerRoom == maximumVoiceParticipantsPerRoom &&
            MaximumActiveVoiceRooms == maximumActiveVoiceRooms && MaximumActiveVoicePeers == maximumActiveVoicePeers &&
            MaximumActiveForumTopics == maximumActiveForumTopics &&
            string.Equals(DefaultBotTimeZone, defaultBotTimeZone, StringComparison.Ordinal)) return;

        RuntimeSettingsVersion = checked(RuntimeSettingsVersion + 1);
        MaximumVoiceParticipantsPerRoom = maximumVoiceParticipantsPerRoom;
        MaximumActiveVoiceRooms = maximumActiveVoiceRooms;
        MaximumActiveVoicePeers = maximumActiveVoicePeers;
        MaximumActiveForumTopics = maximumActiveForumTopics;
        DefaultBotTimeZone = defaultBotTimeZone;
    }

    /// <summary>Stores the opt-in silent room and the inactivity threshold evaluated by clients.</summary>
    public void SetAfk(Guid? channelId, string name, int timeoutMinutes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 128 || channelId == Guid.Empty || timeoutMinutes <= 0)
            throw new ArgumentOutOfRangeException(nameof(timeoutMinutes));
        var nextVersion = checked(AfkVersion + 1);
        AfkChannelId = channelId;
        AfkName = name.Trim();
        AfkTimeoutMinutes = timeoutMinutes;
        AfkVersion = nextVersion;
    }

    /// <summary>Persists the single screen preset ceiling and microphone ceiling independently of decoration and passwords.</summary>
    public void SetMediaQuality(int maximumScreenSharePreset, int maximumMicrophoneBitrateKbps)
    {
        if (maximumScreenSharePreset is < 0 or > 5 ||
            maximumMicrophoneBitrateKbps is not (32 or 64 or 96 or 128 or 192 or 256))
            throw new ArgumentOutOfRangeException(nameof(maximumScreenSharePreset));
        if (MaximumScreenSharePreset == maximumScreenSharePreset &&
            MaximumMicrophoneBitrateKbps == maximumMicrophoneBitrateKbps) return;
        var nextVersion = checked(MediaQualityVersion + 1);
        MaximumScreenSharePreset = maximumScreenSharePreset;
        MaximumMicrophoneBitrateKbps = maximumMicrophoneBitrateKbps;
        MediaQualityVersion = nextVersion;
    }

    public void SetPasswordHash(string? hash)
    {
        if (hash is not null) ArgumentException.ThrowIfNullOrWhiteSpace(hash);
        if (ServerPasswordHash == hash) return;
        var nextVersion = checked(PasswordVersion + 1);
        ServerPasswordHash = hash;
        PasswordVersion = nextVersion;
    }

    public void Rename(string name)
    {
        ValidateName(name);
        Name = name;
    }

    /// <summary>Replaces the private setup draft after checking its expected revision.</summary>
    public void SaveSetupDraft(long expectedRevision, string draftJson, bool requirePassword, string? passwordHash)
    {
        ArgumentNullException.ThrowIfNull(draftJson);
        var nextRevision = NextSetupDraftRevision(expectedRevision);
        SetupDraftJson = draftJson;
        SetupPasswordHash = requirePassword ? passwordHash ?? SetupPasswordHash : null;
        SetupDraftRevision = nextRevision;
    }

    /// <summary>Persists the initial proposed configuration without requiring it to be complete yet.</summary>
    public void InitializeSetupDraft(string draftJson)
    {
        if (SetupCompleted || !CreatorUserId.HasValue || SetupDraftJson is not null)
            throw new InvalidOperationException("Server setup draft is already initialized or unavailable.");
        SetupDraftJson = draftJson;
        SetupDraftRevision = checked(SetupDraftRevision + 1);
    }

    /// <summary>Replaces one draft image after checking its expected revision.</summary>
    public void SetSetupImage(long expectedRevision, bool icon, byte[]? image, string? contentType,
        string updatedDraftJson)
    {
        var nextRevision = NextSetupDraftRevision(expectedRevision);
        if (icon)
        {
            SetupIconImage = image?.ToArray();
            SetupIconContentType = image is null ? null : contentType;
        }
        else
        {
            SetupBannerImage = image?.ToArray();
            SetupBannerContentType = image is null ? null : contentType;
        }

        SetupDraftJson = updatedDraftJson;
        SetupDraftRevision = nextRevision;
    }

    /// <summary>Updates one image's framing as one revisioned draft mutation.</summary>
    public void SaveSetupCrop(long expectedRevision, string draftJson)
    {
        ArgumentNullException.ThrowIfNull(draftJson);
        var nextRevision = NextSetupDraftRevision(expectedRevision);
        SetupDraftJson = draftJson;
        SetupDraftRevision = nextRevision;
    }

    private long NextSetupDraftRevision(long expectedRevision)
    {
        if (SetupCompleted || !CreatorUserId.HasValue)
            throw new InvalidOperationException("Server setup is unavailable.");
        if (expectedRevision != SetupDraftRevision)
            throw new InvalidOperationException("Server setup draft changed.");
        return checked(expectedRevision + 1);
    }

    /// <summary>Applies the validated public setup appearance, name and shared password atomically.</summary>
    public void PublishSetupAppearance(string name, string? passwordHash, byte[]? icon,
        string? iconContentType, ServerBannerSource? iconSource, byte[]? banner, ServerCoverSource? bannerSource)
    {
        if (SetupCompleted) throw new InvalidOperationException("Server setup is already complete.");
        if (icon is { Length: 0 or > 8388608 } ||
            (icon is not null && iconSource is null && iconContentType is not
                ("image/png" or "image/jpeg" or "image/webp" or "image/gif")))
            throw new ArgumentException("Invalid server icon.", nameof(icon));
        Rename(name);
        SetPasswordHash(passwordHash);
        PublishAppearance(LightAccentColor, DarkAccentColor, AppearanceDescription, ServerRules,
            iconSource is null ? null : icon, bannerSource: iconSource,
            coverImage: banner, coverSource: bannerSource, coverColor: CoverColor);
        if (icon is not null && iconSource is null)
        {
            BannerImage = icon;
            BannerContentType = iconContentType!;
            BannerCropX = BannerCropY = .5;
            BannerCropScale = 1;
        }

        SetupIconImage = null;
        SetupIconContentType = null;
        SetupBannerImage = null;
        SetupBannerContentType = null;
    }

    /// <summary>Marks the initial setup complete after its configuration has been committed.</summary>
    public void CompleteSetup(long expectedRevision)
    {
        if (SetupCompleted) return;
        if (!CreatorUserId.HasValue || expectedRevision != SetupDraftRevision)
            throw new InvalidOperationException("Server setup draft changed.");
        SetupCompleted = true;
        SetupDraftJson = null;
        SetupPasswordHash = null;
        SetupDraftRevision = checked(SetupDraftRevision + 1);
    }

    public void SetStartTextChannel(Guid? channelId)
    {
        if (channelId == Guid.Empty)
            throw new ArgumentException("A start channel identity is required.", nameof(channelId));
        StartTextChannelId = channelId;
    }

    /// <summary>Validates the complete decoration before replacing it and advancing its publication version.</summary>
    public void PublishAppearance(string lightAccentColor, string darkAccentColor, string? description,
        string? rules = null, byte[]? bannerImage = null, bool removeBanner = false,
        ServerBannerSource? bannerSource = null, byte[]? coverImage = null, bool removeCover = false,
        ServerCoverSource? coverSource = null, string? coverColor = null)
    {
        var light = NormalizeAccentColor(lightAccentColor);
        var dark = NormalizeAccentColor(darkAccentColor);
        var normalizedCoverColor =
            string.IsNullOrWhiteSpace(coverColor) ? null : NormalizeAccentColor(coverColor.Trim());
        var normalizedDescription = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (normalizedDescription?.Length > MaximumDescriptionLength)
            throw new ArgumentOutOfRangeException(nameof(description),
                $"A server description cannot exceed {MaximumDescriptionLength} characters.");
        var normalizedRules = string.IsNullOrWhiteSpace(rules) ? null : rules.Trim();
        if (normalizedRules?.Length > MaximumRulesLength)
            throw new ArgumentOutOfRangeException(nameof(rules),
                $"Server rules cannot exceed {MaximumRulesLength} characters.");
        if (bannerImage is { Length: 0 or > 2097152 } || (removeBanner && bannerImage is not null))
            throw new ArgumentException("Invalid server banner.", nameof(bannerImage));
        if (bannerImage is not null && (bannerSource is null || bannerSource.Content.Length is 0 or > 8388608 ||
                                        bannerSource.PublishedContentType is not ("image/jpeg" or "image/webp") ||
                                        !double.IsFinite(bannerSource.X) || bannerSource.X is < 0 or > 1 ||
                                        !double.IsFinite(bannerSource.Y) || bannerSource.Y is < 0 or > 1 ||
                                        !double.IsFinite(bannerSource.Scale) || bannerSource.Scale is < 1 or > 8))
            throw new ArgumentException("Invalid server banner source or crop.", nameof(bannerSource));
        if (coverImage is { Length: 0 or > 8388608 } || (removeCover && coverImage is not null))
            throw new ArgumentException("Invalid server cover.", nameof(coverImage));
        if (coverImage is not null && (coverSource is null || coverSource.Content.Length is 0 or > 8388608 ||
                                       coverSource.ContentType is not ("image/png" or "image/gif" or "image/webp") ||
                                       !double.IsFinite(coverSource.X) || coverSource.X is < 0 or > 1 ||
                                       !double.IsFinite(coverSource.Y) || coverSource.Y is < 0 or > 1 ||
                                       !double.IsFinite(coverSource.Scale) || coverSource.Scale is < 1 or > 8))
            throw new ArgumentException("Invalid server cover source or crop.", nameof(coverSource));
        var nextVersion = checked(AppearanceVersion + 1);

        LightAccentColor = light;
        DarkAccentColor = dark;
        CoverColor = normalizedCoverColor;
        AppearanceDescription = normalizedDescription;
        ServerRules = normalizedRules;
        if (removeBanner)
        {
            BannerImage = null;
            BannerContentType = "image/jpeg";
            BannerCropX = BannerCropY = .5;
            BannerCropScale = 1;
        }
        else if (bannerImage is not null && bannerSource is not null)
        {
            BannerImage = bannerImage;
            BannerContentType = bannerSource.PublishedContentType;
            BannerCropX = bannerSource.X;
            BannerCropY = bannerSource.Y;
            BannerCropScale = bannerSource.Scale;
        }

        if (removeCover)
        {
            CoverImage = null;
            CoverContentType = null;
            CoverCropX = CoverCropY = .5;
            CoverCropScale = 1;
        }
        else if (coverImage is not null && coverSource is not null)
        {
            CoverImage = coverImage;
            CoverContentType = coverSource.ContentType;
            CoverCropX = coverSource.X;
            CoverCropY = coverSource.Y;
            CoverCropScale = coverSource.Scale;
        }

        AppearanceVersion = nextVersion;
    }

    private static string NormalizeAccentColor(string color)
    {
        if (color is not { Length: 7 } || !color.StartsWith('#') || color.AsSpan(1).ContainsAnyExcept(HexDigits))
            throw new ArgumentException("An accent color must use #RRGGBB.", nameof(color));
        return color.ToUpperInvariant();
    }

    /// <summary>Checks a proposed name before initialization can publish any private material.</summary>
    public static void ValidateName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > MaximumNameLength)
            throw new ArgumentOutOfRangeException(nameof(name),
                $"A server name cannot exceed {MaximumNameLength} characters.");
    }
}
