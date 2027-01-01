using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Domain.Channels;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Enforces topic lifecycle for every reused message command and records parent-forum activity atomically.</summary>
internal static class ForumMessageAccess
{
    internal static async Task LockParentAsync(RokatDbContext db, Guid scopeId, CancellationToken ct)
    {
        var parent = await db.Channels.AsNoTracking().Where(x => x.Id == scopeId && x.Type == ChannelType.ForumPost)
            .Select(x => x.ParentId).SingleOrDefaultAsync(ct);
        if (parent.HasValue) await db.LockChannelSequenceAsync(parent.Value, ct);
    }

    /// <summary>Locks distinct parents before topics and refreshes the bounded channel batch used by cleanup events.</summary>
    internal static async Task<Dictionary<Guid, Channel>> LoadCleanupChannelsAsync(RokatDbContext db,
        Guid[] scopeIds, CancellationToken ct)
    {
        if (scopeIds.Length == 0) return [];
        var scopes = await db.Channels.AsNoTracking().Where(x => scopeIds.Contains(x.Id)).ToListAsync(ct);
        var parentIds = scopes.Where(x => x is { Type: ChannelType.ForumPost, ParentId: not null })
            .Select(x => x.ParentId!.Value).Distinct().Order().ToArray();
        var snapshots = scopes;
        if (!db.Database.IsSqlite())
        {
            // MariaDB allocates forum and topic sequences under the same parent-first row-lock order
            // as ordinary message commands. Refresh snapshots only after all locks have been acquired.
            foreach (var id in parentIds.Concat(scopeIds.Order()).Distinct())
                await db.LockChannelSequenceAsync(id, ct);
            var allIds = scopeIds.Concat(parentIds).ToArray();
            snapshots = await db.Channels.AsNoTracking().Where(x => allIds.Contains(x.Id)).ToListAsync(ct);
        }
        else if (parentIds.Length > 0)
        {
            // The SQLite mutation transaction already holds the database write gate.
            snapshots.AddRange(await db.Channels.AsNoTracking().Where(x => parentIds.Contains(x.Id)).ToListAsync(ct));
        }

        // Enumerating Entries runs change detection over the whole context.
        var trackedChannels = db.ChangeTracker.Entries<Channel>().ToDictionary(entry => entry.Entity.Id);
        return snapshots.Select(snapshot =>
        {
            if (!trackedChannels.TryGetValue(snapshot.Id, out var tracked)) return db.Attach(snapshot).Entity;
            tracked.CurrentValues.SetValues(snapshot);
            tracked.OriginalValues.SetValues(snapshot);
            tracked.State = EntityState.Unchanged;
            return tracked.Entity;
        }).ToDictionary(x => x.Id);
    }

    internal static async Task RequireWriteAsync(RokatDbContext db, Channel channel,
        EffectiveChannelPermissions permissions, CancellationToken ct, bool deleting = false,
        bool sending = false)
    {
        if (channel.Type != ChannelType.ForumPost) return;
        var (post, forum) = await ReadWriteFactsAsync(db, channel.Id, ct);
        RequireWrite(post, forum, permissions, deleting, sending);
    }

    /// <summary>Rejects moderation mutations in archived topics without changing ordinary channel rules.</summary>
    internal static async Task RequireTopicNotArchivedAsync(RokatDbContext db, Channel channel, CancellationToken ct)
    {
        if (channel.Type != ChannelType.ForumPost) return;
        var (post, forum) = await ReadWriteFactsAsync(db, channel.Id, ct);
        if (post.ArchivedAt.HasValue || forum.IsArchived)
            throw new TextChannelException("ArchivedChannel", "Restore the topic before changing it.");
    }

    /// <summary>Reads current rights after topic lifecycle facts, without treating a read-committed transaction as a snapshot.</summary>
    internal static async Task<EffectiveChannelPermissions> ReadWriteAccessAsync(RokatDbContext db,
        IChannelAuthorizationStore authorization, Guid actorId, Channel channel, CancellationToken ct,
        bool deleting = false)
    {
        if (channel.Type != ChannelType.ForumPost)
            return await authorization.GetEffectiveAsync(actorId, channel.Id, ct);
        var (post, forum) = await ReadWriteFactsAsync(db, channel.Id, ct);
        var permissions = await authorization.GetEffectiveAsync(actorId, channel.Id, ct);
        RequireWrite(post, forum, permissions, deleting);
        return permissions;
    }

    private static async Task<(ForumPost Post, Channel Forum)> ReadWriteFactsAsync(RokatDbContext db, Guid channelId,
        CancellationToken ct)
    {
        var post = await db.ForumPosts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == channelId, ct)
                   ?? throw new TextChannelException("ChannelNotFound", "The topic was not found.");
        var forum = await db.Channels.AsNoTracking().SingleOrDefaultAsync(x => x.Id == post.ForumId, ct)
                    ?? throw new TextChannelException("ChannelNotFound", "The forum was not found.");
        return (post, forum);
    }

    private static void RequireWrite(ForumPost post, Channel forum, EffectiveChannelPermissions permissions,
        bool deleting, bool sending = false)
    {
        if (!permissions.Has(ChannelPermission.ViewChannel | ChannelPermission.ReadForumHistory))
            throw new TextChannelException("Forbidden", "The topic cannot be read.");
        if (forum.IsArchived)
            throw sending
                ? new TextChannelException("Forbidden", "The message cannot be sent to this channel.")
                : new TextChannelException("ArchivedChannel", "The forum is archived.");
        if (post.ArchivedAt.HasValue)
            throw sending
                ? new TextChannelException("Forbidden", "The message cannot be sent to this channel.")
                : new TextChannelException("ArchivedChannel", "Restore the topic before changing its messages.");
        if (deleting) return;
        if (!post.AllowsReplyFrom(permissions.Permissions))
            throw new TextChannelException("Forbidden", "The topic is locked.");
    }

    internal static async Task AppendActivityAsync(RokatDbContext db, Channel channel, TextMessageRecord? message,
        bool publish, DateTimeOffset now, CancellationToken ct)
    {
        if (channel.Type != ChannelType.ForumPost) return;
        var post = await db.ForumPosts.SingleAsync(x => x.Id == channel.Id, ct);
        var forum = await db.Channels.SingleAsync(x => x.Id == post.ForumId, ct);
        if (publish)
        {
            await RequireQuotaAsync(db, post.Id, ct);
            post.RecordPublication(now);
        }

        // An edit refreshes mention recipients without publishing the message again.
        if (!publish && message is { IsDeleted: false })
            Append(db, forum, post.Id, null, now, editedMessageId: message.MessageId);
        else
            Append(db, forum, post.Id, message, now);
    }

    internal static async Task RequireQuotaAsync(RokatDbContext db, Guid? activatingPostId, CancellationToken ct)
    {
        if (activatingPostId.HasValue && await db.ForumPosts.AsNoTracking()
                .AnyAsync(x => x.Id == activatingPostId && x.ArchivedAt == null, ct)) return;
        var locked = await db.ForumQuotaState.Where(x => x.Id == 1)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Revision, x => x.Revision), ct);
        if (locked == 0)
        {
            db.ForumQuotaState.Add(new ForumQuotaState());
            await db.SaveChannelChangesAsync(ct);
        }

        if (await db.ForumPosts.CountAsync(x => x.ArchivedAt == null && x.Id != activatingPostId, ct) >=
            db.ForumLimits.MaximumActivePosts)
            throw new TextChannelException("ForumPostLimitReached",
                "The server's active forum topic limit has been reached.");
    }

    internal static void Append(RokatDbContext db, Channel forum, Guid? postId, TextMessageRecord? message,
        DateTimeOffset now, bool postDeleted = false, Guid? editedMessageId = null)
    {
        var entry = new EventLog(Guid.NewGuid(), forum.Id, forum.AdvanceEventSequence(), ChannelEventType.ForumChanged,
            message?.MessageId, now, now.AddHours(24), JsonSerializer.Serialize(new ForumActivityPayload(postId,
                message is null ? null : SqliteTextMessageProjection.Snapshot(message), postDeleted, editedMessageId)));
        db.EventLog.Add(entry);
        db.OutboxEntries.Add(new OutboxEntry(entry.EventId, now));
    }
}
