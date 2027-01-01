using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Network;
using Rokat.Application.Operations;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Domain.Operations;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Network;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;
using SkiaSharp;

namespace Rokat.Infrastructure.Operations;

/// <summary>Persists creator-only server setup drafts and commits the initial server configuration atomically.</summary>
public sealed class SqliteServerSetupStore(RokatDbContext database, ISecretHasher hasher,
    ServerSetupTiming? timing = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<ServerSetupDraftDto> ReadDraftAsync(Guid creatorId, CancellationToken cancellationToken,
        SessionPrincipal? actor = null)
    {
        using var lease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var settings = await LockAvailableSettingsAsync(creatorId, actor, cancellationToken);
        var newDraft = settings.SetupDraftJson is null;
        if (newDraft)
        {
            settings.InitializeSetupDraft(JsonSerializer.Serialize(DefaultDraft(), JsonOptions));
            await database.SaveChangesAsync(cancellationToken);
        }

        var draft = ToDraft(settings, Deserialize(settings.SetupDraftJson));
        await transaction.CommitAsync(cancellationToken);
        if (newDraft) timing?.Start();
        return draft;
    }

    public async Task<ServerSetupDraftDto> SaveDraftAsync(Guid creatorId, SaveServerSetupDraftRequest request,
        CancellationToken cancellationToken, SessionPrincipal? actor = null)
    {
        var channels = ValidateRequest(request);
        using var lease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var settings = await LockAvailableSettingsAsync(creatorId, actor, cancellationToken);
        EnsureDraftExists(settings);
        RequireCurrentDraftRevision(settings, request.Revision);

        string? passwordHash = null;
        if (request is { RequirePassword: true, Password: not null })
        {
            try
            {
                PasswordChangePolicy.Validate(request.Password, revokeExistingSessions: false);
            }
            catch (ArgumentException)
            {
                throw new ServerSetupException("ValidationFailed", "password");
            }

            passwordHash = hasher.Hash(request.Password);
        }

        var current = Deserialize(settings.SetupDraftJson);
        var network = request.Network ?? current.Network ?? new NetworkOptionsDto();
        if (!NetworkOptionsPolicy.IsValid(network)) throw new ServerSetupException("ValidationFailed", "network");
        var draft = new ServerSetupDraftState(request.Name, channels,
            request.AfkEnabled, request.CreateAdministratorRole, request.CreateModeratorRole,
            request.RequirePassword, request.Section, current.IconCrop, current.BannerCrop, network);
        settings.SaveSetupDraft(request.Revision, JsonSerializer.Serialize(draft, JsonOptions),
            request.RequirePassword, passwordHash);
        await database.SaveChangesAsync(cancellationToken);
        var response = ToDraft(settings, draft);
        await transaction.CommitAsync(cancellationToken);
        return response;
    }

    public async Task<ServerSetupDraftDto> SetImageAsync(Guid creatorId, string kind, long revision,
        byte[]? content, CancellationToken cancellationToken, SessionPrincipal? actor = null)
    {
        var isIcon = kind.Equals("icon", StringComparison.OrdinalIgnoreCase);
        var isBanner = kind.Equals("banner", StringComparison.OrdinalIgnoreCase);
        if (!isIcon && !isBanner) throw new ServerSetupException("InvalidRequest");
        var contentType = content is null ? null : ValidateImage(content);

        using var lease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var settings = await LockAvailableSettingsAsync(creatorId, actor, cancellationToken);
        EnsureDraftExists(settings);
        RequireCurrentDraftRevision(settings, revision);

        var draft = Deserialize(settings.SetupDraftJson);
        draft = isIcon
            ? draft with { IconCrop = null }
            : draft with { BannerCrop = null };
        settings.SetSetupImage(revision, isIcon, content, contentType,
            JsonSerializer.Serialize(draft, JsonOptions));
        await database.SaveChangesAsync(cancellationToken);
        var response = ToDraft(settings, draft);
        await transaction.CommitAsync(cancellationToken);
        return response;
    }

    public async Task<ServerCoverMedia?> ReadImageAsync(Guid creatorId, string kind,
        CancellationToken cancellationToken, SessionPrincipal? actor = null)
    {
        using var lease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var settings = await LockAvailableSettingsAsync(creatorId, actor, cancellationToken);
        var media = kind.ToLowerInvariant() switch
        {
            "icon" => settings.SetupIconImage is null || settings.SetupIconContentType is null
                ? null
                : new ServerCoverMedia(settings.SetupIconImage, settings.SetupIconContentType),
            "banner" => settings.SetupBannerImage is null || settings.SetupBannerContentType is null
                ? null
                : new ServerCoverMedia(settings.SetupBannerImage, settings.SetupBannerContentType),
            _ => throw new ServerSetupException("InvalidRequest")
        };
        await transaction.CommitAsync(cancellationToken);
        return media;
    }

    public async Task<ProfileCropDto?> ReadCropAsync(Guid creatorId, string kind,
        CancellationToken cancellationToken, SessionPrincipal? actor = null)
    {
        var isIcon = kind.Equals("icon", StringComparison.OrdinalIgnoreCase);
        var isBanner = kind.Equals("banner", StringComparison.OrdinalIgnoreCase);
        if (!isIcon && !isBanner) throw new ServerSetupException("InvalidRequest");

        using var lease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var settings = await LockAvailableSettingsAsync(creatorId, actor, cancellationToken);
        var hasImage = isIcon ? settings.SetupIconImage is not null : settings.SetupBannerImage is not null;
        if (!hasImage)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        var draft = Deserialize(settings.SetupDraftJson);
        var crop = isIcon ? draft.IconCrop : draft.BannerCrop;
        await transaction.CommitAsync(cancellationToken);
        return crop ?? new ProfileCropDto();
    }

    public async Task<ServerSetupDraftDto> SaveCropAsync(Guid creatorId, string kind, long revision,
        ProfileCropDto crop, CancellationToken cancellationToken, SessionPrincipal? actor = null)
    {
        var isIcon = kind.Equals("icon", StringComparison.OrdinalIgnoreCase);
        var isBanner = kind.Equals("banner", StringComparison.OrdinalIgnoreCase);
        if (!isIcon && !isBanner) throw new ServerSetupException("InvalidRequest");
        if (!ServerBannerCropPolicy.IsValid(crop))
            throw new ServerSetupException("ValidationFailed", isIcon ? "iconCrop" : "bannerCrop");

        using var lease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var settings = await LockAvailableSettingsAsync(creatorId, actor, cancellationToken);
        EnsureDraftExists(settings);
        RequireCurrentDraftRevision(settings, revision);

        if (isIcon)
        {
            if (settings.SetupIconImage is null || settings.SetupIconContentType is null)
                throw new ServerSetupException("ServerSetupImageNotFound");
            if (!CanCropIcon(settings.SetupIconImage))
                throw new ServerSetupException("ValidationFailed", "iconCrop");
        }
        else if (settings.SetupBannerImage is null)
        {
            throw new ServerSetupException("ServerSetupImageNotFound");
        }

        var draft = Deserialize(settings.SetupDraftJson);
        draft = isIcon ? draft with { IconCrop = crop } : draft with { BannerCrop = crop };
        settings.SaveSetupCrop(revision, JsonSerializer.Serialize(draft, JsonOptions));
        await database.SaveChangesAsync(cancellationToken);
        var response = ToDraft(settings, draft);
        await transaction.CommitAsync(cancellationToken);
        return response;
    }

    public async Task<Guid> CompleteAsync(Guid creatorId, CompleteServerSetupRequest request,
        CancellationToken cancellationToken, SessionPrincipal? actor = null)
    {
        var initial = await database.ServerSettings.AsNoTracking().SingleAsync(cancellationToken);
        RequireCreator(initial, creatorId);
        if (initial.SetupCompleted)
        {
            if (initial.SetupDraftRevision <= 0 || request.Revision != initial.SetupDraftRevision - 1)
                throw new ServerSetupException("ServerSetupAlreadyCompleted");
            return ChannelDefaults.GeneralChannelId;
        }

        RequireCurrentDraftRevision(initial, request.Revision);
        EnsureDraftExists(initial);
        var draft = Deserialize(initial.SetupDraftJson);
        ValidateForCompletion(draft, initial.SetupPasswordHash);
        byte[]? preparedIcon = null;
        ServerBannerSource? iconSource = null;
        if (initial.SetupIconImage is { } iconBytes)
        {
            var iconCrop = draft.IconCrop ?? new ProfileCropDto();
            try
            {
                var rendered = await ServerBannerProcessor.PrepareAsync(iconBytes, iconCrop, cancellationToken);
                preparedIcon = rendered.Content;
                iconSource = new ServerBannerSource(iconBytes, iconCrop.X, iconCrop.Y, iconCrop.Scale)
                { PublishedContentType = rendered.ContentType };
            }
            catch (ArgumentException)
            {
                throw new ServerSetupException("ValidationFailed", "iconCrop");
            }
        }

        byte[]? preparedBanner = null;
        ServerCoverSource? setupBannerSource = null;
        if (initial.SetupBannerImage is { } rawBanner)
        {
            var prepared = await AvatarFileStorage.PrepareBannerAsync(rawBanner, cancellationToken);
            preparedBanner = prepared.Content;
            var bannerCrop = draft.BannerCrop ?? new ProfileCropDto();
            setupBannerSource = new ServerCoverSource(rawBanner, prepared.ContentType,
                bannerCrop.X, bannerCrop.Y, bannerCrop.Scale);
        }

        using var lease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        var settings = await LockSettingsAsync(cancellationToken);
        await ValidateActorAsync(actor, cancellationToken);
        RequireCreator(settings, creatorId);
        if (settings.SetupCompleted)
        {
            if (settings.SetupDraftRevision <= 0 || request.Revision != settings.SetupDraftRevision - 1)
                throw new ServerSetupException("ServerSetupAlreadyCompleted");
            await transaction.CommitAsync(cancellationToken);
            return ChannelDefaults.GeneralChannelId;
        }

        RequireCurrentDraftRevision(settings, request.Revision);
        if (settings.SetupDraftJson is null) EnsureDraftExists(settings);
        draft = Deserialize(settings.SetupDraftJson);
        ValidateForCompletion(draft, settings.SetupPasswordHash);

        var iconOriginal = settings.SetupIconImage?.ToArray();
        var iconContentType = settings.SetupIconContentType;
        var bannerOriginal = settings.SetupBannerImage?.ToArray();
        settings.PublishSetupAppearance(draft.Name.Trim(), draft.RequirePassword ? settings.SetupPasswordHash : null,
            preparedIcon, iconContentType, iconSource, preparedBanner, setupBannerSource);
        var channels = await database.Channels.OrderBy(channel => channel.Position).ToListAsync(cancellationToken);
        var firstText = draft.Channels.First(channel => channel.Kind == ServerSetupChannelKinds.Text);
        var firstTextChannel = channels.SingleOrDefault(channel => channel.Id == ChannelDefaults.GeneralChannelId);
        if (firstTextChannel is not null && firstTextChannel.Type != ChannelType.Text)
            throw new ServerSetupException("ValidationFailed", "channels");

        var nextPosition = channels.Count == 0 ? 0 : checked(channels.Max(channel => channel.Position) + 1);
        var firstTextId = firstTextChannel?.Id ?? ChannelDefaults.GeneralChannelId;
        if (firstTextChannel is null)
        {
            firstTextChannel = new Channel(firstTextId, ChannelType.Text, firstText.Name.Trim(), nextPosition++);
            database.Channels.Add(firstTextChannel);
        }
        else if (firstTextChannel.Name != firstText.Name.Trim())
        {
            firstTextChannel.Rename(firstText.Name.Trim());
        }

        foreach (var channel in draft.Channels)
        {
            if (ReferenceEquals(channel, firstText)) continue;
            var type = channel.Kind == ServerSetupChannelKinds.Text ? ChannelType.Text : ChannelType.Voice;
            database.Channels.Add(new Channel(Guid.NewGuid(), type, channel.Name.Trim(), nextPosition++));
        }

        if (draft.AfkEnabled)
        {
            var oldAfk = settings.AfkChannelId is { } afkId
                ? channels.SingleOrDefault(channel => channel.Id == afkId)
                : null;
            if (oldAfk is { Type: ChannelType.Voice, IsAfk: true })
            {
                oldAfk.Rename("AFK");
                settings.SetAfk(oldAfk.Id, "AFK", 15);
            }
            else
            {
                var afk = new Channel(Guid.NewGuid(), ChannelType.Voice, "AFK", nextPosition);
                afk.MarkAsAfk();
                database.Channels.Add(afk);
                settings.SetAfk(afk.Id, "AFK", 15);
            }
        }
        else
        {
            if (settings.AfkChannelId is { } afkId &&
                channels.SingleOrDefault(channel => channel.Id == afkId) is { IsAfk: true } oldAfk)
                database.Channels.Remove(oldAfk);
            settings.SetAfk(null, "AFK", 15);
        }

        settings.SetStartTextChannel(firstTextId);
        await CreateDefaultRolesAsync(draft, cancellationToken);
        if (bannerOriginal is not null)
        {
            var original = await database.ServerCoverOriginals.SingleOrDefaultAsync(cancellationToken);
            if (original is null) database.ServerCoverOriginals.Add(new ServerCoverOriginal(bannerOriginal));
            else original.Replace(bannerOriginal);
        }

        if (iconOriginal is not null)
        {
            var original = await database.ServerBannerOriginals.SingleOrDefaultAsync(cancellationToken);
            if (original is null) database.ServerBannerOriginals.Add(new ServerBannerOriginal(iconOriginal));
            else original.Replace(iconOriginal);
        }

        var creatorSessions = await database.AuthSessions
            .Where(session => session.UserId == creatorId && session.RevokedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var session in creatorSessions) session.UpdatePasswordVersion(settings.PasswordVersion);
        await new NetworkStore(database).ApplySetupOptionsAsync(creatorId, draft.Network ?? new NetworkOptionsDto(),
            cancellationToken);
        settings.CompleteSetup(request.Revision);
        // The outbox and the completed configuration are committed together.
        var installation = ServerInstallationSnapshot.Create(
            database.Database.IsSqlite() ? "sqlite" : "mariadb", timing?.DurationClass() ?? "unknown");
        database.ServerInstallationOutbox.Add(new ServerInstallationOutbox(
            JsonSerializer.Serialize(installation, JsonOptions)));
        SqliteAuditWriter.Append(database, creatorId, "ServerSetupCompleted", settings.InstanceId);
        await database.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        timing?.Complete();
        return firstTextId;
    }

    private async Task CreateDefaultRolesAsync(ServerSetupDraftState draft, CancellationToken cancellationToken)
    {
        var positions = await database.Roles.Select(role => (int?)role.Position).ToListAsync(cancellationToken);
        var position = positions.Count == 0 ? 0 : checked(positions.Max()!.Value + 1);
        if (draft.CreateAdministratorRole)
            database.Roles.Add(
                new Role(Guid.NewGuid(), "Администратор", ChannelDefaults.CreatorPermissions, position++));
        if (draft.CreateModeratorRole)
        {
            const ChannelPermission permissions = ChannelDefaults.EveryonePermissions |
                              ChannelPermission.ManageMessages | ChannelPermission.ManageChannel |
                              ChannelPermission.ManageForumPosts |
                              ChannelPermission.ModerateVoice | ChannelPermission.MuteMembers |
                              ChannelPermission.MoveMembers;
            database.Roles.Add(new Role(Guid.NewGuid(), "Модератор", permissions, position));
        }

        await Task.CompletedTask;
    }

    private async Task<ServerSettings> LockSettingsAsync(CancellationToken cancellationToken)
    {
        await database.ServerSettings.Where(settings => settings.Id == 1)
            .ExecuteUpdateAsync(setters => setters.SetProperty(settings => settings.Name, settings => settings.Name),
                cancellationToken);
        return await database.ServerSettings.SingleAsync(cancellationToken);
    }

    private async Task ValidateActorAsync(SessionPrincipal? actor, CancellationToken cancellationToken)
    {
        if (actor is not null)
            await SessionMutationAccess.RequireAsync(database, actor, TimeProvider.System, cancellationToken);
    }

    private static void RequireCreator(ServerSettings settings, Guid creatorId)
    {
        if (creatorId == Guid.Empty || settings.CreatorUserId != creatorId)
            throw new ServerSetupException("ServerSetupForbidden");
    }

    private static void EnsureDraftExists(ServerSettings settings)
    {
        if (settings.SetupDraftJson is not null) return;
        settings.InitializeSetupDraft(JsonSerializer.Serialize(DefaultDraft(), JsonOptions));
    }

    private static ServerSetupDraftState DefaultDraft()
    {
        return new ServerSetupDraftState(string.Empty,
            [
                new ServerSetupChannelDto("общий", ServerSetupChannelKinds.Text),
                new ServerSetupChannelDto("Голосовой", ServerSetupChannelKinds.Voice)
            ],
            true, true, true, false, "appearance");
    }

    private static ServerSetupDraftState Deserialize(string? json)
    {
        return json is null
            ? DefaultDraft()
            : JsonSerializer.Deserialize<ServerSetupDraftState>(json, JsonOptions) ?? DefaultDraft();
    }

    private static ServerSetupDraftDto ToDraft(ServerSettings settings, ServerSetupDraftState draft)
    {
        var iconPath = settings.SetupIconImage is null
            ? null
            : $"{ProtocolConstants.ServerSetupPath}/images/icon?revision={settings.SetupDraftRevision}";
        var bannerPath = settings.SetupBannerImage is null
            ? null
            : $"{ProtocolConstants.ServerSetupPath}/images/banner?revision={settings.SetupDraftRevision}";
        return new ServerSetupDraftDto(settings.SetupDraftRevision, draft.Name, iconPath, bannerPath, draft.Channels,
            draft.AfkEnabled, draft.CreateAdministratorRole, draft.CreateModeratorRole, draft.RequirePassword,
            settings.SetupPasswordHash is not null, draft.Section, draft.Network ?? new NetworkOptionsDto());
    }

    private static ServerSetupChannelDto[] NormalizeChannels(
        IReadOnlyList<ServerSetupChannelDto> channels)
    {
        return channels.Count <= 64 && channels.All(channel => channel is
        { Kind: ServerSetupChannelKinds.Text or ServerSetupChannelKinds.Voice, Name.Length: <= 128 })
            ? [.. channels.Select(channel => channel with { Name = channel.Name.Trim() })]
            : throw new ServerSetupException("ValidationFailed", "channels");
    }

    private static ServerSetupChannelDto[] ValidateRequest(SaveServerSetupDraftRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Revision < 0 || request.Name is null || request.Channels is null || request.Section is not
                ("appearance" or "channels" or "access"))
            throw new ServerSetupException("ValidationFailed");
        return NormalizeChannels(request.Channels);
    }

    private async Task<ServerSettings> LockAvailableSettingsAsync(Guid creatorId, SessionPrincipal? actor,
        CancellationToken cancellationToken)
    {
        var settings = await LockSettingsAsync(cancellationToken);
        await ValidateActorAsync(actor, cancellationToken);
        RequireCreator(settings, creatorId);
        return settings.SetupCompleted ? throw new ServerSetupException("ServerSetupAlreadyCompleted") : settings;
    }

    private static void RequireCurrentDraftRevision(ServerSettings settings, long revision)
    {
        if (settings.SetupDraftRevision != revision)
            throw new ServerSetupException("ServerSetupDraftConflict");
    }

    private static void ValidateForCompletion(ServerSetupDraftState draft, string? passwordHash)
    {
        if (string.IsNullOrWhiteSpace(draft.Name) || draft.Name.Trim().Length > ServerSettings.MaximumNameLength)
            throw new ServerSetupException("ValidationFailed", "name");
        if (draft.Channels is null)
            throw new ServerSetupException("ValidationFailed", "channels");
        var channels = NormalizeChannels(draft.Channels);
        if (draft.IconCrop is { } iconCrop && !ServerBannerCropPolicy.IsValid(iconCrop))
            throw new ServerSetupException("ValidationFailed", "iconCrop");
        if (draft.BannerCrop is { } bannerCrop && !ServerBannerCropPolicy.IsValid(bannerCrop))
            throw new ServerSetupException("ValidationFailed", "bannerCrop");
        if (channels.Any(channel => string.IsNullOrWhiteSpace(channel.Name)) ||
            channels.All(channel => channel.Kind != ServerSetupChannelKinds.Text) ||
            channels.All(channel => channel.Kind != ServerSetupChannelKinds.Voice))
            throw new ServerSetupException("ValidationFailed", "channels");
        if (draft.RequirePassword && passwordHash is null)
            throw new ServerSetupException("ValidationFailed", "password");
    }

    private static string ValidateImage(byte[] content)
    {
        if (content.Length is 0 or > 8 * 1024 * 1024) throw new ServerSetupException("InvalidRequest");
        using var data = SKData.CreateCopy(content);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.Info.Width is <= 0 or > 8192 || codec.Info.Height is <= 0 or > 8192 ||
            (long)codec.Info.Width * codec.Info.Height > 16_000_000 || codec.FrameCount > 100)
            throw new ServerSetupException("InvalidRequest");
        var contentType = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Png => "image/png",
            SKEncodedImageFormat.Jpeg => "image/jpeg",
            SKEncodedImageFormat.Webp => "image/webp",
            SKEncodedImageFormat.Gif => "image/gif",
            _ => null
        };
        return contentType ?? throw new ServerSetupException("InvalidRequest");
    }

    private static bool CanCropIcon(byte[] content)
    {
        using var data = SKData.CreateCopy(content);
        using var codec = SKCodec.Create(data);
        return codec is
        {
            EncodedFormat: SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Webp
                or SKEncodedImageFormat.Gif,
            Info: { Width: > 0 and <= 8192, Height: > 0 and <= 8192 } info
        } && (long)info.Width * info.Height <= 16_000_000 &&
            (codec.FrameCount <= 1 || codec.EncodedFormat is SKEncodedImageFormat.Gif or SKEncodedImageFormat.Webp);
    }

    private sealed record ServerSetupDraftState(
        string Name,
        IReadOnlyList<ServerSetupChannelDto> Channels,
        bool AfkEnabled,
        bool CreateAdministratorRole,
        bool CreateModeratorRole,
        bool RequirePassword,
        string Section,
        ProfileCropDto? IconCrop = null,
        ProfileCropDto? BannerCrop = null,
        NetworkOptionsDto? Network = null);
}
