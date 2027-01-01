using Rokat.Domain.Channels;

namespace Rokat.Application.Channels;

public sealed record UserRoleAssignmentRecord(Guid UserId, Guid RoleId, long Version);

public sealed record RoleAssignmentUserRecord(Guid UserId, string DisplayName);

/// <summary>Provides persisted management snapshots independently of mutation authorization.</summary>
public interface IChannelManagementReadStore
{
    Task<IReadOnlyList<ChannelOverwriteRecord>> GetOverwritesAsync(Guid channelId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UserRoleAssignmentRecord>> GetAssignmentsAsync(Guid userId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RoleAssignmentUserRecord>> GetUsersAsync(CancellationToken cancellationToken = default);
}

/// <summary>Restricts management snapshots to profiles with channel or role management permission.</summary>
public sealed class ChannelManagementReadService(
    ChannelAuthorizationService authorization,
    IRoleDefinitionStore definitions,
    IChannelManagementReadStore store)
{
    public async Task<IReadOnlyList<RoleAssignmentUserRecord>> GetUsersAsync(Guid actorId,
        CancellationToken cancellationToken = default)
    {
        await authorization.RequireServerAsync(actorId, ChannelPermission.ManageRoles, cancellationToken);
        return (RoleAssignmentUserRecord[])[.. (await store.GetUsersAsync(cancellationToken)).Where(x => x.UserId != actorId)];
    }

    public async Task<IReadOnlyList<RoleRecord>> GetInitialAccessRolesAsync(Guid actorId,
        CancellationToken cancellationToken = default)
    {
        await authorization.RequireServerAsync(actorId, ChannelPermission.ManageChannels, cancellationToken);
        return await definitions.GetChannelRolesAsync(cancellationToken);
    }

    public async Task<(IReadOnlyList<RoleRecord> Roles, IReadOnlyList<ChannelOverwriteRecord> Overwrites)>
        GetAccessAsync(
            Guid actorId, Guid channelId, CancellationToken cancellationToken = default)
    {
        await authorization.RequireAccessManagementAsync(actorId, channelId, cancellationToken);
        return (await definitions.GetChannelRolesAsync(cancellationToken),
            await store.GetOverwritesAsync(channelId, cancellationToken));
    }

    public async Task<IReadOnlyList<RoleRecord>> GetAssignableRolesAsync(Guid actorId,
        CancellationToken cancellationToken = default)
    {
        await authorization.RequireServerAsync(actorId, ChannelPermission.ManageRoles, cancellationToken);
        return (RoleRecord[])[.. (await definitions.GetAllAsync(cancellationToken))
            .Where(role => role.Id != ChannelDefaults.EveryoneRoleId && role.Id != ChannelDefaults.CreatorRoleId)];
    }

    public async Task<IReadOnlyList<UserRoleAssignmentRecord>> GetAssignmentsAsync(Guid actorId, Guid targetId,
        CancellationToken cancellationToken = default)
    {
        if (targetId == Guid.Empty || targetId == actorId)
            throw new TextChannelException("Forbidden", "A manager cannot change their own roles.");
        var permitted = (await GetAssignableRolesAsync(actorId, cancellationToken)).Select(x => x.Id).ToHashSet();
        return (UserRoleAssignmentRecord[])[.. (await store.GetAssignmentsAsync(targetId, cancellationToken)).Where(x => permitted.Contains(x.RoleId))];
    }
}
