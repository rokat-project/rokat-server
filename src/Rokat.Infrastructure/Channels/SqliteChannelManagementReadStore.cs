using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Loads channel overwrites and profile role assignments for authorized management views.</summary>
public sealed class SqliteChannelManagementReadStore(RokatDbContext database) : IChannelManagementReadStore
{
    public async Task<IReadOnlyList<RoleAssignmentUserRecord>> GetUsersAsync(
        CancellationToken cancellationToken = default)
    {
        return await database.Users.AsNoTracking()
            .Where(x => x.BotInstallationId == null && x.IncomingWebhookId == null && !x.IsAnonymized)
            .OrderBy(x => x.DisplayName)
            .Select(x => new RoleAssignmentUserRecord(x.Id, x.DisplayName)).ToArrayAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ChannelOverwriteRecord>> GetOverwritesAsync(Guid channelId,
        CancellationToken cancellationToken = default)
    {
        return await database.ChannelRoleOverwrites.AsNoTracking().Where(x => x.ChannelId == channelId)
            .Select(x => new ChannelOverwriteRecord(x.ChannelId, x.RoleId, x.AllowMask, x.DenyMask, x.Version))
            .ToArrayAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<UserRoleAssignmentRecord>> GetAssignmentsAsync(Guid userId,
        CancellationToken cancellationToken = default)
    {
        return await database.UserRoles.AsNoTracking().Where(x => x.UserId == userId)
            .Select(x => new UserRoleAssignmentRecord(x.UserId, x.RoleId, 1)).ToArrayAsync(cancellationToken);
    }
}
