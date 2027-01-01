using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Channels;

/// <summary>Persists channel role overwrites with validation and optimistic version checks.</summary>
public sealed class SqliteChannelOverwriteStore(RokatDbContext database) : IChannelOverwriteStore
{
    public async Task<ChannelOverwriteRecord> UpsertAsync(Guid actorId, Guid channelId, Guid roleId,
        ChannelPermission allow,
        ChannelPermission deny, long expectedVersion = 0,
        Guid? administrationSessionId = null, CancellationToken cancellationToken = default)
    {
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        var (actor, roleName) = await RequireOverwriteAccessAsync(actorId, channelId, roleId,
            administrationSessionId, cancellationToken);
        var channel = await database.Channels.SingleOrDefaultAsync(x => x.Id == channelId, cancellationToken);
        if (channel is null || roleName is null)
            throw new TextChannelException("ChannelNotFound", "The channel or role was not found.");

        if (channel.IsAfk || channel.Type == ChannelType.ForumPost)
            throw new TextChannelException("Forbidden", "The AFK room cannot be configured.");
        var overwrite = await database.ChannelRoleOverwrites.SingleOrDefaultAsync(
            x => x.ChannelId == channelId && x.RoleId == roleId, cancellationToken);
        try
        {
            if (overwrite is null)
            {
                if (expectedVersion != 0)
                    throw new TextChannelException("PermissionRevisionConflict", "The overwrite does not exist.");
                overwrite = ChannelRuleErrors.Apply(() => new ChannelRoleOverwrite(channelId, roleId, allow, deny));
                database.ChannelRoleOverwrites.Add(overwrite);
            }
            else
            {
                if (expectedVersion < 1 || overwrite.Version != expectedVersion)
                    throw new TextChannelException("PermissionRevisionConflict",
                        "The overwrite changed since it was loaded.");
                overwrite.Update(allow, deny);
            }

            SqliteChannelEventWriter.AppendPermissionChanged(database, channel);
            SqliteAuditWriter.Append(database, actor, $"OverwriteSet:{roleId:D}", channelId, roleName);
            await database.SaveChannelChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (ArgumentException exception)
        {
            throw new TextChannelException("OverwriteInvalid", exception.Message, exception);
        }

        return new ChannelOverwriteRecord(channelId, roleId, overwrite.AllowMask, overwrite.DenyMask,
            overwrite.Version);
    }

    public async Task DeleteAsync(Guid actorId, Guid channelId, Guid roleId, long expectedVersion,
        Guid? administrationSessionId = null,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        var (actor, roleName) = await RequireOverwriteAccessAsync(actorId, channelId, roleId,
            administrationSessionId, cancellationToken);
        if (await database.Channels.AsNoTracking()
                .AnyAsync(x => x.Id == channelId && (x.IsAfk || x.Type == ChannelType.ForumPost), cancellationToken))
            throw new TextChannelException("Forbidden", "The AFK room cannot be configured.");
        if (expectedVersion < 1)
            throw new TextChannelException("PermissionRevisionConflict", "The overwrite version is invalid.");
        var overwrite = await database.ChannelRoleOverwrites.SingleOrDefaultAsync(
            x => x.ChannelId == channelId && x.RoleId == roleId, cancellationToken);
        if (overwrite is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        if (overwrite.Version != expectedVersion)
            throw new TextChannelException("PermissionRevisionConflict", "The overwrite changed since it was loaded.");
        var channel = await database.Channels.SingleAsync(x => x.Id == channelId, cancellationToken);
        database.ChannelRoleOverwrites.Remove(overwrite);
        SqliteAuditWriter.Append(database, actor, $"OverwriteDeleted:{roleId:D}", channelId, roleName);
        SqliteChannelEventWriter.AppendPermissionChanged(database, channel);
        await database.SaveChannelChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<(Guid ActorId, string? RoleName)> RequireOverwriteAccessAsync(Guid actorId, Guid channelId,
        Guid roleId, Guid? administrationSessionId, CancellationToken cancellationToken)
    {
        if (administrationSessionId is { } sessionId)
            actorId = await AdministrationStoreAccess.RequireAsync(database, sessionId,
                ChannelPermission.ManageChannels, TimeProvider.System, cancellationToken);
        else
            await new ChannelAuthorizationService(new SqliteChannelAuthorizationStore(database))
                .RequireAccessManagementAsync(actorId, channelId, cancellationToken);

        var role = await database.Roles.AsNoTracking().Where(x => x.Id == roleId)
            .Select(x => new { x.Name, x.IncomingWebhookId }).SingleOrDefaultAsync(cancellationToken);
        if (role?.IncomingWebhookId is not null)
            throw new TextChannelException("Forbidden", "Bot role access is managed by its integration.");
        if (administrationSessionId.HasValue)
            await new AdministrationProtection(database).RequireAccessManagementAsync(actorId, channelId,
                cancellationToken);
        return (actorId, role?.Name);
    }
}
