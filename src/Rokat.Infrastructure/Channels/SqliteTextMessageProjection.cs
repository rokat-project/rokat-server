using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Domain.Channels;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Builds current safe reply previews and recipient-specific reaction aggregates in bounded queries.</summary>
internal sealed class SqliteTextMessageProjection(RokatDbContext database, TimeProvider? clock = null)
{
    public async Task<IReadOnlyList<TextMessageRecord>> ProjectAsync(IReadOnlyList<Message> messages,
        Guid? recipientId, CancellationToken cancellationToken, bool includeSharedReplyPreviews = false,
        bool reuseSnapshotSources = false, bool? recipientIsBot = null)
    {
        if (messages.Count == 0) return [];
        var relatedAllowed = true;
        // Only history and replay know the reader type from the same database snapshot.
        if (recipientId is { } recipient && recipientIsBot is not false)
        {
            var installation = await (from user in database.Users.AsNoTracking()
                                      where user.Id == recipient && user.BotInstallationId != null
                                      join bot in database.BotInstallations.AsNoTracking() on user.BotInstallationId equals bot.Id
                                      select bot.PermissionsJson).SingleOrDefaultAsync(cancellationToken);
            relatedAllowed = installation is null ||
                             (System.Text.Json.JsonSerializer.Deserialize<string[]>(installation) ?? []).Contains(
                                 "messages.read");
        }

        var includePreviews = relatedAllowed && (recipientId.HasValue || includeSharedReplyPreviews);
        var missing = includePreviews
            ? messages.Where(x => !x.IsDeleted).Select(x => x.ReplyToMessageId).OfType<Guid>().ToHashSet()
            : [];
        var sourceMap = new Dictionary<Guid, Message>(missing.Count);
        // Only callers that read this page in the current snapshot may reuse its sources.
        // Shared outbox previews and ordinary writes still fetch current message state.
        if (reuseSnapshotSources && recipientId.HasValue && missing.Count != 0)
        {
            foreach (var message in messages)
                if (missing.Remove(message.Id)) sourceMap.Add(message.Id, message);
        }

        var sourceIds = missing.ToArray();
        var sources = sourceIds.Length == 0
            ? []
            : await database.Messages.AsNoTracking()
                .Where(x => Enumerable.Contains(sourceIds, x.Id)).ToListAsync(cancellationToken);
        foreach (var source in sources) sourceMap.Add(source.Id, source);
        var authorIds = messages.Select(x => x.AuthorId).Concat(sources.Select(x => x.AuthorId)).Distinct().ToArray();
        var users = await database.Users.AsNoTracking().Where(x => Enumerable.Contains(authorIds, x.Id))
            .Select(x => new { x.Id, x.DisplayName, x.AvatarVersion, x.BotInstallationId, x.IncomingWebhookId })
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        var messageIds = messages.Where(x => !x.IsDeleted).Select(x => x.Id).ToArray();
        var reactions = !recipientId.HasValue || !relatedAllowed || messageIds.Length == 0
            ? []
            : await database.MessageReactions.AsNoTracking()
                .Where(x => Enumerable.Contains(messageIds, x.MessageId))
                .GroupBy(x => new { x.MessageId, x.Emoji })
                .Select(group => new
                {
                    group.Key.MessageId,
                    group.Key.Emoji,
                    Count = group.Count(),
                    Mine = group.Count(x => x.UserId == recipientId.Value) > 0
                }).ToListAsync(cancellationToken);
        var attachmentMessageIds = sources.Count == 0
            ? messageIds
            : messageIds.Concat(sources.Where(source => !source.IsDeleted && messages.Any(message =>
                    !message.IsDeleted && message.ReplyToMessageId == source.Id && message.ChannelId == source.ChannelId))
                .Select(source => source.Id)).Distinct().ToArray();
        var attachmentRows = attachmentMessageIds.Length == 0
            ? []
            : await database.MessageAttachments.AsNoTracking()
                .Where(x => Enumerable.Contains(attachmentMessageIds, x.MessageId))
                .Join(database.FileObjects.AsNoTracking(), x => x.FileId, x => x.FileId,
                    (attachment, file) => new { attachment, file })
                .OrderBy(x => x.attachment.Position).ToListAsync(cancellationToken);
        var polls = recipientId.HasValue && relatedAllowed
            ? await SqliteChatFeatureStore.ProjectPollsAsync(database,
                [.. messages.Where(x => x is { IsDeleted: false, Kind: MessageKind.Poll }).Select(x => x.Id)],
                recipientId.Value, cancellationToken, clock)
            : [];
        var reactionLookup = reactions.ToLookup(x => x.MessageId);
        var attachmentLookup = attachmentRows.ToLookup(x => x.attachment.MessageId);
        return (TextMessageRecord[])[.. messages.Select(message =>
        {
            var author = users.GetValueOrDefault(message.AuthorId);
            ReplyPreviewRecord? preview = null;
            if (includePreviews && !message.IsDeleted && message.ReplyToMessageId is { } sourceId)
            {
                if (sourceMap.TryGetValue(sourceId, out var source) && source.ChannelId == message.ChannelId)
                {
                    var sourceAuthor = users.GetValueOrDefault(source.AuthorId);
                    preview = new ReplyPreviewRecord(source.Id, source.AuthorId,
                        sourceAuthor?.DisplayName ?? string.Empty,
                        sourceAuthor?.AvatarVersion ?? 0, source.IsDeleted ? null : source.Content,
                        source.IsDeleted, false, source.IsDeleted ? null : Attachments(source.Id),
                        sourceAuthor?.BotInstallationId is not null, sourceAuthor?.IncomingWebhookId is not null,
                        source.Version);
                }
                else
                {
                    preview = new ReplyPreviewRecord(sourceId, null, null, 0, null, true, true);
                }
            }

            IReadOnlyList<ReactionSummaryRecord>? summaries = recipientId.HasValue && relatedAllowed
                ? reactionLookup[message.Id].OrderBy(x => x.Emoji, StringComparer.Ordinal)
                    .Select(group => new ReactionSummaryRecord(group.Emoji, group.Count, group.Mine))
                    .ToArray()
                : null;
            return SqliteTextChannelStore.MapMessage(message,
                    message.Kind == MessageKind.AutoModAlert ? "AutoMod" : author?.DisplayName ?? string.Empty) with
            {
                AuthorAvatarVersion = message.Kind == MessageKind.AutoModAlert ? 0 : author?.AvatarVersion ?? 0,
                ReplyPreview = preview,
                Reactions = summaries,
                Attachments = message.IsDeleted ? null : Attachments(message.Id),
                Poll = polls.GetValueOrDefault(message.Id),
                IsBot = author?.BotInstallationId is not null,
                IsWebhook = author?.IncomingWebhookId is not null
            };
        })];

        IReadOnlyList<TextAttachmentRecord>? Attachments(Guid messageId)
        {
            var attachments = attachmentLookup[messageId]
                .Select(x => new TextAttachmentRecord(x.attachment.AttachmentId, x.attachment.FileId,
                    x.attachment.DisplayName, x.attachment.ContentType, x.file.Size,
                    x.file.State != Domain.Files.FileObjectState.Ready,
                    x.file.PreviewWidth, x.file.PreviewHeight, x.file.IsAnimated)).ToArray();
            return attachments.Length == 0 ? null : attachments;
        }
    }

    public async Task<TextMessageRecord> ProjectAsync(Message message, Guid? recipientId,
        CancellationToken cancellationToken)
    {
        return (await ProjectAsync([message], recipientId, cancellationToken))[0];
    }

    /// <summary>Removes derived source content and recipient flags from shared durable payloads.</summary>
    public static TextMessageRecord Snapshot(TextMessageRecord message)
    {
        return message with { ReplyPreview = null, Reactions = null, Poll = null };
    }
}
