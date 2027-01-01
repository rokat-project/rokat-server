using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Channels;

/// <summary>Removes permanent channels and detaches their children in the same transaction.</summary>
public sealed class SqliteChannelDeletionStore(RokatDbContext database) : IChannelDeletionStore
{
    public async Task<TextChannelKind?> DeleteAsync(SessionPrincipal actor, Guid channelId, long expectedVersion,
        CancellationToken ct)
    {
        using var deliveryLease = await TextEventDeliveryGate.EnterAsync(ct);
        using var fileLease = await FileReferenceGate.EnterAsync(ct);
        await using var transaction = await database.BeginChannelMutationAsync(ct);
        if (!database.Database.IsSqlite())
            await AdministrationStoreAccess.LockSettingsAsync(database, ct);
        await SessionMutationAccess.RequireAsync(database, actor, TimeProvider.System, ct);

        // Channel edits lock a child before its new parent. Take existing child locks first,
        // then verify the membership under the category lock.
        var children = await database.Channels.AsNoTracking()
            .Where(item => item.ParentId == channelId && item.Type != ChannelType.ForumPost)
            .Select(item => item.Id).OrderBy(id => id).ToArrayAsync(ct);
        foreach (var childId in children) await database.LockChannelSequenceAsync(childId, ct);
        await database.LockChannelSequenceAsync(channelId, ct);
        var channel = await database.Channels.SingleOrDefaultAsync(item => item.Id == channelId, ct);
        if (channel is null)
        {
            await transaction.CommitAsync(ct);
            return null;
        }

        if (channel.IsAfk || channel.IsTemporary || channel.Type is not
            (ChannelType.Text or ChannelType.Voice or ChannelType.Category))
            throw new TextChannelException("Forbidden", "Use the dedicated operation for this channel.");
        var protection = new AdministrationProtection(database);
        await protection.RequireChannelManagementAsync(actor.UserId, channelId, ct);
        if (channel.Version != expectedVersion)
            throw new TextChannelException("Conflict", "The channel has changed.");

        var currentChildren = await database.Channels.Where(item => item.ParentId == channelId)
            .OrderBy(item => item.Id).ToArrayAsync(ct);
        if (!children.SequenceEqual(currentChildren.Select(item => item.Id)))
            throw new TextChannelException("Conflict", "The category membership has changed.");

        if (currentChildren.Length > 0)
        {
            var access = await new SqliteChannelAuthorizationStore(database)
                .GetEffectiveBatchAsync([actor.UserId], children, ct);
            foreach (var childId in children)
            {
                var childAccess = access.GetEffective(actor.UserId, childId);
                if (!childAccess.Has(ChannelPermission.ManageChannels) && !childAccess.Has(ChannelPermission.ManageChannel))
                    throw new TextChannelException("Forbidden", "Moving every child requires channel management permission.");
            }

            // Forums inherit category access. Removing a category with overrides can change
            // that access, so only server-wide channel managers may perform that move.
            if (currentChildren.Any(item => item.Type == ChannelType.Forum) &&
                await database.ChannelRoleOverwrites.AnyAsync(item => item.ChannelId == channelId, ct))
            {
                ChannelAuthorizationService.Require(access.GetServerPermissions(actor.UserId), ChannelPermission.ManageChannels);
            }
            foreach (var child in currentChildren)
            {
                var version = child.Version;
                var changes = await ChannelAuditChanges.CaptureAsync(database, child,
                    new UpdateChannelCommand(actor.UserId, child.Id, child.Name, null, child.Position, version), null, ct);
                ChannelRuleErrors.Apply(() => child.UpdateDetails(child.Name, child.Position, null));
                SqliteAuditWriter.Append(database, actor.UserId, "ChannelUpdated", child.Id, changes);
                var announcement = await SqliteChannelEventWriter.IsAnnouncementChannelAsync(database, child, ct);
                SqliteChannelEventWriter.AppendAfterVersionChange(database, child, ChannelEventType.ChannelChanged,
                    version, announcement);
                if (child.Type == ChannelType.Forum)
                    SqliteChannelEventWriter.AppendAtCurrentVersion(database, child, ChannelEventType.PermissionChanged);
            }
        }

        var owners = await database.Messages.AsNoTracking().Where(item => item.ChannelId == channelId)
            .Select(item => item.AuthorId)
            .Union(database.MessagePins.AsNoTracking().Where(item => item.ChannelId == channelId)
                .Select(item => item.PinnedByUserId)).ToArrayAsync(ct);
        await protection.RequireAllAsync(actor.UserId, owners, true, ct);
        SqliteAuditWriter.Append(database, actor.UserId, "ChannelDeleted", channelId);
        var kind = (TextChannelKind)channel.Type;
        await new SqlitePermanentChannelDeletion(database).DeleteAsync(channel, DateTimeOffset.UtcNow, ct);
        await database.SaveChannelChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return kind;
    }
}
