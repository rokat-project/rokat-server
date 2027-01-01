using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Security;

/// <summary>Reassigns the protected creator profile during explicit offline maintenance.</summary>
public sealed class CreatorRecoveryService(RokatDbContext database, TimeProvider? timeProvider = null)
{
    public async Task AssignAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        if (profileId == Guid.Empty)
            throw new ArgumentException("An existing profile identity is required.", nameof(profileId));
        using var writeLease = await SqliteWriteGate.EnterAsync(database, cancellationToken);
        await using var transaction = await database.Database.BeginTransactionAsync(cancellationToken);
        await database.ServerSettings.Where(settings => settings.Id == 1)
            .ExecuteUpdateAsync(setters => setters.SetProperty(settings => settings.Name, settings => settings.Name),
                cancellationToken);
        var settings = await database.ServerSettings.SingleAsync(cancellationToken);
        if (!await database.ProfileCredentials.AnyAsync(credential => credential.UserId == profileId,
                cancellationToken))
            throw new ArgumentException("The target profile does not exist or has been forgotten.", nameof(profileId));
        var oldCreator = settings.CreatorUserId;
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        await SessionMutationAccess.LockUsersAsync(database,
            oldCreator is { } old ? [old, profileId] : [profileId], cancellationToken);
        if (oldCreator is { } previous)
            foreach (var session in await database.AuthSessions.Where(session =>
                         session.UserId == previous && session.RevokedAt == null).ToListAsync(cancellationToken))
                session.Revoke(now);
        await database.UserRoles.Where(membership => membership.RoleId == ChannelDefaults.CreatorRoleId)
            .ExecuteDeleteAsync(cancellationToken);
        foreach (var entry in database.ChangeTracker.Entries<UserRole>()
                     .Where(entry => entry.Entity.RoleId == ChannelDefaults.CreatorRoleId).ToArray())
            entry.State = EntityState.Detached;
        if (!await database.Roles.AnyAsync(role => role.Id == ChannelDefaults.CreatorRoleId, cancellationToken))
            database.Roles.Add(new Role(ChannelDefaults.CreatorRoleId, ChannelDefaults.CreatorRoleName,
                ChannelDefaults.CreatorPermissions));
        settings.RecoverCreator(profileId);
        database.UserRoles.Add(new UserRole(profileId, ChannelDefaults.CreatorRoleId));
        database.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), profileId, "Maintenance.CreatorRecovered", oldCreator,
            now));
        await database.SaveChannelChangesAsync(cancellationToken);
        await SqliteChannelEventWriter.AppendPermissionChangedToAllAsync(database, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
