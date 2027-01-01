using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Application.Moderation;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Domain.Files;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Bots;
using Rokat.Infrastructure.Moderation;
using Rokat.Infrastructure.Persistence;
using static Rokat.Infrastructure.Channels.SqliteTextChannelStore;

namespace Rokat.Infrastructure.Channels;

/// <summary>Commits message changes, attachment links and replay receipts together with their durable events.</summary>
internal sealed class SqliteTextMessageWriter(
    RokatDbContext database,
    IChannelAuthorizationStore authorization,
    IVoiceMessageValidator? voiceValidator,
    TimeProvider clock)
{
    public async Task<StoredMessageMutationResult> SendAsync(SessionPrincipal actor, Guid channelId,
        Guid clientMessageId, MessageSubmission submission, string originalContentHash,
        CancellationToken cancellationToken)
    {
        var userId = actor.UserId;
        EnsureUser(userId);
        var content = submission.Content;
        var attachmentIds = submission.AttachmentIds;
        var replyToMessageId = submission.ReplyToMessageId;
        var voiceDurationMilliseconds = submission.VoiceDurationMilliseconds;
        if (voiceDurationMilliseconds.HasValue)
        {
            {
                await using var snapshot = await database.BeginChannelMutationAsync(cancellationToken);
                await BotChatAccess.RequireAsync(database, actor, channelId, "messages.send", clock, cancellationToken);
                await RequireSendAccessAsync(userId, channelId, true, attachmentIds.Count > 0,
                    cancellationToken);
                // A committed retry needs no decoder and may outlive its original upload.
                var replay = await FindCommittedSendAsync(userId, channelId, clientMessageId, replyToMessageId,
                    originalContentHash, cancellationToken);
                if (replay is not null)
                {
                    await snapshot.CommitAsync(cancellationToken);
                    return new StoredMessageMutationResult(replay);
                }

                await snapshot.CommitAsync(cancellationToken);
            }

            if (voiceValidator is null) throw new InvalidOperationException("Voice validation is unavailable.");
            voiceDurationMilliseconds = await voiceValidator.ValidateAsync(attachmentIds[0], userId, channelId,
                voiceDurationMilliseconds.Value, cancellationToken);
        }

        using var fileLease = attachmentIds.Count > 0
            ? await FileReferenceGate.EnterAsync(cancellationToken)
            : null;
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        try
        {
            await BotChatAccess.RequireAsync(database, actor, channelId, "messages.send", clock, cancellationToken);
            await ForumMessageAccess.LockParentAsync(database, channelId, cancellationToken);
            await database.LockChannelSequenceAsync(channelId, cancellationToken);
            var (authorizedChannel, permissions, newsSelectionId) = await RequireSendAccessAsync(userId, channelId,
                voiceDurationMilliseconds.HasValue,
                attachmentIds.Count > 0, cancellationToken);
            if (actor.IsBot && replyToMessageId.HasValue &&
                !await BotChatAccess.HasScopeAsync(database, actor, "messages.read", cancellationToken))
                throw new TextChannelException("BotPermissionNotGranted", "Replies require messages.read.");
            var existing = await FindCommittedSendAsync(userId, channelId, clientMessageId, replyToMessageId,
                originalContentHash, cancellationToken);
            if (existing is not null)
            {
                await transaction.CommitAsync(cancellationToken);
                return new StoredMessageMutationResult(existing);
            }

            // Reuse the row authorized under the current mutation locks. Preserve an already tracked
            // instance just as a tracking query would, without issuing a second SELECT in this transaction.
            var channel = database.ChangeTracker.Entries<Channel>()
                              .Select(entry => entry.Entity).FirstOrDefault(value => value.Id == channelId)
                          ?? database.Channels.Attach(authorizedChannel).Entity;
            if (voiceDurationMilliseconds.HasValue)
            {
                // Revalidate the source and permissions after decoding outside the transaction.
                if (!await database.FileUploads.AsNoTracking().AnyAsync(x =>
                        x.UploadId == attachmentIds[0] && x.UserId == userId && x.ChannelId == channelId &&
                        x.Purpose == FileUploadPurpose.VoiceMessage && x.State == FileUploadState.Completed &&
                        x.FileId != null, cancellationToken))
                    throw new TextChannelException("FileSourceUnavailable", "The voice upload is unavailable.");
            }
            else if (attachmentIds.Count > 0 &&
                     await database.FileUploads.AnyAsync(x => attachmentIds.Contains(x.UploadId) &&
                                                              x.Purpose == FileUploadPurpose.VoiceMessage,
                         cancellationToken))
            {
                throw new TextChannelException("MessageInvalid", "Voice uploads must be published as voice messages.");
            }

            if (replyToMessageId.HasValue && !await database.Messages.AsNoTracking().AnyAsync(
                    x => x.Id == replyToMessageId && x.ChannelId == channelId, cancellationToken))
                throw new TextChannelException("MessageInvalid", "The reply target is invalid.");
            var attachments = await ResolveAttachmentsAsync(userId, channelId, attachmentIds, cancellationToken);
            var moderation = await new EfAutoModAdmission(database, authorization, clock).CheckAsync(userId,
                channelId, clientMessageId, content, originalContentHash, false, ct: cancellationToken);
            if (moderation.Blocked)
            {
                await database.SaveChannelChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                moderation.ThrowIfBlocked();
            }

            var messageSequence = channel.AdvanceMessageSequence();
            var eventSequence = channel.AdvanceEventSequence();
            var now = clock.GetUtcNow();
            var message = new Message(Guid.NewGuid(), channelId, userId, clientMessageId,
                originalContentHash, messageSequence, content, now, replyToMessageId, attachments.Count > 0,
                voiceDurationMilliseconds.HasValue ? MessageKind.Voice : MessageKind.Text, voiceDurationMilliseconds,
                permissions.Has(ChannelPermission.UseMarkdown));
            message.SetMentions(await new SqliteMessageMentionResolver(database, authorization)
                .ResolveAsync(channelId, message.Content, cancellationToken,
                    await BotChatAccess.HasScopeAsync(database, actor, "mentions.send", cancellationToken)));
            await NewsChatEvents.AppendMessageCreatedAsync(database, message, channel.Type, now, cancellationToken,
                selectedNewsSelectionId: newsSelectionId, selectionResolved: true);
            var eventId = Guid.NewGuid();
            var outbox = new OutboxEntry(eventId, now);
            database.Messages.Add(message);
            if (moderation.EventId is { } moderationEventId)
                database.AutoModEvents.Local.Single(x => x.Id == moderationEventId).AttachMessage(message.Id);
            database.MessageAttachments.AddRange(attachments.Select((x, position) =>
                new MessageAttachment(Guid.NewGuid(), message.Id, x.FileId, position, x.DisplayName, x.ContentType)));
            await database.SaveChannelChangesAsync(cancellationToken);
            var mappedMessage =
                await new SqliteTextMessageProjection(database, clock).ProjectAsync(message, userId, cancellationToken);
            await ForumMessageAccess.AppendActivityAsync(database, channel, mappedMessage, true, now,
                cancellationToken);
            var eventLog = new EventLog(eventId, channelId, eventSequence, ChannelEventType.MessageCreated,
                message.Id, now, now.AddHours(24),
                JsonSerializer.Serialize(SqliteTextMessageProjection.Snapshot(mappedMessage)));
            database.EventLog.Add(eventLog);
            database.OutboxEntries.Add(outbox);
            await database.SaveChannelChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new StoredMessageMutationResult(mappedMessage);
        }
        catch (AutoModException)
        {
            throw;
        }
        catch (Exception exception) when (exception is DbUpdateException or
                                              TextChannelException
        {
            Code: "Conflict", InnerException: DbUpdateConcurrencyException
        })
        {
            await transaction.RollbackAsync(CancellationToken.None);
            await transaction.DisposeAsync();
            database.ChangeTracker.Clear();
            // The concurrent command may have won before this caller's permission was revoked.
            // Its cached result is still private channel data and requires a fresh authorized snapshot.
            await using var replaySnapshot = await database.BeginChannelMutationAsync(cancellationToken);
            await BotChatAccess.RequireAsync(database, actor, channelId, "messages.send", clock, cancellationToken);
            await RequireSendAccessAsync(userId, channelId, voiceDurationMilliseconds.HasValue,
                attachmentIds.Count > 0, cancellationToken);
            var existing = await FindCommittedSendAsync(userId, channelId, clientMessageId, replyToMessageId,
                originalContentHash, cancellationToken);
            if (existing is null) throw;

            await replaySnapshot.CommitAsync(cancellationToken);
            return new StoredMessageMutationResult(existing);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            database.ChangeTracker.Clear();
            throw;
        }
    }

    private async Task<(Channel Channel, EffectiveChannelPermissions Permissions, Guid? NewsSelectionId)>
        RequireSendAccessAsync(
            Guid userId, Guid channelId,
            bool voice, bool hasAttachments, CancellationToken ct)
    {
        var projection = await database.Channels.AsNoTracking().Where(channel => channel.Id == channelId)
                             .Select(channel => new
                             {
                                 Channel = channel,
                                 NewsSelectionId = database.NewsChannelSettings.Where(setting => setting.Id == 1 &&
                                         setting.ChannelId == channel.Id)
                                     .Select(setting => (Guid?)setting.SelectionId).FirstOrDefault()
                             }).SingleOrDefaultAsync(ct)
                         ?? throw new TextChannelException("ChannelNotFound", "The channel was not found.");
        var channel = projection.Channel;
        var permissions = await authorization.GetEffectiveAsync(userId, channel.Id, ct);
        if (!permissions.Has(ChannelPermission.ViewChannel))
            throw new TextChannelException("Forbidden", "The message cannot be sent to this channel.",
                channelHidden: true);
        if (channel.IsArchived)
            throw new TextChannelException("ArchivedChannel", "The channel is archived.");
        ChannelRuleErrors.Apply(() => channel.RequireTextAvailable(false));
        if (!permissions.CanRead)
            throw new TextChannelException("Forbidden", "The channel cannot be read.");
        var canSend = ChannelPermission.ViewChannel |
                      (channel.Type == ChannelType.ForumPost
                          ? ChannelPermission.ReadForumHistory | ChannelPermission.SendForumReplies
                          : ChannelPermission.SendMessages);
        if (!permissions.Has(canSend))
            throw new TextChannelException("Forbidden", "The message cannot be sent to this channel.");
        if (channel.Type == ChannelType.ForumPost)
            await ForumMessageAccess.RequireWriteAsync(database, channel, permissions, ct, sending: true);
        switch (voice)
        {
            case true when !permissions.Has(ChannelPermission.SendVoiceMessages):
                throw new TextChannelException("Forbidden", "Voice messages are disabled in this channel.");
            case false when hasAttachments && !permissions.Has(ChannelPermission.AttachFiles):
                throw new TextChannelException("Forbidden", "The requested channel operation is not permitted.");
        }
        return (channel, permissions, projection.NewsSelectionId);
    }

    // Each caller owns a fresh authorized transaction; never cache replay data across those boundaries.
    private async Task<TextMessageRecord?> FindCommittedSendAsync(Guid userId, Guid channelId, Guid clientMessageId,
        Guid? replyToMessageId, string originalContentHash, CancellationToken cancellationToken)
    {
        var message = await database.Messages.AsNoTracking().SingleOrDefaultAsync(
            x => x.AuthorId == userId && x.ClientMessageId == clientMessageId, cancellationToken);
        if (message is null) return null;
        EnsureSameMessage(message, channelId, replyToMessageId, originalContentHash);
        return await new SqliteTextMessageProjection(database, clock).ProjectAsync(message, userId, cancellationToken);
    }

    private static void EnsureSameMessage(Message message, Guid channelId, Guid? replyToMessageId,
        string originalContentHash)
    {
        if (message.ChannelId != channelId || message.ReplyToMessageId != replyToMessageId ||
            !string.Equals(message.OriginalContentHash, originalContentHash, StringComparison.OrdinalIgnoreCase))
            throw new TextChannelException("Conflict",
                "The client message identifier was already used for another message.");
    }

    public async Task<StoredMessageMutationResult> MutateAsync(SessionPrincipal actor, Guid requestId, Guid channelId,
        Guid messageId,
        long expectedVersion, string? content, bool moderator, CancellationToken cancellationToken,
        IReadOnlyList<Guid>? removedAttachmentIds = null)
    {
        var actorId = actor.UserId;
        var removedIds = removedAttachmentIds?.Order().ToArray() ?? [];
        if (removedIds.Length > AttachmentBudget.MaximumCount || removedIds.Any(id => id == Guid.Empty) ||
            removedIds.Distinct().Count() != removedIds.Length || (content is null && removedIds.Length > 0))
            throw new TextChannelException("MessageInvalid", "The attachment removal list is invalid.");
        using var fileLease = content is null || removedIds.Length > 0
            ? await FileReferenceGate.EnterAsync(cancellationToken)
            : null;
        EnsureUser(actorId);
        if (requestId == Guid.Empty || expectedVersion < 1)
            throw new TextChannelException("MessageInvalid", "The mutation request is invalid.");
        var editing = content is not null;
        var operation = editing ? "Edit" : "Delete";
        var canonical = JsonSerializer.Serialize(new object?[]
            { operation, channelId, messageId, expectedVersion, content, moderator, removedIds });
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        try
        {
            await BotChatAccess.RequireAsync(database, actor, channelId,
                !editing && moderator ? "messages.moderate" : "messages.send", clock, cancellationToken);
            await ForumMessageAccess.LockParentAsync(database, channelId, cancellationToken);
            await database.LockChannelSequenceAsync(channelId, cancellationToken);
            var channel = await database.Channels.SingleOrDefaultAsync(x => x.Id == channelId, cancellationToken)
                          ?? throw new TextChannelException("ChannelNotFound", "The channel was not found.");
            var permissions = await authorization.GetEffectiveAsync(actorId, channel.Id, cancellationToken);
            if (!permissions.Has(ChannelPermission.ViewChannel))
                throw new TextChannelException("Forbidden", "The mutation is not permitted.", channelHidden: true);
            if (!permissions.CanRead ||
                (channel.Type is not (ChannelType.Text or ChannelType.Forum or ChannelType.ForumPost) && !channel.IsTemporary))
                throw new TextChannelException("Forbidden", "The channel cannot be read.");
            if (!editing && moderator && !permissions.Has(ChannelPermission.ManageMessages))
                throw new TextChannelException("Forbidden", "The mutation is not permitted.");
            if (channel.IsArchived && (editing || !moderator))
                throw new TextChannelException("ArchivedChannel", "The channel is archived.");
            await ForumMessageAccess.RequireWriteAsync(database, channel, permissions, cancellationToken,
                deleting: !editing);
            if (channel.Type is not (ChannelType.Text or ChannelType.ForumPost) &&
                !channel.IsTemporary)
                throw new TextChannelException("Forbidden", "The channel cannot be read.");
            var message =
                await database.Messages.SingleOrDefaultAsync(x => x.Id == messageId && x.ChannelId == channelId,
                    cancellationToken)
                ?? throw new TextChannelException("ChannelNotFound", "The message was not found.");
            if (!editing)
                await new AdministrationProtection(database).RequireAsync(actorId, message.AuthorId, true,
                    cancellationToken);

            var receipt =
                await database.MessageCommandReceipts.SingleOrDefaultAsync(
                    x => x.ActorId == actorId && x.RequestId == requestId, cancellationToken);
            if (receipt is not null)
            {
                if (receipt.Operation != operation || receipt.PayloadHash != hash)
                    throw new TextChannelException("Conflict",
                        "The request identifier was already used for another command.");
                var committed = JsonSerializer.Deserialize<TextMessageRecord>(receipt.ResultPayload)
                                ?? throw new InvalidOperationException("The durable command result is invalid.");
                // A later deletion/retention always supersedes cached content.
                var currentProjection =
                    await new SqliteTextMessageProjection(database, clock).ProjectAsync(message, actorId,
                        cancellationToken);
                if (message.IsDeleted && (!committed.IsDeleted || committed.Version < message.Version))
                    committed = currentProjection;
                else
                    committed = committed with
                    {
                        ReplyPreview = currentProjection.ReplyPreview,
                        Reactions = currentProjection.Reactions,
                        AuthorAvatarVersion = currentProjection.AuthorAvatarVersion,
                        Attachments = currentProjection.Attachments,
                        HasRemovedAttachments = currentProjection.HasRemovedAttachments
                    };
                await transaction.CommitAsync(cancellationToken);
                return new StoredMessageMutationResult(committed);
            }

            ChannelRuleErrors.Apply(() => message.RequireMutation(actorId, expectedVersion, editing, moderator));
            if (message.Kind == MessageKind.AutoModAlert && (editing || !moderator))
                throw new TextChannelException("Forbidden", "Only moderators may delete server-generated alerts.");
            if (editing)
            {
                var moderation = await new EfAutoModAdmission(database, authorization, clock).CheckAsync(actorId,
                    channelId, requestId, content!, hash, true, "MessageEdit", cancellationToken);
                if (moderation.Blocked)
                {
                    await database.SaveChannelChangesAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    moderation.ThrowIfBlocked();
                }

                if (moderation.EventId is { } moderationEventId)
                    database.AutoModEvents.Local.Single(x => x.Id == moderationEventId).AttachMessage(message.Id);
            }

            var now = clock.GetUtcNow();
            var wasDeleted = message.IsDeleted;
            if (editing)
            {
                if (content is not { } editedContent)
                    throw new InvalidOperationException("An edit operation requires message content.");
                var attachments = await database.MessageAttachments
                    .Where(x => x.MessageId == message.Id).ToArrayAsync(cancellationToken);
                var removed = attachments.Where(x => removedIds.Contains(x.AttachmentId)).ToArray();
                if (removed.Length != removedIds.Length)
                    throw new TextChannelException("MessageInvalid", "An attachment does not belong to this message.");
                ChannelRuleErrors.Apply(() => message.Edit(editedContent, now, attachments.Length > removed.Length,
                    permissions.Has(ChannelPermission.UseMarkdown),
                    removed.Length > 0));
                database.MessageAttachments.RemoveRange(removed);
                if (!message.IsDeleted)
                {
                    var canMention =
                        await BotChatAccess.HasScopeAsync(database, actor, "mentions.send", cancellationToken);
                    message.SetMentions(!canMention
                        ? MessageMentions.Empty
                        : await new SqliteMessageMentionResolver(database, authorization)
                            .ResolveAsync(channelId, message.Content, cancellationToken, canMention));
                }
            }
            else
            {
                message.Delete(now);
            }

            var deletion = new SqliteMessageDeletionEffects(database);
            if (message.IsDeleted)
                await deletion.RemoveRelationsAsync(channel, message.Id, now, true,
                    true, cancellationToken);

            // Project only persisted links so edit confirmations and durable events omit removed attachments.
            await database.SaveChannelChangesAsync(cancellationToken);
            if (!wasDeleted && message.BotSourceId.HasValue && (message.IsDeleted || removedIds.Length > 0))
                await PublicBotAttachmentReferences.RemoveDetachedAsync(database, [message], cancellationToken);
            var mapped =
                await new SqliteTextMessageProjection(database, clock).ProjectAsync(message, actorId,
                    cancellationToken);
            var payload = JsonSerializer.Serialize(SqliteTextMessageProjection.Snapshot(mapped));
            await ForumMessageAccess.AppendActivityAsync(database, channel, mapped, false, now, cancellationToken);
            if (!wasDeleted)
                deletion.AppendEvent(channel, message.Id,
                    message.IsDeleted ? ChannelEventType.MessageDeleted : ChannelEventType.MessageEdited, now, payload);

            if (message.IsDeleted) await deletion.RedactReceiptsAsync(message.Id, payload, cancellationToken);
            database.MessageCommandReceipts.Add(new MessageCommandReceipt(actorId, requestId, operation, channelId,
                messageId, hash, payload,
                now));
            await database.SaveChannelChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new StoredMessageMutationResult(mapped);
        }
        catch (AutoModException)
        {
            throw;
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            database.ChangeTracker.Clear();
            throw;
        }
    }

    private async Task<IReadOnlyList<ResolvedMessageAttachment>> ResolveAttachmentsAsync(Guid userId,
        Guid targetChannelId,
        IReadOnlyList<Guid> sourceIds, CancellationToken cancellationToken)
    {
        if (sourceIds.Count == 0) return [];
        var links = new List<ResolvedMessageAttachment>(sourceIds.Count);
        var reader = new MessageAttachmentReader(database);
        var bot = await database.BotInstallations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.BotProfileId == userId, cancellationToken);
        var botScopes = bot is null ? [] : JsonSerializer.Deserialize<string[]>(bot.PermissionsJson) ?? [];
        var uploads = await reader.ReadUploadSourcesAsync(userId, sourceIds, cancellationToken);
        var catalogs = bot is null ? await reader.ReadCatalogSourcesAsync(sourceIds, uploads, cancellationToken) : [];
        var readyFiles = await reader.ReadReadySourcesAsync(uploads.Values, catalogs.Values, cancellationToken);
        ChannelPermission? serverPermissions = null;
        foreach (var sourceId in sourceIds)
        {
            uploads.TryGetValue(sourceId, out var upload);
            if (bot is not null && (upload is null || upload.ChannelId != targetChannelId ||
                                    !botScopes.Contains("files.write")))
                throw new TextChannelException("BotPermissionNotGranted",
                    "Bot attachment publication requires an owned upload in this channel.");
            CatalogFile? catalog = null;
            if (upload is null)
            {
                if (!catalogs.TryGetValue(sourceId, out catalog))
                    throw new TextChannelException("FileSourceUnavailable", "The attachment source is unavailable.");
                serverPermissions ??= await authorization.GetServerPermissionsAsync(userId, cancellationToken);
                if ((serverPermissions.Value & ChannelPermission.UseFileStorage) != ChannelPermission.UseFileStorage)
                    throw new TextChannelException("Forbidden", "The attachment source cannot be downloaded.");
            }

            links.Add(reader.IncludeSource(upload, catalog, readyFiles, "The attachment source is unavailable."));
        }

        return links;
    }
}
