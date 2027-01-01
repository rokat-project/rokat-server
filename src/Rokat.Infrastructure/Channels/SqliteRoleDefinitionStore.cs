using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Channels;

/// <summary>Persists editable server roles while protecting creator authority and implicit memberships.</summary>
public sealed class SqliteRoleDefinitionStore(RokatDbContext database) : IRoleDefinitionStore
{
    public Task<IReadOnlyList<RoleRecord>> GetAllAsync(CancellationToken cancellationToken = default) =>
        ReadAsync(database.Roles, cancellationToken);

    public Task<IReadOnlyList<RoleRecord>> GetChannelRolesAsync(CancellationToken cancellationToken = default) =>
        ReadAsync(database.Roles.Where(role => role.IncomingWebhookId == null && role.Id != ChannelDefaults.CreatorRoleId),
            cancellationToken);

    private static async Task<IReadOnlyList<RoleRecord>> ReadAsync(IQueryable<Role> query, CancellationToken cancellationToken)
    {
        return await query.AsNoTracking().OrderBy(x => x.Position).ThenBy(x => x.Name).ThenBy(x => x.Id)
            .Select(x => new RoleRecord(x.Id, x.Name, x.PermissionMask, x.Version, x.Position, x.Color))
            .ToListAsync(cancellationToken);
    }

    public async Task<RoleRecord> CreateAsync(Guid actorId, string name, ChannelPermission permissions,
        int position = 0, string? color = null,
        Guid? administrationSessionId = null, CancellationToken cancellationToken = default)
    {
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        if (administrationSessionId is { } sessionId)
            actorId = await AdministrationStoreAccess.RequireAsync(database, sessionId, ChannelPermission.ManageRoles,
                TimeProvider.System, cancellationToken);
        await new AdministrationProtection(database).RequireRoleChangeAsync(actorId, null, permissions,
            cancellationToken);
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            var role = new Role(Guid.NewGuid(), name.Trim(), permissions, position, color);
            database.Roles.Add(role);
            SqliteAuditWriter.Append(database, actorId, "RoleCreated", role.Id);
            await CommitRoleChangeAsync(transaction, cancellationToken);
            return MapRole(role);
        }
        catch (DbUpdateException exception)
        {
            throw new TextChannelException("Conflict", exception.Message, exception);
        }
        catch (ArgumentException exception)
        {
            throw new TextChannelException("InvalidRequest", exception.Message, exception);
        }
    }

    public async Task<RoleRecord> UpdateAsync(Guid actorId, Guid roleId, string name, ChannelPermission permissions,
        long expectedVersion, int position = 0, string? color = null,
        Guid? administrationSessionId = null, CancellationToken cancellationToken = default)
    {
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        if (administrationSessionId is { } sessionId)
            actorId = await AdministrationStoreAccess.RequireAsync(database, sessionId, ChannelPermission.ManageRoles,
                TimeProvider.System, cancellationToken);
        if (roleId == Guid.Empty || expectedVersion < 1)
            throw new TextChannelException("PermissionRevisionConflict", "The role version is invalid.");
        await new AdministrationProtection(database).RequireRoleChangeAsync(actorId, roleId, permissions,
            cancellationToken);
        var role = await database.Roles.SingleOrDefaultAsync(x => x.Id == roleId, cancellationToken)
                   ?? throw new TextChannelException("RoleNotFound", "The role was not found.");
        if (role.Version != expectedVersion)
            throw new TextChannelException("PermissionRevisionConflict", "The role changed since it was loaded.");
        try
        {
            ChannelRuleErrors.Apply(() => role.Update(name, permissions, position, color));
            SqliteAuditWriter.Append(database, actorId, "RoleUpdated", role.Id);
            await CommitRoleChangeAsync(transaction, cancellationToken);
            return MapRole(role);
        }
        catch (DbUpdateException exception)
        {
            throw new TextChannelException("Conflict", exception.Message, exception);
        }
        catch (ArgumentException exception)
        {
            throw new TextChannelException("InvalidRequest", exception.Message, exception);
        }
    }

    public async Task DeleteAsync(Guid actorId, Guid roleId, long expectedVersion,
        Guid? administrationSessionId = null,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        if (administrationSessionId is { } sessionId)
            actorId = await AdministrationStoreAccess.RequireAsync(database, sessionId, ChannelPermission.ManageRoles,
                TimeProvider.System, cancellationToken);
        await new AdministrationProtection(database).RequireRoleChangeAsync(actorId, roleId, ChannelPermission.None,
            cancellationToken);
        var role = await database.Roles.SingleOrDefaultAsync(x => x.Id == roleId, cancellationToken)
                   ?? throw new TextChannelException("RoleNotFound", "The role was not found.");
        if (role.Version != expectedVersion)
            throw new TextChannelException("PermissionRevisionConflict", "The role changed since it was loaded.");
        var hasAssignments = await database.UserRoles.AnyAsync(x => x.RoleId == roleId, cancellationToken);
        ChannelRuleErrors.Apply(() => role.RequireDeletion(hasAssignments));
        database.Roles.Remove(role);
        SqliteAuditWriter.Append(database, actorId, "RoleDeleted", role.Id);
        await CommitRoleChangeAsync(transaction, cancellationToken);
    }

    private async Task CommitRoleChangeAsync(ChannelMutationTransaction transaction,
        CancellationToken cancellationToken)
    {
        await database.SaveChannelChangesAsync(cancellationToken);
        await SqliteChannelEventWriter.AppendPermissionChangedToAllAsync(database, cancellationToken);
        await database.SaveChannelChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static RoleRecord MapRole(Role role)
    {
        return new RoleRecord(role.Id, role.Name, role.PermissionMask, role.Version, role.Position, role.Color);
    }
}
