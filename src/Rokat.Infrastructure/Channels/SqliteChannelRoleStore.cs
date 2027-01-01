using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Channels;

/// <summary>Persists ordinary role assignments while protecting system role membership.</summary>
public sealed class SqliteChannelRoleStore(RokatDbContext database) : IChannelRoleStore
{
    private async Task<bool> CanManageRolesAsync(Guid actorId, CancellationToken cancellationToken)
    {
        var permissions = await new SqliteChannelAuthorizationStore(database)
            .GetServerPermissionsAsync(actorId, cancellationToken);
        return (permissions & ChannelPermission.ManageRoles) != 0;
    }

    public async Task<bool> IsRoleAssignableAsync(Guid actorId, Guid roleId,
        CancellationToken cancellationToken = default)
    {
        if (!AdministrationPolicy.IsAssignableRole(roleId)) return false;
        return await CanManageRolesAsync(actorId, cancellationToken) &&
               await database.Roles.AsNoTracking()
                   .AnyAsync(x => x.Id == roleId && x.IncomingWebhookId == null, cancellationToken);
    }

    public async Task AssignAsync(Guid actorId, Guid userId, Guid roleId,
        Guid? administrationSessionId = null, CancellationToken cancellationToken = default)
    {
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        var (actor, roleName) = await RequireAssignmentAsync(actorId, userId, roleId, administrationSessionId,
            cancellationToken);
        if (roleName is null || !await database.Users.AnyAsync(x => x.Id == userId && !x.IsAnonymized, cancellationToken))
            throw new TextChannelException("ChannelNotFound", "The user or role was not found.");
        if (!await database.UserRoles.AnyAsync(x => x.UserId == userId && x.RoleId == roleId, cancellationToken))
        {
            database.UserRoles.Add(new UserRole(userId, roleId));
            SqliteAuditWriter.Append(database, actor, $"RoleAssigned:{roleId:D}", userId, roleName);
            await database.SaveChannelChangesAsync(cancellationToken);
            await SqliteChannelEventWriter.AppendPermissionChangedToAllAsync(database, cancellationToken);
            await database.SaveChannelChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RemoveAsync(Guid actorId, Guid userId, Guid roleId,
        Guid? administrationSessionId = null, CancellationToken cancellationToken = default)
    {
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        var (actor, roleName) = await RequireAssignmentAsync(actorId, userId, roleId, administrationSessionId,
            cancellationToken);
        var assignment =
            await database.UserRoles.SingleOrDefaultAsync(x => x.UserId == userId && x.RoleId == roleId,
                cancellationToken);
        if (assignment is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        database.UserRoles.Remove(assignment);
        SqliteAuditWriter.Append(database, actor, $"RoleRemoved:{roleId:D}", userId, roleName);
        await database.SaveChannelChangesAsync(cancellationToken);
        await SqliteChannelEventWriter.AppendPermissionChangedToAllAsync(database, cancellationToken);
        await database.SaveChannelChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<(Guid ActorId, string? RoleName)> RequireAssignmentAsync(Guid actorId, Guid userId, Guid roleId,
        Guid? administrationSessionId, CancellationToken cancellationToken)
    {
        actorId = await LockAssignmentProfilesAsync(actorId, userId, administrationSessionId, cancellationToken);
        if (administrationSessionId is { } sessionId)
            actorId = await AdministrationStoreAccess.RequireAsync(database, sessionId, ChannelPermission.ManageRoles,
                TimeProvider.System, cancellationToken);
        if (!AdministrationPolicy.IsAssignableRole(roleId))
            throw new TextChannelException("Forbidden", "System role assignments cannot be changed.");
        var role = await database.Roles.AsNoTracking().Where(x => x.Id == roleId)
            .Select(x => new { x.Name, x.IncomingWebhookId }).SingleOrDefaultAsync(cancellationToken);
        if (role?.IncomingWebhookId is not null || await database.Users.AnyAsync(
                x => x.Id == userId && (x.BotInstallationId != null || x.IncomingWebhookId != null),
                cancellationToken))
            throw new TextChannelException("Forbidden", "Bot membership is managed by its integration.");
        await new AdministrationProtection(database).RequireAssignmentAsync(actorId, userId, roleId, cancellationToken);
        return (actorId, role?.Name);
    }

    private async Task<Guid> LockAssignmentProfilesAsync(Guid actorId, Guid userId,
        Guid? administrationSessionId, CancellationToken cancellationToken)
    {
        await AdministrationStoreAccess.LockSettingsAsync(database, cancellationToken);
        if (administrationSessionId is { } sessionId)
        {
            var session = await database.AuthSessions.AsNoTracking()
                .SingleOrDefaultAsync(value => value.Id == sessionId, cancellationToken)
                ?? throw new SessionRevokedException();
            actorId = session.UserId;
        }

        await SessionMutationAccess.LockUsersAsync(database, [actorId, userId], cancellationToken);
        return actorId;
    }
}
