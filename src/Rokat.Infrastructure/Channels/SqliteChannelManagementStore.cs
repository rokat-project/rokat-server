using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;
using Rokat.Contracts.Media;

namespace Rokat.Infrastructure.Channels;

/// <summary>Persists channel/category structure changes with optimistic version checks.</summary>
public sealed partial class SqliteChannelManagementStore(RokatDbContext database) : IChannelManagementStore
{
    public async Task SetStartTextChannelAsync(Guid actorId, Guid? channelId,
        Guid? administrationSessionId = null,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        if (administrationSessionId is { } sessionId)
            actorId = await AdministrationStoreAccess.RequireAsync(database, sessionId,
                ChannelPermission.ManageChannels,
                TimeProvider.System, cancellationToken);
        else
            await new AdministrationProtection(database).RequireServerPermissionAsync(actorId,
                ChannelPermission.ManageChannels, cancellationToken);
        if (channelId.HasValue)
        {
            var channel = await database.Channels.AsNoTracking()
                              .SingleOrDefaultAsync(x => x.Id == channelId, cancellationToken)
                          ?? throw new TextChannelException("ChannelNotFound", "The start channel was not found.");
            ChannelRuleErrors.Apply(channel.RequireStartTextChannel);
        }

        var settings = await database.ServerSettings.SingleAsync(cancellationToken);
        if (settings.StartTextChannelId != channelId)
        {
            settings.SetStartTextChannel(channelId);
            SqliteAuditWriter.Append(database, actorId, "StartTextChannelChanged", channelId ?? settings.InstanceId);
            await database.SaveChannelChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<TextChannelRecord> CreateAsync(CreateChannelCommand command,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        if (command.AdministrationSessionId is { } sessionId)
            command = command with
            {
                ActorId = await AdministrationStoreAccess.RequireAsync(database, sessionId,
                    ChannelPermission.ManageChannels, TimeProvider.System, cancellationToken)
            };
        else
        {
            // Serialize retries and bitrate changes before the first MariaDB read.
            if (!database.Database.IsSqlite())
                await AdministrationStoreAccess.LockSettingsAsync(database, cancellationToken);
            await new AdministrationProtection(database).RequireServerPermissionAsync(command.ActorId,
                ChannelPermission.ManageChannels, cancellationToken);
        }
        var type = command.Type switch
        {
            TextChannelKind.Text => ChannelType.Text,
            TextChannelKind.Voice => ChannelType.Voice,
            TextChannelKind.Category => ChannelType.Category,
            TextChannelKind.Forum => ChannelType.Forum,
            // A post needs its parent forum and first message, not a standalone channel.
            _ => (ChannelType?)null
        } ?? throw new TextChannelException("InvalidRequest", "The channel type is invalid.");
        if (command.InitialVoiceSettings is { } voice)
        {
            if (type != ChannelType.Voice || voice.MaxParticipants is <= 0 ||
                !MediaQualityPolicy.IsMicrophoneBitrate(voice.MicrophoneBitrateKbps))
                throw new TextChannelException("InvalidRequest", "The initial voice settings are invalid.");
        }
        var (id, existing) = await ResolveCreationAsync(command, type, false, cancellationToken);
        if (existing is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return existing;
        }

        if (command.InitialVoiceSettings is { } settings)
        {
            var ceilings = await Media.VoiceSettingsCeilings.ReadAsync(database, cancellationToken);
            if (settings.MaxParticipants > ceilings.Participants)
                throw new TextChannelException("InvalidRequest", "The channel limit exceeds the server room capacity.");
            if (settings.MicrophoneBitrateKbps > ceilings.Bitrate)
                throw new TextChannelException("MediaQualityExceeded", "Microphone quality exceeds the server limit.");
        }
        var parent = await GetParentAsync(command.ParentId, cancellationToken);
        var channel = ChannelRuleErrors.Apply(() => new Channel(id, type, command.Name,
            command.Position, parent, command.IconKey, command.InitialVoiceSettings?.MaxParticipants,
            command.InitialVoiceSettings?.MicrophoneBitrateKbps ?? MediaQualityPolicy.DefaultMicrophoneBitrateKbps));
        database.Channels.Add(channel);
        if (type == ChannelType.Forum) database.ForumSettings.Add(new ForumSettings(channel.Id));
        await ApplyInitialAccessAsync(command, channel, cancellationToken);
        SqliteAuditWriter.Append(database, command.ActorId, "ChannelCreated", channel.Id);
        SqliteChannelEventWriter.Append(database, channel, ChannelEventType.ChannelChanged);
        await database.SaveChannelChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TextChannelProjection.ForManagement(channel);
    }

    public async Task<TextChannelRecord> CreateAnnouncementAsync(CreateChannelCommand command,
        CancellationToken cancellationToken = default)
    {
        if (command.InitialVoiceSettings is not null)
            throw new TextChannelException("InvalidRequest", "Only voice channels have voice settings.");
        if (command.Type != TextChannelKind.Text)
            throw new TextChannelException("ChannelTypeInvalid", "An announcement channel must be a text channel.");

        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        if (command.AdministrationSessionId is not { } sessionId)
            throw new TextChannelException("Forbidden", "An administrative session is required.");
        var authorizedUserId = await AdministrationStoreAccess.RequireAsync(database, sessionId,
            ChannelPermission.ManageChannels | ChannelPermission.ManageServerSettings, TimeProvider.System,
            cancellationToken);
        if (authorizedUserId != command.ActorId)
            throw new SessionRevokedException();

        var (id, existing) = await ResolveCreationAsync(command, ChannelType.Text, true, cancellationToken);
        if (existing is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return existing;
        }

        // Like a channel move, lock the existing channel before its destination category.
        var settings = await database.NewsChannelSettings.SingleOrDefaultAsync(item => item.Id == 1, cancellationToken);
        if (settings?.ChannelId is { } currentId)
            await database.LockChannelSequenceAsync(currentId, cancellationToken);
        var parent = await GetParentAsync(command.ParentId, cancellationToken);
        var channel = ChannelRuleErrors.Apply(() => new Channel(id, ChannelType.Text, command.Name,
            command.Position, parent, command.IconKey));
        database.Channels.Add(channel);
        await ApplyInitialAccessAsync(command, channel, cancellationToken);
        // The permission query reads the new channel from the database before the transaction commits.
        await database.SaveChannelChangesAsync(cancellationToken);

        await RequireAnnouncementAccessAsync(authorizedUserId, channel.Id, cancellationToken);

        if (settings?.ChannelId is { } previousId)
        {
            var previousChannel = await database.Channels.SingleOrDefaultAsync(item => item.Id == previousId,
                cancellationToken);
            if (previousChannel is not null)
                SqliteChannelEventWriter.Append(database, previousChannel, ChannelEventType.ChannelChanged);
        }

        if (settings is null) database.NewsChannelSettings.Add(new NewsChannelSetting(channel.Id));
        else settings.Select(channel.Id);
        SqliteAuditWriter.Append(database, authorizedUserId, "ChannelCreated", channel.Id);
        SqliteChannelEventWriter.Append(database, channel, ChannelEventType.ChannelChanged, isAnnouncement: true);

        await database.SaveChannelChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TextChannelProjection.ForManagement(channel) with { IsAnnouncement = true };
    }

    public async Task<TextChannelRecord> SetArchivedAsync(Guid actorId, Guid channelId, long expectedVersion,
        bool archived, Guid? administrationSessionId = null, CancellationToken cancellationToken = default)
    {
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        if (administrationSessionId is { } sessionId)
            actorId = await AdministrationStoreAccess.RequireAsync(database, sessionId,
                ChannelPermission.ManageChannels,
                TimeProvider.System, cancellationToken);
        await database.LockChannelSequenceAsync(channelId, cancellationToken);
        await new AdministrationProtection(database).RequireChannelManagementAsync(actorId, channelId,
            cancellationToken);
        var channel = await database.Channels.SingleOrDefaultAsync(x => x.Id == channelId, cancellationToken)
                      ?? throw new TextChannelException("ChannelNotFound", "The channel was not found.");
        EnsureVersion(channel.Version, expectedVersion);
        var hasChildren = channel.Type == ChannelType.Category && archived &&
                          await database.Channels.AnyAsync(x => x.ParentId == channelId, cancellationToken);
        ChannelRuleErrors.Apply(() => channel.ChangeArchive(archived, hasChildren, DateTimeOffset.UtcNow));

        SqliteAuditWriter.Append(database, actorId, archived ? "ChannelArchived" : "ChannelRestored", channel.Id);
        return await CommitChannelChangeAsync(transaction, channel, expectedVersion, cancellationToken);
    }

    /// <summary>Uses the persisted channel as the receipt for an authenticated creator and request.</summary>
    private async Task<(Guid Id, TextChannelRecord? Existing)> ResolveCreationAsync(CreateChannelCommand command,
        ChannelType type, bool announcement, CancellationToken cancellationToken)
    {
        if (command.RequestId == Guid.Empty)
            throw new TextChannelException("InvalidRequest", "A channel creation request ID is required.");

        var key = Encoding.UTF8.GetBytes($"rokat-channel:{command.ActorId:N}:{command.RequestId:N}");
        var id = new Guid(SHA256.HashData(key).AsSpan(0, 16));
        var existing = await database.Channels.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (existing is null)
        {
            // A delayed creation retry must respect retained deletion records.
            if (await database.ForumCommandReceipts.AsNoTracking().AnyAsync(
                    x => x.ForumId == id && x.RemovedScopesJson != null, cancellationToken) ||
                await database.AuditEntries.AsNoTracking().AnyAsync(x => x.TargetId == id &&
                    (x.Action == "User.ChannelDeleted" || x.Action == "User.BotResource:channels.delete"),
                    cancellationToken))
                throw new TextChannelException("Conflict", "The created channel was deleted.");
            return (id, null);
        }

        await new AdministrationProtection(database).RequireChannelManagementAsync(command.ActorId, id,
            cancellationToken);
        if (announcement)
            await RequireAnnouncementAccessAsync(command.ActorId, id, cancellationToken);
        if (existing.IsArchived || existing.IsAfk || existing.IsTemporary || existing.Type != type ||
            existing.Name != command.Name || existing.ParentId != command.ParentId ||
            existing.Position != command.Position || existing.IconKey != command.IconKey ||
            (type == ChannelType.Voice && (existing.MaxParticipants != command.InitialVoiceSettings?.MaxParticipants ||
                existing.MicrophoneBitrateKbps != (command.InitialVoiceSettings?.MicrophoneBitrateKbps ?? MediaQualityPolicy.DefaultMicrophoneBitrateKbps))) ||
            !await MatchesInitialAccessAsync(command, id, cancellationToken) ||
            await SqliteChannelEventWriter.IsAnnouncementChannelAsync(database, existing, cancellationToken) != announcement)
            throw new TextChannelException("Conflict", "The channel no longer matches the creation request.");

        return (id, TextChannelProjection.ForManagement(existing) with { IsAnnouncement = announcement });
    }

    private async Task<bool> MatchesInitialAccessAsync(CreateChannelCommand command, Guid id, CancellationToken ct)
    {
        var initial = command.InitialOverwrites ?? [];
        var saved = await database.ChannelRoleOverwrites.AsNoTracking()
            .Where(rule => rule.ChannelId == id)
            .ToArrayAsync(ct);
        // A successful creation receipt also confirms the initial revision for subsequent edits.
        return saved.All(rule => rule.Version == 1) &&
               saved.OrderBy(rule => rule.RoleId)
                   .Select(rule => new InitialChannelOverwrite(rule.RoleId, rule.AllowMask, rule.DenyMask))
                   .SequenceEqual(initial.OrderBy(rule => rule.RoleId));
    }

    /// <summary>Applies the same access checks as an edit before any creation event can be observed.</summary>
    private async Task ApplyInitialAccessAsync(CreateChannelCommand command, Channel channel, CancellationToken ct)
    {
        if (command.InitialOverwrites is not { } rules) return;
        if (rules.Count == 0)
            throw new TextChannelException("InvalidRequest", "Initial access requires at least one rule.");

        var ids = new HashSet<Guid>();
        var overwrites = new List<ChannelRoleOverwrite>(rules.Count);
        foreach (var rule in rules)
        {
            var mask = rule.Allow | rule.Deny;
            if (rule.RoleId == Guid.Empty || !ids.Add(rule.RoleId) || mask == ChannelPermission.None ||
                (mask & ~ChannelDefaults.CreatorPermissions) != 0 || (rule.Allow & rule.Deny) != 0)
                throw new TextChannelException("OverwriteInvalid", "Invalid or duplicate channel access rule.");
            try
            {
                overwrites.Add(ChannelRuleErrors.Apply(() =>
                    new ChannelRoleOverwrite(channel.Id, rule.RoleId, rule.Allow, rule.Deny)));
            }
            catch (ArgumentException error)
            {
                throw new TextChannelException("OverwriteInvalid", error.Message, error);
            }
        }

        var roles = await database.Roles.AsNoTracking().Where(role => ids.Contains(role.Id))
            .Select(role => new { role.Id, role.Name, role.IncomingWebhookId })
            .ToDictionaryAsync(role => role.Id, ct);
        if (roles.Count != rules.Count)
            throw new TextChannelException("ChannelNotFound", "A channel role was not found.");
        if (roles.Values.Any(role => role.IncomingWebhookId.HasValue))
            throw new TextChannelException("Forbidden", "Bot role access is managed by its integration.");

        // Access checks need the persisted parent hierarchy, still inside the creation transaction.
        await database.SaveChannelChangesAsync(ct);
        await new AdministrationProtection(database).RequireAccessManagementAsync(command.ActorId, channel.Id, ct);
        database.ChannelRoleOverwrites.AddRange(overwrites);
        foreach (var rule in rules)
            SqliteAuditWriter.Append(database, command.ActorId, $"OverwriteSet:{rule.RoleId:D}", channel.Id,
                roles[rule.RoleId].Name);
    }

    private async Task RequireAnnouncementAccessAsync(Guid actorId, Guid channelId, CancellationToken cancellationToken)
    {
        var permissions = await new SqliteChannelAuthorizationStore(database)
            .GetEffectiveAsync(actorId, channelId, cancellationToken);
        if (!permissions.Has(ChannelPermission.ViewChannel))
            throw new TextChannelException("Forbidden", "The new announcement channel is not accessible.");
    }

    private async Task<TextChannelRecord> CommitChannelChangeAsync(ChannelMutationTransaction transaction,
        Channel channel, long previousVersion, CancellationToken cancellationToken)
    {
        var isAnnouncement = await SqliteChannelEventWriter.IsAnnouncementChannelAsync(database, channel,
            cancellationToken);
        if (channel.Version != previousVersion)
            SqliteChannelEventWriter.AppendAfterVersionChange(database, channel, ChannelEventType.ChannelChanged,
                previousVersion, isAnnouncement);
        await database.SaveChannelChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TextChannelProjection.ForManagement(channel) with { IsAnnouncement = isAnnouncement };
    }

    private static void EnsureVersion(long actual, long expected)
    {
        if (actual != expected) throw new TextChannelException("Conflict", "The channel changed since it was loaded.");
    }

    private async Task<Channel?> GetParentAsync(Guid? parentId, CancellationToken cancellationToken)
    {
        if (parentId is null) return null;
        // Archive checks for children under this same row lock. Keep the parent active through INSERT/UPDATE.
        await database.LockChannelSequenceAsync(parentId.Value, cancellationToken);
        var parent = await database.Channels.AsNoTracking()
                         .SingleOrDefaultAsync(x => x.Id == parentId, cancellationToken)
                     ?? throw new TextChannelException("ChannelNotFound", "The category was not found.");
        ChannelRuleErrors.Apply(parent.RequireActiveCategory);
        return parent;
    }
}
