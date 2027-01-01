using Rokat.Application.Security;

namespace Rokat.Application.Channels;

public sealed record AdministrationUserRecord(
    Guid Id,
    string DisplayName,
    IReadOnlyList<Guid> RoleIds,
    ChannelPermission Permissions = ChannelPermission.None,
    bool IsCreator = false);

public sealed record AdministrationAuditRecord(
    Guid Id,
    Guid ActorId,
    string Action,
    Guid? TargetId,
    DateTimeOffset CreatedAt,
    string? ActorName = null,
    string? TargetName = null,
    string? RelatedName = null,
    IReadOnlyList<AdministrationAuditChange>? Changes = null);

/// <summary>Captures historical labels with the references needed to check current visibility.</summary>
public sealed record AdministrationAuditChange(string Field, string? Before, string? After,
    Guid? BeforeCategoryId = null, Guid? AfterCategoryId = null);

public sealed record AdministrationChannelSnapshot(
    IReadOnlyList<TextChannelRecord> Channels,
    IReadOnlyList<AdministrationUserRecord> Users,
    IReadOnlyList<ChannelOverwriteRecord> Overwrites,
    IReadOnlyList<AdministrationAuditRecord> Audit,
    Guid? StartTextChannelId = null);

/// <summary>Reads administrative channel data without exposing profile credentials or authentication secrets.</summary>
public interface IAdministrationChannelReader
{
    Task<AdministrationChannelSnapshot> ReadAsync(CancellationToken cancellationToken = default);
    Task<AdministrationUserRecord?> ReadRoleAssignmentTargetAsync(Guid userId,
        CancellationToken cancellationToken = default);
    Task<Guid?> ReadStartTextChannelIdAsync(CancellationToken cancellationToken = default);
}

/// <summary>Separates full owner channel administration from permission-checked role management.</summary>
public sealed class AdministrationChannelService(
    AdministrationService administration,
    IChannelManagementStore channels,
    IRoleDefinitionStore roles,
    IChannelRoleStore assignments,
    IChannelOverwriteStore overwrites,
    IAdministrationChannelReader reader,
    IChannelAuthorizationStore? authorization = null)
{
    public async Task SetStartTextChannelAsync(string token, Guid? channelId,
        CancellationToken cancellationToken = default)
    {
        var actor = await administration.AuthenticateSectionAsync(token, "channels", cancellationToken: cancellationToken);
        await channels.SetStartTextChannelAsync(actor.UserId, channelId, actor.SessionId, cancellationToken);
    }

    public async Task<Guid?> GetStartTextChannelIdAsync(string token,
        CancellationToken cancellationToken = default)
    {
        await administration.AuthenticateSectionAsync(token, "channels", cancellationToken: cancellationToken);
        return await reader.ReadStartTextChannelIdAsync(cancellationToken);
    }

    public async Task<AdministrationChannelSnapshot> ReadAsync(string token,
        CancellationToken cancellationToken = default)
    {
        var principal = await administration.AuthenticateWorkspaceAsync(token, cancellationToken: cancellationToken);
        if (!principal.IsCreator && (principal.Permissions & (ChannelPermission.ManageRoles |
                                                              ChannelPermission.ManageChannels |
                                                              ChannelPermission.KickMembers |
                                                              ChannelPermission.RemoveMembers |
                                                              ChannelPermission.BanMembers |
                                                              ChannelPermission.MuteMembers |
                                                              ChannelPermission.MoveMembers |
                                                              ChannelPermission.ModerateVoice |
                                                              ChannelPermission.ViewDiagnostics)) == 0)
            throw new ConnectionSecurityException("This panel data is not permitted.", "Forbidden");
        var snapshot = await reader.ReadAsync(cancellationToken);
        if (principal.IsCreator) return snapshot;
        var visible = snapshot.Channels;
        if (authorization is not null)
        {
            var access =
                await authorization.GetEffectiveBatchAsync([principal.UserId], (Guid[])[.. visible.Select(c => c.Id)],
                    cancellationToken);
            visible = (TextChannelRecord[])[.. visible.Where(c => access.GetEffective(principal.UserId, c.Id).Has(ChannelPermission.ViewChannel))];
        }

        var ids = visible.Select(c => c.Id).ToHashSet();
        return new AdministrationChannelSnapshot(visible, snapshot.Users,
            principal.Permissions.HasFlag(ChannelPermission.ManageChannels)
                ? snapshot.Overwrites.Where(o => ids.Contains(o.ChannelId)).ToArray()
                : [],
            principal.Permissions.HasFlag(ChannelPermission.ViewDiagnostics)
                ? snapshot.Audit.Select(VisibleAudit).ToArray()
                : [],
            snapshot.StartTextChannelId);

        AdministrationAuditRecord VisibleAudit(AdministrationAuditRecord entry)
        {
            if (entry.Action != "User.ChannelUpdated") return entry;
            if (entry.TargetId is not { } id || !ids.Contains(id))
                return entry with { Changes = null, TargetName = null, RelatedName = null };
            if (entry.Changes is null) return entry;
            return entry with
            {
                Changes = entry.Changes.Where(change =>
                        (!change.BeforeCategoryId.HasValue || ids.Contains(change.BeforeCategoryId.Value)) &&
                        (!change.AfterCategoryId.HasValue || ids.Contains(change.AfterCategoryId.Value)))
                    .ToArray()
            };
        }
    }

    public async Task<AdministrationUserRecord> GetRoleAssignmentTargetAsync(string token, Guid userId,
        CancellationToken cancellationToken = default)
    {
        await administration.AuthenticateRolesSessionAsync(token, cancellationToken);
        return await reader.ReadRoleAssignmentTargetAsync(userId, cancellationToken)
               ?? throw new ConnectionSecurityException("The profile was not found.", "ProfileNotFound");
    }

    public async Task<IReadOnlyList<RoleRecord>> GetRolesAsync(string token,
        CancellationToken cancellationToken = default)
    {
        await administration.AuthenticateRolesSessionAsync(token, cancellationToken);
        return await roles.GetAllAsync(cancellationToken);
    }

    /// <summary>Reads role options for the independent owner channel-permissions editor.</summary>
    public async Task<IReadOnlyList<RoleRecord>> GetChannelRolesAsync(string token,
        CancellationToken cancellationToken = default)
    {
        await administration.AuthenticateSectionAsync(token, "channelAccess", cancellationToken: cancellationToken);
        return await roles.GetChannelRolesAsync(cancellationToken);
    }

    public async Task<RoleRecord> CreateRoleAsync(string token, string name, ChannelPermission permissions,
        int position = 0, string? color = null, CancellationToken cancellationToken = default)
    {
        var actor = await administration.AuthenticateRolesSessionAsync(token, cancellationToken);
        return await roles.CreateAsync(actor.UserId, name, permissions, position, color,
            actor.SessionId, cancellationToken);
    }

    public async Task<RoleRecord> UpdateRoleAsync(string token, Guid id, string name, ChannelPermission permissions,
        long version, int position = 0, string? color = null, CancellationToken cancellationToken = default)
    {
        var actor = await administration.AuthenticateRolesSessionAsync(token, cancellationToken);
        return await roles.UpdateAsync(actor.UserId, id, name, permissions, version, position, color,
            actor.SessionId, cancellationToken);
    }

    public async Task DeleteRoleAsync(string token, Guid id, long version,
        CancellationToken cancellationToken = default)
    {
        var actor = await administration.AuthenticateRolesSessionAsync(token, cancellationToken);
        await roles.DeleteAsync(actor.UserId, id, version, actor.SessionId, cancellationToken);
    }

    public async Task SetAssignmentAsync(string token, Guid userId, Guid roleId, bool assigned,
        CancellationToken cancellationToken = default)
    {
        var actor = await administration.AuthenticateRolesSessionAsync(token, cancellationToken);
        if (assigned) await assignments.AssignAsync(actor.UserId, userId, roleId, actor.SessionId, cancellationToken);
        else await assignments.RemoveAsync(actor.UserId, userId, roleId, actor.SessionId, cancellationToken);
    }


    public async Task<TextChannelRecord> CreateChannelAsync(string token, Guid requestId, string name,
        TextChannelKind type, Guid? parentId, int position, string? iconKey, CancellationToken cancellationToken = default,
        IReadOnlyList<InitialChannelOverwrite>? initialOverwrites = null,
        InitialVoiceSettings? initialVoiceSettings = null)
    {
        var actor = await administration.AuthenticateSectionAsync(token, "channels", cancellationToken: cancellationToken);
        if (type == TextChannelKind.Category && parentId.HasValue)
            throw new TextChannelException("Conflict", "Categories must be at the root.");
        return await channels.CreateAsync(
            new CreateChannelCommand(requestId, actor.UserId, name, type, parentId, position,
                AdministrationSessionId: actor.SessionId, IconKey: iconKey,
                InitialOverwrites: initialOverwrites, InitialVoiceSettings: initialVoiceSettings),
            cancellationToken);
    }

    public async Task<TextChannelRecord> CreateAnnouncementChannelAsync(string token, Guid requestId, string name,
        Guid? parentId, int position, string? iconKey, CancellationToken cancellationToken = default,
        IReadOnlyList<InitialChannelOverwrite>? initialOverwrites = null,
        InitialVoiceSettings? initialVoiceSettings = null)
    {
        var actor = await administration.AuthenticateSectionAsync(token, "channels", cancellationToken: cancellationToken);
        if (!actor.IsCreator && !actor.Permissions.HasFlag(ChannelPermission.ManageServerSettings))
            throw new TextChannelException("Forbidden", "The requested server operation is not permitted.");
        return await channels.CreateAnnouncementAsync(
            new CreateChannelCommand(requestId, actor.UserId, name, TextChannelKind.Text, parentId, position,
                AdministrationSessionId: actor.SessionId, IconKey: iconKey,
                InitialOverwrites: initialOverwrites, InitialVoiceSettings: initialVoiceSettings), cancellationToken);
    }


    public async Task<TextChannelRecord> UpdateChannelAsync(string token, Guid id, string name, Guid? parentId,
        int position, long version, bool iconSpecified, string? iconKey, CancellationToken cancellationToken = default,
        ChannelVoiceUpdate? voiceSettings = null, IReadOnlyList<ChannelOverwriteUpdate>? overwriteChanges = null)
    {
        var actor = await administration.AuthenticateSectionAsync(token, "channels", cancellationToken: cancellationToken);
        return await channels.UpdateAsync(new UpdateChannelCommand(actor.UserId, id, name, parentId, position, version,
            AdministrationSessionId: actor.SessionId, IconSpecified: iconSpecified, IconKey: iconKey,
            VoiceSettings: voiceSettings, OverwriteChanges: overwriteChanges), cancellationToken);
    }

    public async Task<TextChannelRecord> SetArchivedAsync(string token, Guid id, long version, bool archived,
        CancellationToken cancellationToken = default)
    {
        var actor = await administration.AuthenticateSectionAsync(token, "channels", cancellationToken: cancellationToken);
        return await channels.SetArchivedAsync(actor.UserId, id, version, archived, actor.SessionId, cancellationToken);
    }

    public async Task<ChannelOverwriteRecord> SetOverwriteAsync(string token, Guid channelId, Guid roleId,
        ChannelPermission allow, ChannelPermission deny, long version, CancellationToken cancellationToken = default)
    {
        var actor = await administration.AuthenticateSectionAsync(token, "channelAccess", cancellationToken: cancellationToken);
        return await overwrites.UpsertAsync(actor.UserId, channelId, roleId, allow, deny, version,
            actor.SessionId, cancellationToken);
    }

    public async Task DeleteOverwriteAsync(string token, Guid channelId, Guid roleId, long version,
        CancellationToken cancellationToken = default)
    {
        var actor = await administration.AuthenticateSectionAsync(token, "channelAccess", cancellationToken: cancellationToken);
        await overwrites.DeleteAsync(actor.UserId, channelId, roleId, version, actor.SessionId, cancellationToken);
    }
}
