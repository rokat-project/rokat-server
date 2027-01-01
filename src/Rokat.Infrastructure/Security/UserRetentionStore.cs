using Microsoft.EntityFrameworkCore;
using Rokat.Application.Files;
using Rokat.Domain.Channels;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Channels;
using Rokat.Infrastructure.Files;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Security;

/// <summary>Rechecks inactivity under profile locks and commits profile removal with durable file cleanup intents.</summary>
public sealed class UserRetentionStore(
    RokatDbContext database,
    AvatarFileStorage avatars,
    FileCatalogService files,
    TimeProvider clock)
{
    public async Task PurgeAsync(CancellationToken ct)
    {
        var settings = await database.ServerSettings.AsNoTracking().SingleAsync(ct);
        if (settings.UserRetentionDays is not { } days) return;
        var cutoff = UserRetentionPolicy.Cutoff(clock.GetUtcNow(), days);
        var candidates = await database.Users.AsNoTracking()
            .Where(user => user.BotInstallationId == null && user.Id != settings.CreatorUserId &&
                           (user.LastSeenAt ?? user.JoinedAt) < cutoff &&
                           !(user.IncomingWebhookId == null &&
                             (database.Roles.Any(role => role.Id == ChannelDefaults.EveryoneRoleId &&
                                  (role.PermissionMask & ChannelPermission.OpenAdminPanel) != 0) ||
                              database.UserRoles.Any(assignment => assignment.UserId == user.Id &&
                                  database.Roles.Any(role => role.Id == assignment.RoleId &&
                                      (role.PermissionMask & ChannelPermission.OpenAdminPanel) != 0)))) &&
                           database.ProfileCredentials.Any(credential => credential.UserId == user.Id))
            .OrderBy(user => user.LastSeenAt ?? user.JoinedAt).ThenBy(user => user.Id)
            .Select(user => user.Id).Take(16).ToArrayAsync(ct);
        foreach (var id in candidates)
        {
            using var previewLease = await FilePreviewGate.EnterAsync(ct);
            IReadOnlyList<Guid> cleanup;
            string? avatar;
            string? banner;
            using (await FileReferenceGate.EnterAsync(ct))
            {
                await using var transaction = await database.BeginChannelMutationAsync(ct);
                await SessionMutationAccess.LockUsersAsync(database, [id], ct);
                // An earlier request or heartbeat may have refreshed this member since candidate discovery.
                database.ChangeTracker.Clear();
                var user = await database.Users.SingleOrDefaultAsync(user => user.Id == id, ct);
                var fresh = await database.ServerSettings.AsNoTracking().SingleAsync(ct);
                if (user is null) continue;
                var isAdministrator = user.IncomingWebhookId is null &&
                                      await HasAdminPanelPermissionAsync(id, ct);
                if (!UserRetentionPolicy.ShouldRemove(user, fresh.CreatorUserId, isAdministrator,
                        fresh.UserRetentionDays, clock.GetUtcNow())) continue;
                var credential = await database.ProfileCredentials.SingleOrDefaultAsync(x => x.UserId == id, ct);
                if (credential is null) continue;

                avatar = user.AvatarStorageKey;
                banner = user.BannerStorageKey;
                var now = clock.GetUtcNow();
                foreach (var session in await database.AuthSessions.Where(x => x.UserId == id).ToArrayAsync(ct))
                    session.Revoke(now);
                database.ProfileCredentials.Remove(credential);
                database.UserRoles.RemoveRange(await database.UserRoles.Where(x => x.UserId == id).ToArrayAsync(ct));
                cleanup = await new EfStorageCleanupStore(database, avatars, clock)
                    .RemoveProfileFilesAsync(id, now, ct);
                await new Network.NetworkStore(database).RemoveUserDataAsync(id, ct);
                user.ForgetProfile();
                await database.SaveChannelChangesAsync(ct);
                await transaction.CommitAsync(ct);
            }

            // Durable file states let the normal cleanup worker retry after cancellation, disk failure or restart.
            if (avatar is not null) avatars.DeleteAfterCommit(avatar);
            if (banner is not null) avatars.DeleteAfterCommit(banner);
            foreach (var fileId in cleanup) await files.DeleteUnreferencedAsync(fileId, ct);
        }
    }

    private async Task<bool> HasAdminPanelPermissionAsync(Guid userId, CancellationToken ct)
    {
        var roleIds = database.Database.IsSqlite()
            ? await database.UserRoles.AsNoTracking().Where(assignment => assignment.UserId == userId)
                .Select(assignment => assignment.RoleId).ToArrayAsync(ct)
            : (Guid[])[.. (await database.UserRoles.FromSql(
                    $"SELECT * FROM UserRoles WHERE UserId = {userId} FOR UPDATE")
                .AsNoTracking().ToListAsync(ct)).Select(assignment => assignment.RoleId)];
        var effectiveRoleIds = roleIds.Append(ChannelDefaults.EveryoneRoleId).Distinct().Order().ToArray();
        if (database.Database.IsSqlite())
            return await database.Roles.AsNoTracking().AnyAsync(role =>
                effectiveRoleIds.Contains(role.Id) &&
                (role.PermissionMask & ChannelPermission.OpenAdminPanel) != 0, ct);

        // Role membership is stable under the user lock. Locking role rows reads current committed masks,
        // even when MariaDB's transaction snapshot predates a concurrent role update.
        foreach (var roleId in effectiveRoleIds)
        {
            var role = await database.Roles.FromSql(
                    $"SELECT * FROM Roles WHERE Id = {roleId} FOR UPDATE")
                .AsNoTracking().ToListAsync(ct);
            if (role.Any(value => (value.PermissionMask & ChannelPermission.OpenAdminPanel) != 0)) return true;
        }

        return false;
    }
}
