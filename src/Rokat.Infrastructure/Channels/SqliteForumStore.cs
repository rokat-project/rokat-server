using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Application.Security;
using Rokat.Domain.Bots;
using Rokat.Domain.Channels;
using Rokat.Domain.Files;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Moderation;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;
using DEvent = Rokat.Domain.Channels.ChannelEventType;
using DPermission = Rokat.Domain.Channels.ChannelPermission;
using DType = Rokat.Domain.Channels.ChannelType;

namespace Rokat.Infrastructure.Channels;

/// <summary>Persists forum publication and lifecycle changes together with existing messages, receipts and realtime outbox.</summary>
public sealed partial class SqliteForumStore(
    RokatDbContext database,
    IChannelAuthorizationStore authorization,
    TimeProvider? clock = null) : IForumStore
{
    private const int MaximumSearchRowsPerPage = 512;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private const DPermission Read = DPermission.ViewChannel | DPermission.ReadForumHistory;

    public async Task<ForumSettingsDto> GetSettingsAsync(Guid userId, Guid forumId, CancellationToken ct)
    {
        await RequireForumAsync(userId, forumId, DPermission.ViewChannel, false, ct);
        var settings = await database.ForumSettings.AsNoTracking().SingleOrDefaultAsync(x => x.ForumId == forumId, ct)
                       ?? new ForumSettings(forumId);
        return Map(settings);
    }

    public async Task<ForumSettingsDto> UpdateSettingsAsync(SessionPrincipal actor, Guid forumId,
        UpdateForumSettingsRequest request, CancellationToken ct)
    {
        await using var transaction = await database.BeginChannelMutationAsync(ct);
        await Bots.BotResourceAccess.RequireMutationAsync(database, actor, forumId, "forums.manage",
            "channels.settings", _clock, ct);
        await database.LockChannelSequenceAsync(forumId, ct);
        await MemberTimeoutAccess.RequireAsync(database, actor.UserId, _clock, ct);
        var (forum, management) = await ReadAuthorizedForumAsync(actor.UserId, forumId, DPermission.ViewChannel,
            false, ct);
        if (!management.Has(DPermission.ManageChannel) && !management.Has(DPermission.ManageChannels))
            throw new TextChannelException("Forbidden", "Managing this forum is not permitted.");
        var hash = Hash(new { Operation = "Settings", forumId, Request = request });
        var settings = await database.ForumSettings.SingleOrDefaultAsync(x => x.ForumId == forumId, ct);
        if (settings is null)
        {
            settings = new ForumSettings(forumId);
            database.ForumSettings.Add(settings);
        }

        if (!await SeenAsync(actor.UserId, request.RequestId, hash, ct))
        {
            await ServerEmojiReference.RequireAsync(database, request.DefaultReactionEmoji, ct);
            ChannelRuleErrors.Apply(() => settings.Update(request.Guidelines ?? string.Empty,
                (int)request.DefaultSortOrder,
                request.DefaultReactionEmoji, request.DefaultAutoArchiveMinutes, request.ExpectedVersion,
                request.AvailableTags));
            var topics = await database.ForumPosts.Where(x => x.ForumId == forumId &&
                x.AutoArchiveMinutes != settings.DefaultAutoArchiveMinutes).ToListAsync(ct);
            foreach (var topic in topics)
                topic.ApplyArchiveInterval(settings.DefaultAutoArchiveMinutes);
            Receipt(actor.UserId, request.RequestId, forumId, null, hash);
            SqliteChannelEventWriter.Append(database, forum, DEvent.ChannelChanged);
            ForumMessageAccess.Append(database, forum, null, null, _clock.GetUtcNow());
            SqliteAuditWriter.Append(database, actor.UserId, "ForumSettingsChanged", forumId);
        }

        await database.SaveChannelChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Map(settings);
    }

    public async Task<ForumPostPage> ListAsync(Guid userId, Guid forumId, ForumSortOrder? sort, string? query,
        bool? archived, string? cursor, int limit, CancellationToken ct, string? tag = null,
        ForumSortDirection direction = ForumSortDirection.Descending)
    {
        await using var snapshot = await database.BeginReadSnapshotAsync(ct);
        await RequireForumAsync(userId, forumId, Read, false, ct);
        var order = sort ?? (ForumSortOrder)(await database.ForumSettings.AsNoTracking()
            .Where(x => x.ForumId == forumId).Select(x => (int?)x.DefaultSortOrder).SingleOrDefaultAsync(ct) ?? 0);
        if (!Enum.IsDefined(order) || !Enum.IsDefined(direction))
            throw new TextChannelException("InvalidRequest", "The forum sort is invalid.");
        var ascending = direction == ForumSortDirection.Ascending;
        var fingerprint = Hash(new
        { forumId, order, direction, query, archived, tag = tag?.ToUpperInvariant() });
        ForumCursor? after = null;
        if (cursor is not null)
        {
            try
            {
                after = JsonSerializer.Deserialize<ForumCursor>(Convert.FromBase64String(cursor));
            }
            catch (Exception exception) when (exception is FormatException or JsonException)
            {
                throw new TextChannelException("InvalidRequest", "The forum cursor is invalid.");
            }

            if (after is null || after.Fingerprint != fingerprint)
                throw new TextChannelException("InvalidRequest", "The forum cursor belongs to another query.");
        }

        IQueryable<ForumPost> source = database.ForumPosts;
        if (after is not null && order != ForumSortOrder.ReplyCount)
        {
            var key = order switch
            {
                ForumSortOrder.CreatedAt => "p.`CreatedAt`",
                ForumSortOrder.ViewCount => "p.`ViewCount`",
                _ => "p.`LastActivityAt`"
            };
            var comparison = ascending ? ">" : "<";
            // SQL fragments come only from the enum switches; cursor values remain database parameters.
            var statement = $"SELECT p.* FROM `ForumPosts` p WHERE p.`IsPinned` < {{0}} " +
                            $"OR (p.`IsPinned` = {{0}} AND ({key} {comparison} {{1}} " +
                            $"OR ({key} = {{1}} AND p.`Id` {comparison} {{2}})))";
            source = database.ForumPosts.FromSql(
                FormattableStringFactory.Create(statement, after.Pinned, after.Time, after.Id));
        }

        source = source.AsNoTracking().Where(x => x.ForumId == forumId);
        if (archived.HasValue) source = source.Where(x => x.ArchivedAt.HasValue == archived.Value);
        if (tag is not null)
        {
            var key = ForumTags.SearchKey(tag);
            source = source.Where(x => x.TagsSearchIndex.Contains(key));
        }

        var sortByReplies = order == ForumSortOrder.ReplyCount;
        var candidates = source.Select(post => new ForumListRow
        {
            Post = post,
            Replies = sortByReplies
                ? database.Messages.Count(message =>
                    message.ChannelId == post.Id && message.Id != post.FirstMessageId && !message.IsDeleted)
                : 0
        });
        if (sortByReplies && after is { } boundary)
        {
            candidates = candidates.Where(row => (!row.Post.IsPinned && boundary.Pinned) ||
                (row.Post.IsPinned == boundary.Pinned &&
                 (ascending
                     ? row.Replies > boundary.Time ||
                       (row.Replies == boundary.Time && row.Post.Id.CompareTo(boundary.Id) > 0)
                     : row.Replies < boundary.Time ||
                       (row.Replies == boundary.Time && row.Post.Id.CompareTo(boundary.Id) < 0))));
        }

        var ordered = order switch
        {
            ForumSortOrder.CreatedAt => OrderByMetric(candidates, row => row.Post.CreatedAt, ascending),
            ForumSortOrder.ViewCount => OrderByMetric(candidates, row => row.Post.ViewCount, ascending),
            ForumSortOrder.ReplyCount => OrderByMetric(candidates, row => row.Replies, ascending),
            _ => OrderByMetric(candidates, row => row.Post.LastActivityAt, ascending)
        };
        var rows = new List<ForumPost>();
        Dictionary<Guid, int>? replyCounts = sortByReplies ? [] : null;
        var last = after;
        var scanned = 0;
        var exhausted = true;
        var scanLimit = string.IsNullOrEmpty(query) ? Math.Min(limit, MaximumSearchRowsPerPage) : MaximumSearchRowsPerPage;
        await foreach (var row in ordered.Take(scanLimit + 1).AsAsyncEnumerable().WithCancellation(ct))
        {
            if (rows.Count == limit || scanned >= scanLimit)
            {
                exhausted = false;
                break;
            }

            var post = row.Post;
            var key = order switch
            {
                ForumSortOrder.CreatedAt => post.CreatedAt.ToUnixTimeMilliseconds(),
                ForumSortOrder.ViewCount => post.ViewCount,
                ForumSortOrder.ReplyCount => row.Replies,
                _ => post.LastActivityAt.ToUnixTimeMilliseconds()
            };
            last = new ForumCursor(fingerprint, post.IsPinned, key, post.Id);
            scanned++;
            if (!(string.IsNullOrEmpty(query) || post.Title.Contains(query, StringComparison.OrdinalIgnoreCase))) continue;

            rows.Add(post);
            replyCounts?.Add(post.Id, row.Replies);
        }

        var result = await ProjectAsync(userId, rows, ct, replyCounts);
        var availableTags = await AvailableTagsAsync(forumId, ct);
        await snapshot.CommitAsync(ct);
        return new ForumPostPage(result, !exhausted,
            exhausted || last is null ? null : Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(last)),
            availableTags);
    }

    public async Task<ForumPostDto> GetAsync(Guid userId, Guid postId, CancellationToken ct)
    {
        // The view is unique for the lifetime of this post. Only the first visit needs a writer.
        if (database.Database.CurrentTransaction is not null ||
            await database.ForumPostViews.AnyAsync(view => view.PostId == postId && view.UserId == userId, ct))
            return await ReadSnapshotAsync(userId, postId, ct);
        await using var transaction = await database.BeginChannelMutationAsync(ct);
        var post = await LockPostAsync(postId, ct);
        await RequireForumAsync(userId, post.ForumId, Read, false, ct);
        var result = await ProjectAsync(userId, post, ct);
        if (!await database.ForumPostViews.AnyAsync(x => x.PostId == postId && x.UserId == userId, ct))
        {
            database.ForumPostViews.Add(new ForumPostView(postId, userId));
            post.RecordView();
            await database.SaveChannelChangesAsync(ct);
            result = result with { ViewCount = post.ViewCount };
        }

        await transaction.CommitAsync(ct);
        return result;
    }

    public async Task<ForumPostDto> ReadSnapshotAsync(Guid userId, Guid postId, CancellationToken ct)
    {
        await using var snapshot = database.Database.CurrentTransaction is null
            ? await database.BeginReadSnapshotAsync(ct)
            : null;
        var post = await database.ForumPosts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == postId, ct)
                   ?? throw new TextChannelException("ChannelNotFound", "The topic was not found.");
        await RequireForumAsync(userId, post.ForumId, Read, false, ct);
        var result = await ProjectAsync(userId, post, ct);
        if (snapshot is not null) await snapshot.CommitAsync(ct);
        return result;
    }

    private static IOrderedQueryable<ForumListRow> OrderByMetric<TKey>(IQueryable<ForumListRow> source,
        Expression<Func<ForumListRow, TKey>> key, bool ascending)
    {
        var pinned = source.OrderByDescending(row => row.Post.IsPinned);
        return ascending
            ? pinned.ThenBy(key).ThenBy(row => row.Post.Id)
            : pinned.ThenByDescending(key).ThenByDescending(row => row.Post.Id);
    }

    public async Task<ForumPostDto> CreateAsync(SessionPrincipal actor, Guid forumId, CreateForumPostRequest request,
        CancellationToken ct)
    {
        var title = ChannelRuleErrors.Apply(() => ForumPost.ValidateTitle(request.Title));
        if (request.AttachmentIds is { } attachmentIds)
            request = request with { AttachmentIds = (Guid[])[.. attachmentIds] };
        var sources = request.AttachmentIds ?? [];
        ChannelRuleErrors.Apply(() => Message.ValidateSubmission(request.Content, sources, null, null));
        using var fileLease = await FileReferenceGate.EnterAsync(ct);
        await using var transaction = await database.BeginChannelMutationAsync(ct);
        await Bots.BotResourceAccess.RequireMutationAsync(database, actor, forumId, "forums.write", "forums.create",
            _clock, ct);
        await database.LockChannelSequenceAsync(forumId, ct);
        var forum = await RequireForumAsync(actor.UserId, forumId, Read | DPermission.CreateForumPosts, true, ct);
        var fingerprint = Hash(new { Operation = "Create", forumId, Request = request });
        var receipt = await FindReceiptAsync(actor.UserId, request.RequestId, fingerprint, ct);
        if (receipt is not null)
        {
            var replay = await ReadSnapshotAsync(actor.UserId, receipt.PostId!.Value, ct);
            await transaction.CommitAsync(ct);
            return replay;
        }

        var minutes = await database.ForumSettings.Where(x => x.ForumId == forumId)
            .Select(x => (int?)x.DefaultAutoArchiveMinutes).SingleOrDefaultAsync(ct) ?? 4320;
        var tags = ChannelRuleErrors.Apply(() => ForumTags.Normalize(request.Tags, ForumTags.MaximumPostTags));
        ChannelRuleErrors.Apply(() => ForumSettings.RequireArchiveMinutes(minutes));
        await ForumMessageAccess.RequireQuotaAsync(database, null, ct);
        var permissions = await authorization.GetEffectiveAsync(actor.UserId, forumId, ct);
        if (sources.Count > 0 && !permissions.Has(DPermission.AttachFiles))
            throw new TextChannelException("Forbidden", "Attaching files is not permitted.");
        var admission = await new EfAutoModAdmission(database, authorization, _clock, AutoModBehaviorWindows.Shared)
            .CheckAsync(actor.UserId, forumId, request.RequestId,
                (string[])[title, request.Content ?? string.Empty, .. tags],
                fingerprint, false, "ForumCreate", ct);
        if (admission.Blocked)
        {
            await database.SaveChannelChangesAsync(ct);
            await transaction.CommitAsync(ct);
            admission.ThrowIfBlocked();
        }

        var links = await ResolveAttachmentsAsync(actor.UserId, forumId, sources, ct);
        var id = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var now = _clock.GetUtcNow();
        var channel = new Channel(id, DType.ForumPost, title, parent: forum);
        var post = new ForumPost(id, forumId, actor.UserId, title, messageId, minutes, now, tags);
        var clientId = request.ClientMessageId == Guid.Empty ? request.RequestId : request.ClientMessageId;
        if (await database.Messages.AnyAsync(x => x.AuthorId == actor.UserId && x.ClientMessageId == clientId, ct))
            throw new TextChannelException("Conflict", "The client message identity has already been used.");
        var message = new Message(messageId, id, actor.UserId, clientId, fingerprint, channel.AdvanceMessageSequence(),
            request.Content ?? string.Empty, now, hasAttachments: links.Count > 0,
            useMarkdown: permissions.Has(DPermission.UseMarkdown));
        database.Channels.Add(channel);
        database.ForumPosts.Add(post);
        database.Messages.Add(message);
        database.MessageAttachments.AddRange(links.Select((x, i) => new MessageAttachment(Guid.NewGuid(), messageId,
            x.FileId, i, x.DisplayName, x.ContentType)));
        Receipt(actor.UserId, request.RequestId, forumId, id, fingerprint);
        await database.SaveChannelChangesAsync(ct);
        message.SetMentions(
            await new SqliteMessageMentionResolver(database, authorization).ResolveAsync(id, message.Content, ct));
        var projected = await new SqliteTextMessageProjection(database, _clock).ProjectAsync(message, actor.UserId, ct);
        var entry = new EventLog(Guid.NewGuid(), id, channel.AdvanceEventSequence(), DEvent.MessageCreated, messageId,
            now, now.AddHours(24), JsonSerializer.Serialize(SqliteTextMessageProjection.Snapshot(projected)));
        database.EventLog.Add(entry);
        database.OutboxEntries.Add(new OutboxEntry(entry.EventId, now));
        ForumMessageAccess.Append(database, forum, id, projected, now);
        await database.SaveChannelChangesAsync(ct);
        var result = await ProjectAsync(actor.UserId, post, ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    public async Task<ForumPostDto> UpdateAsync(SessionPrincipal actor, Guid postId, UpdateForumPostRequest request,
        CancellationToken ct)
    {
        await using var transaction = await database.BeginChannelMutationAsync(ct);
        await RequireBotForumMutationAsync(actor, postId, "forums.write", "forums.edit", ct);
        await MemberTimeoutAccess.RequireAsync(database, actor.UserId, _clock, ct);
        var post = await LockPostAsync(postId, ct);
        var forum = await RequireForumAsync(actor.UserId, post.ForumId, Read, true, ct);
        var fingerprint = Hash(new { Operation = "Update", postId, Request = request });
        if (!await SeenAsync(actor.UserId, request.RequestId, fingerprint, ct))
        {
            var moderator =
                (await authorization.GetEffectiveAsync(actor.UserId, post.ForumId, ct)).Has(
                    DPermission.ManageForumPosts);
            ChannelRuleErrors.Apply(() => post.RequireEdit(actor.UserId, moderator, request.ExpectedVersion));
            await new AdministrationProtection(database).RequireAsync(actor.UserId, post.AuthorId, true,
                ct);
            if (request.PreserveThumbnail && request.ThumbnailAttachmentId.HasValue)
                throw new TextChannelException("InvalidRequest", "A preserved cover cannot specify a replacement attachment.");
            var title = ChannelRuleErrors.Apply(() => ForumPost.ValidateTitle(request.Title));
            var tags = ChannelRuleErrors.Apply(() => ForumTags.Normalize(request.Tags, ForumTags.MaximumPostTags));
            if (!string.Equals(title, post.Title, StringComparison.Ordinal) || !post.Tags.SequenceEqual(tags))
            {
                var admission =
                    await new EfAutoModAdmission(database, authorization, _clock, AutoModBehaviorWindows.Shared)
                        .CheckAsync(actor.UserId, post.Id, request.RequestId, (string[])[title, .. tags],
                            fingerprint, true,
                            "ForumTitle", ct);
                if (admission.Blocked)
                {
                    await database.SaveChannelChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    admission.ThrowIfBlocked();
                }
            }

            if (!request.PreserveThumbnail) await RequireThumbnailAsync(post, request.ThumbnailAttachmentId, ct);
            var thumbnail = request.PreserveThumbnail ? post.ThumbnailAttachmentId : request.ThumbnailAttachmentId;
            ChannelRuleErrors.Apply(() => post.Update(actor.UserId, moderator, title,
                thumbnail, request.ExpectedVersion, tags));
            var channel = await database.Channels.SingleAsync(x => x.Id == postId, ct);
            channel.Rename(title);
            Receipt(actor.UserId, request.RequestId, post.ForumId, postId, fingerprint);
            ForumMessageAccess.Append(database, forum, postId, null, _clock.GetUtcNow());
        }

        await database.SaveChannelChangesAsync(ct);
        var result = await ProjectAsync(actor.UserId, post, ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    public async Task<ForumPostDto> ChangeStateAsync(SessionPrincipal actor, Guid postId,
        ChangeForumPostStateRequest request, CancellationToken ct)
    {
        await using var transaction = await database.BeginChannelMutationAsync(ct);
        await RequireBotForumMutationAsync(actor, postId, "forums.manage",
            request.Action switch
            {
                ForumPostStateAction.Archive => "forums.archive",
                ForumPostStateAction.Close => "forums.close",
                ForumPostStateAction.Open => "forums.open",
                ForumPostStateAction.Pin => "pins.set",
                ForumPostStateAction.Unpin => "pins.unset",
                ForumPostStateAction.Restore => "forums.restore",
                _ => throw new TextChannelException("InvalidRequest", "The forum action is invalid.")
            }, ct);
        await MemberTimeoutAccess.RequireAsync(database, actor.UserId, _clock, ct);
        var post = await LockPostAsync(postId, ct);
        var forum = await RequireForumAsync(actor.UserId, post.ForumId, Read, true, ct);
        var fingerprint = Hash(new { Operation = "State", postId, Request = request });
        if (!await SeenAsync(actor.UserId, request.RequestId, fingerprint, ct))
        {
            var moderator =
                (await authorization.GetEffectiveAsync(actor.UserId, post.ForumId, ct)).Has(
                    DPermission.ManageForumPosts);
            var protection = new AdministrationProtection(database);
            await protection.RequireAsync(actor.UserId, post.AuthorId, true, ct);
            var pinned = request.Action == ForumPostStateAction.Pin
                ? await database.ForumPosts
                    .Where(x => x.ForumId == post.ForumId && x.Id != post.Id && x.IsPinned).ToArrayAsync(ct)
                : [];
            foreach (var other in pinned)
                await protection.RequireAsync(actor.UserId, other.AuthorId, true, ct);
            var wasArchived = post.ArchivedAt.HasValue;
            ChannelRuleErrors.Apply(() => post.ChangeState(actor.UserId, moderator, (int)request.Action,
                _clock.GetUtcNow(), request.ExpectedVersion));
            if (wasArchived && post.ArchivedAt is null)
                await ForumMessageAccess.RequireQuotaAsync(database, post.Id, ct);
            var now = _clock.GetUtcNow();
            foreach (var other in pinned)
            {
                other.Unpin();
                // The previous pin has a new version too. Publish it to open forum views.
                ForumMessageAccess.Append(database, forum, other.Id, null, now);
            }

            Receipt(actor.UserId, request.RequestId, post.ForumId, postId, fingerprint);
            SqliteAuditWriter.Append(database, actor.UserId, "ForumPost" + request.Action, postId);
            ForumMessageAccess.Append(database, forum, postId, null, now);
        }

        await database.SaveChannelChangesAsync(ct);
        var result = await ProjectAsync(actor.UserId, post, ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    public async Task DeleteAsync(SessionPrincipal actor, Guid postId, DeleteForumPostRequest request,
        CancellationToken ct)
    {
        using var deliveryLease = await TextEventDeliveryGate.EnterAsync(ct);
        using var fileLease = await FileReferenceGate.EnterAsync(ct);
        await using var transaction = await database.BeginChannelMutationAsync(ct);
        await RequireBotForumMutationAsync(actor, postId, "forums.manage", "forums.delete", ct, request.RequestId);
        await MemberTimeoutAccess.RequireAsync(database, actor.UserId, _clock, ct);
        var fingerprint = Hash(new { Operation = "Delete", postId, Request = request });
        var existing = await FindReceiptAsync(actor.UserId, request.RequestId, fingerprint, ct);
        if (existing is not null)
        {
            await RequireForumAsync(actor.UserId, existing.ForumId, Read | DPermission.ManageForumPosts, false, ct);
            await transaction.CommitAsync(ct);
            return;
        }

        var post = await LockPostAsync(postId, ct);
        // Profile moderators may remove an entire topic without reopening it for replies.
        // The bot moderation contract retains its existing archive restrictions.
        var forum = await RequireForumAsync(actor.UserId, post.ForumId, Read | DPermission.ManageForumPosts, actor.IsBot, ct);
        if (actor.IsBot && post.ArchivedAt.HasValue)
            throw new TextChannelException("ArchivedChannel", "Restore the topic before deleting it.");
        ChannelRuleErrors.Apply(() => post.RequireVersion(request.ExpectedVersion));
        await RequireDeletionProtectionAsync(actor.UserId, [postId], ct);
        // Remove references before messages because existing storage deliberately uses restrictive foreign keys.
        await new SqliteChannelMessageDeletion(database).DeleteAsync([postId],
            MessageCommandReceiptScope.Message, clearIncomingReplies: false, preserveEventScope: forum.Id, ct);
        foreach (var upload in await database.FileUploads.Where(x => x.ChannelId == postId).ToArrayAsync(ct))
            upload.RetireFromDeletedChannel(postId, _clock.GetUtcNow());
        await database.SaveChannelChangesAsync(ct);
        SqliteAuditWriter.Append(database, actor.UserId, "ForumPostDeleted", postId);
        await database.ForumPosts.Where(x => x.Id == postId).ExecuteDeleteAsync(ct);
        await database.Channels.Where(x => x.Id == postId).ExecuteDeleteAsync(ct);
        database.BotResourceEvents.Add(new BotResourceEvent("forums", post.ForumId, post.Id, post.Version, "Deleted",
            _clock.GetUtcNow()));
        database.Entry(post).State = EntityState.Detached;
        var trackedScope = database.ChangeTracker.Entries<Channel>().SingleOrDefault(x => x.Entity.Id == postId);
        trackedScope?.State = EntityState.Detached;
        Receipt(actor.UserId, request.RequestId, post.ForumId, postId, fingerprint);
        ForumMessageAccess.Append(database, forum, postId, null, _clock.GetUtcNow(), true);
        await database.SaveChannelChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<Guid>> DeleteForumAsync(SessionPrincipal actor, Guid forumId,
        DeleteForumRequest request,
        CancellationToken ct)
    {
        using var fileLease = await FileReferenceGate.EnterAsync(ct);
        await using var transaction = await database.BeginChannelMutationAsync(ct);
        await Bots.BotResourceAccess.RequireDeletionMutationAsync(database, actor, forumId, _clock, ct);
        await MemberTimeoutAccess.RequireAsync(database, actor.UserId, _clock, ct);
        var hash = Hash(new { Operation = "DeleteForum", forumId, Request = request });
        var deleted = await FindReceiptAsync(actor.UserId, request.RequestId, hash, ct);
        if (deleted is not null)
        {
            await transaction.CommitAsync(ct);
            return JsonSerializer.Deserialize<Guid[]>(deleted.RemovedScopesJson ?? "[]") ?? [forumId];
        }

        await database.LockChannelSequenceAsync(forumId, ct);
        var (forum, permissions) = await ReadAuthorizedForumAsync(actor.UserId, forumId, Read, false, ct);
        if (!permissions.Has(DPermission.ManageChannels) && !permissions.Has(DPermission.ManageChannel))
            throw new TextChannelException("Forbidden", "Managing this forum is not permitted.");
        if (forum.Version != request.ExpectedVersion)
            throw new TextChannelException("Conflict", "The forum has changed.");
        var topics = await database.ForumPosts.Where(x => x.ForumId == forumId)
            .Select(x => new { x.Id, x.Version }).ToArrayAsync(ct);
        var scopes = topics.Select(topic => topic.Id).Append(forumId).ToArray();
        await RequireDeletionProtectionAsync(actor.UserId, scopes, ct);
        await new SqliteChannelMessageDeletion(database).DeleteAsync(scopes,
            MessageCommandReceiptScope.Channel, clearIncomingReplies: false, preserveEventScope: null, ct);
        foreach (var upload in await database.FileUploads
                     .Where(x => x.ChannelId != null && scopes.Contains(x.ChannelId.Value)).ToArrayAsync(ct))
            upload.RetireFromDeletedChannel(upload.ChannelId!.Value, _clock.GetUtcNow());
        await database.SaveChannelChangesAsync(ct);
        SqliteAuditWriter.Append(database, actor.UserId, "ForumDeleted", forumId);
        await database.MediaRestrictions.Where(x => scopes.Contains(x.ChannelId)).ExecuteDeleteAsync(ct);
        await database.ForumPosts.Where(x => x.ForumId == forumId).ExecuteDeleteAsync(ct);
        await database.Channels.Where(x => scopes.Contains(x.Id) && x.Id != forumId).ExecuteDeleteAsync(ct);
        await database.Channels.Where(x => x.Id == forumId).ExecuteDeleteAsync(ct);
        foreach (var topic in topics)
            database.BotResourceEvents.Add(new BotResourceEvent("forums", forumId, topic.Id, topic.Version, "Deleted",
                _clock.GetUtcNow()));
        // Bulk deletion bypasses the tracked channel changes captured by SaveChanges.
        database.BotResourceEvents.Add(new BotResourceEvent("channels", forumId, forumId, forum.Version, "Deleted",
            _clock.GetUtcNow()));
        foreach (var entry in database.ChangeTracker.Entries<Channel>().Where(x => scopes.Contains(x.Entity.Id))
                     .ToArray()) entry.State = EntityState.Detached;
        foreach (var entry in database.ChangeTracker.Entries<ForumPost>().Where(x => x.Entity.ForumId == forumId)
                     .ToArray()) entry.State = EntityState.Detached;
        foreach (var entry in database.ChangeTracker.Entries<ForumSettings>().Where(x => x.Entity.ForumId == forumId)
                     .ToArray()) entry.State = EntityState.Detached;
        database.ForumCommandReceipts.Add(new ForumCommandReceipt(actor.UserId, request.RequestId, forumId, null, hash,
            _clock.GetUtcNow(),
            JsonSerializer.Serialize(scopes)));
        await database.SaveChannelChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return scopes;
    }

    public async Task ArchiveInactiveAsync(CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var candidates = await database.ForumPosts.AsNoTracking()
            .Where(x => x.ArchivedAt == null && !x.IsPinned && x.AutoArchiveAt <= now)
            .OrderBy(x => x.AutoArchiveAt).Take(256).Select(x => x.Id).ToArrayAsync(ct);
        foreach (var id in candidates)
        {
            await using var transaction = await database.BeginChannelMutationAsync(ct);
            var post = await TryLockPostAsync(id, ct);
            if (post is null)
            {
                await transaction.CommitAsync(ct);
                continue;
            }

            var version = post.Version;
            post.AutoArchive(now);
            if (version != post.Version)
            {
                var forum = await database.Channels.SingleAsync(x => x.Id == post.ForumId, ct);
                ForumMessageAccess.Append(database, forum, post.Id, null, now);
                await database.SaveChannelChangesAsync(ct);
            }

            await transaction.CommitAsync(ct);
        }
    }

    private async Task<Channel> RequireForumAsync(Guid userId, Guid id, DPermission required, bool writable,
        CancellationToken ct)
    {
        return (await ReadAuthorizedForumAsync(userId, id, required, writable, ct)).Forum;
    }

    private async Task<(Channel Forum, EffectiveChannelPermissions Permissions)> ReadAuthorizedForumAsync(
        Guid userId, Guid id, DPermission required, bool writable, CancellationToken ct)
    {
        var forum = await database.Channels.SingleOrDefaultAsync(x => x.Id == id && x.Type == DType.Forum, ct)
                    ?? throw new TextChannelException("ChannelNotFound", "The forum was not found.");
        var permissions = await authorization.GetEffectiveAsync(userId, id, ct);
        if (!permissions.Has(required))
            throw new TextChannelException("Forbidden", "The forum operation is not permitted.");
        if (writable && forum.IsArchived) throw new TextChannelException("ArchivedChannel", "The forum is archived.");
        return (forum, permissions);
    }

    private async Task<ForumPost> LockPostAsync(Guid id, CancellationToken ct)
    {
        return await TryLockPostAsync(id, ct)
               ?? throw new TextChannelException("ChannelNotFound", "The topic was not found.");
    }

    private async Task<ForumPost?> TryLockPostAsync(Guid id, CancellationToken ct)
    {
        var forumId = await database.ForumPosts.AsNoTracking().Where(x => x.Id == id).Select(x => (Guid?)x.ForumId)
            .SingleOrDefaultAsync(ct);
        if (forumId is not { } parentId) return null;
        await database.LockChannelSequenceAsync(parentId, ct);
        await database.LockChannelSequenceAsync(id, ct);
        var entry = database.ChangeTracker.Entries<ForumPost>().SingleOrDefault(x => x.Entity.Id == id);
        if (entry is { State: EntityState.Unchanged }) await entry.ReloadAsync(ct);
        return await database.ForumPosts.SingleOrDefaultAsync(x => x.Id == id, ct);
    }

    private async Task<IReadOnlyList<string>> AvailableTagsAsync(Guid forumId, CancellationToken ct)
    {
        var presets = await database.ForumSettings.AsNoTracking().Where(x => x.ForumId == forumId)
            .Select(x => x.AvailableTagsJson).SingleOrDefaultAsync(ct) ?? "[]";
        var assigned = await database.ForumPosts.AsNoTracking().Where(x => x.ForumId == forumId)
            .Select(x => x.TagsJson).Distinct().ToArrayAsync(ct);
        return (string[])[.. ForumTags.Read(presets).Concat(assigned.SelectMany(ForumTags.Read))
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private async Task RequireThumbnailAsync(ForumPost post, Guid? id, CancellationToken ct)
    {
        if (!id.HasValue) return;
        var candidate = await database.MessageAttachments.AsNoTracking()
            .Where(a => a.AttachmentId == id && database.Messages.Any(m =>
                m.Id == a.MessageId && m.ChannelId == post.Id && !m.IsDeleted &&
                (m.Id == post.FirstMessageId || m.AuthorId == post.AuthorId)))
            .Where(a => database.FileObjects.Any(file => file.FileId == a.FileId && file.State == FileObjectState.Ready))
            .Select(a => new { a.DisplayName, a.ContentType })
            .SingleOrDefaultAsync(ct);
        if (candidate is null || !FileContentKinds.CanUseAsThumbnail(candidate.DisplayName, candidate.ContentType))
            throw new TextChannelException("InvalidRequest", "The topic thumbnail is unavailable.");
    }

    private async Task<IReadOnlyList<ResolvedMessageAttachment>> ResolveAttachmentsAsync(Guid actor, Guid forumId,
        IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        MessageAttachmentReader.RequireCount(ids.Count);
        var reader = new MessageAttachmentReader(database);
        var uploads = await reader.ReadUploadSourcesAsync(actor, ids, ct, forumId);
        TextChannelException? catalogDenial = null;
        Dictionary<Guid, CatalogFile> catalogs = [];
        if (uploads.Count < ids.Count)
        {
            if (await database.Users.AsNoTracking().AnyAsync(x => x.Id == actor && x.BotInstallationId != null, ct))
                catalogDenial = new TextChannelException("BotPermissionNotGranted",
                    "Bots cannot publish arbitrary shared-catalog files.");
            else if (!(await authorization.GetServerPermissionsAsync(actor, ct)).HasFlag(DPermission.UseFileStorage))
                catalogDenial = new TextChannelException("Forbidden", "The attachment cannot be read.");
            else
                catalogs = await reader.ReadCatalogSourcesAsync(ids, uploads, ct);
        }

        // Preserve input-order errors, including an unavailable upload before a forbidden catalog source.
        var candidateUploads = catalogDenial is null
            ? uploads.Values.AsEnumerable()
            : ids.TakeWhile(uploads.ContainsKey).Select(id => uploads[id]);
        var readyFiles = await reader.ReadReadySourcesAsync(candidateUploads, catalogs.Values, ct);
        var links = new List<ResolvedMessageAttachment>(ids.Count);
        foreach (var id in ids)
        {
            uploads.TryGetValue(id, out var upload);
            if (upload is null && catalogDenial is not null) throw catalogDenial;
            links.Add(reader.IncludeSource(upload, catalogs.GetValueOrDefault(id), readyFiles,
                "The attachment is unavailable."));
        }

        return links;
    }

    private async Task RequireDeletionProtectionAsync(Guid actorId, Guid[] scopes, CancellationToken ct)
    {
        var owners = await database.ForumPosts.AsNoTracking().Where(x => scopes.Contains(x.Id))
            .Select(x => x.AuthorId)
            .Union(database.Messages.AsNoTracking().Where(x => scopes.Contains(x.ChannelId)).Select(x => x.AuthorId))
            .Union(database.MessagePins.AsNoTracking().Where(x => scopes.Contains(x.ChannelId))
                .Select(x => x.PinnedByUserId)).ToArrayAsync(ct);
        var protection = new AdministrationProtection(database);
        await protection.RequireAllAsync(actorId, owners, true, ct);
    }

    private async Task RequireBotForumMutationAsync(SessionPrincipal actor, Guid postId, string scope, string action,
        CancellationToken ct, Guid? requestId = null)
    {
        if (!actor.IsBot)
        {
            await SessionMutationAccess.RequireAsync(database, actor, _clock, ct);
            return;
        }

        var forumId = await database.ForumPosts.AsNoTracking().Where(x => x.Id == postId).Select(x => x.ForumId)
            .SingleOrDefaultAsync(ct);
        if (forumId == Guid.Empty && requestId is { } request)
            forumId = await database.ForumCommandReceipts.AsNoTracking()
                .Where(x => x.ActorId == actor.UserId && x.RequestId == request && x.PostId == postId)
                .Select(x => x.ForumId).SingleOrDefaultAsync(ct);
        if (forumId == Guid.Empty) throw new TextChannelException("ForumPostNotFound", "The topic is unavailable.");
        await Bots.BotResourceAccess.RequireMutationAsync(database, actor, forumId, scope, action, _clock, ct);
    }

    private Task<ForumCommandReceipt?> FindReceiptAsync(Guid actor, Guid request, string fingerprint,
        CancellationToken ct)
    {
        return FindReceiptCoreAsync(actor, request, fingerprint, ct);
    }

    private async Task<ForumCommandReceipt?> FindReceiptCoreAsync(Guid actor, Guid request, string fingerprint,
        CancellationToken ct)
    {
        var receipt = await database.ForumCommandReceipts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ActorId == actor && x.RequestId == request, ct);
        if (receipt is not null && receipt.Fingerprint != fingerprint)
            throw new TextChannelException("Conflict", "The command identity was already used.");
        return receipt;
    }

    private async Task<bool> SeenAsync(Guid actor, Guid request, string hash, CancellationToken ct)
    {
        return await FindReceiptAsync(actor, request, hash, ct) is not null;
    }

    private void Receipt(Guid actor, Guid request, Guid forum, Guid? post, string hash)
    {
        database.ForumCommandReceipts.Add(
            new ForumCommandReceipt(actor, request, forum, post, hash, _clock.GetUtcNow()));
    }

    private static string Hash<T>(T value)
    {
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    }

    private static ForumSettingsDto Map(ForumSettings x)
    {
        return new ForumSettingsDto(x.ForumId, x.Guidelines,
            (ForumSortOrder)x.DefaultSortOrder, x.DefaultReactionEmoji, x.DefaultAutoArchiveMinutes, x.Version,
            x.AvailableTags);
    }

    private sealed record ForumCursor(string Fingerprint, bool Pinned, long Time, Guid Id);
    private sealed record ForumListRow
    {
        public required ForumPost Post { get; init; }
        public required int Replies { get; init; }
    }
}
