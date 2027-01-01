using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Application.Security;
using Rokat.Infrastructure.Bots;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Removes an attachment together with the message revision, tombstone cleanup and durable chat delivery.</summary>
public sealed class SqliteMessageAttachmentRemovalStore(
    RokatDbContext database,
    ChannelAuthorizationService authorization,
    TimeProvider? clock = null)
{
    public async Task<Guid> RemoveAsync(SessionPrincipal actor, Guid attachmentId,
        CancellationToken cancellationToken = default)
    {
        var actorId = actor.UserId;
        using var lease = await FileReferenceGate.EnterAsync(cancellationToken);
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        await Security.SessionMutationAccess.RequireAsync(database, actor,
            clock ?? TimeProvider.System, cancellationToken);
        var target = from link in database.MessageAttachments
                     join owner in database.Messages on link.MessageId equals owner.Id
                     where link.AttachmentId == attachmentId
                     select new { Attachment = link, Message = owner };
        // Read only the channel ID until the lock is held. An author can edit the message while we wait.
        var channelId = await target.Select(x => (Guid?)x.Message.ChannelId).SingleOrDefaultAsync(cancellationToken)
            ?? throw new TextChannelException("FileNotFound", "The attachment was not found.");
        await ForumMessageAccess.LockParentAsync(database, channelId, cancellationToken);
        await database.LockChannelSequenceAsync(channelId, cancellationToken);
        var current = await target.SingleOrDefaultAsync(x => x.Message.ChannelId == channelId, cancellationToken)
            ?? throw new TextChannelException("FileNotFound", "The attachment was not found.");
        var attachment = current.Attachment;
        var message = current.Message;
        var permissions = await authorization.GetEffectiveAsync(actorId, message.ChannelId, cancellationToken);
        var server = await authorization.GetServerPermissionsAsync(actorId, cancellationToken);
        var channel = await database.Channels.SingleAsync(x => x.Id == message.ChannelId, cancellationToken);
        await ForumMessageAccess.RequireWriteAsync(database, channel, permissions, cancellationToken);
        ChannelRuleErrors.Apply(() => message.RequireAttachmentRemoval(actorId, permissions.Permissions, server,
            channel.IsArchived));
        await new AdministrationProtection(database).RequireAsync(actorId, message.AuthorId, true,
            cancellationToken);
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var remaining = await database.MessageAttachments.AsNoTracking()
            .AnyAsync(x => x.MessageId == message.Id && x.AttachmentId != attachmentId, cancellationToken);
        ChannelRuleErrors.Apply(() => message.AttachmentRemoved(remaining, now));
        database.MessageAttachments.Remove(attachment);
        var deletion = new SqliteMessageDeletionEffects(database);
        if (message.IsDeleted)
            await deletion.RemoveRelationsAsync(channel, message.Id, now, true,
                false, cancellationToken);

        // Flush the removed attachment before projecting the committed message snapshot.
        await database.SaveChannelChangesAsync(cancellationToken);
        if (message.BotSourceId.HasValue)
            await PublicBotAttachmentReferences.RemoveDetachedAsync(database, [message], cancellationToken);
        var projection =
            await new SqliteTextMessageProjection(database, clock).ProjectAsync(message, actorId, cancellationToken);
        var payload = JsonSerializer.Serialize(SqliteTextMessageProjection.Snapshot(projection));
        await ForumMessageAccess.AppendActivityAsync(database, channel, projection, false, now, cancellationToken);
        deletion.AppendEvent(channel, message.Id,
            message.IsDeleted ? ChannelEventType.MessageDeleted : ChannelEventType.MessageEdited, now, payload);
        if (message.IsDeleted)
            await deletion.RedactReceiptsAsync(message.Id, payload, cancellationToken);
        await database.SaveChannelChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return attachment.FileId;
    }
}
