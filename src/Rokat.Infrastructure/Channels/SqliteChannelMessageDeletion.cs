using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Security;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

internal enum MessageCommandReceiptScope
{
    Message,
    Channel
}

/// <summary>Removes chat and profile state for permanently deleted channels inside the caller's transaction.</summary>
internal sealed class SqliteChannelMessageDeletion(RokatDbContext database)
{
    public async Task DeleteAsync(IReadOnlyCollection<Guid> channelIds,
        MessageCommandReceiptScope receiptScope, bool clearIncomingReplies, Guid? preserveEventScope,
        CancellationToken cancellationToken)
    {
        if (channelIds.Count == 0) return;

        // A whole-forum deletion initially locks only the parent. Serialize every removed scope with profile writes.
        if (!database.Database.IsSqlite())
            await database.Channels.Where(channel => channelIds.Contains(channel.Id))
                .ExecuteUpdateAsync(setters => setters.SetProperty(channel => channel.Version, channel => channel.Version),
                    cancellationToken);
        await database.Set<ProfileReadPosition>().Where(row => channelIds.Contains(row.ScopeId))
            .ExecuteDeleteAsync(cancellationToken);
        await database.Set<ProfileChannelPreference>().Where(row => channelIds.Contains(row.ScopeId))
            .ExecuteDeleteAsync(cancellationToken);

        var messages = database.Messages.Where(message => channelIds.Contains(message.ChannelId));
        var messageIds = messages.Select(message => message.Id);
        await database.MessageAttachments.Where(attachment => messageIds.Contains(attachment.MessageId))
            .ExecuteDeleteAsync(cancellationToken);
        await database.MessageReactions.Where(reaction => messageIds.Contains(reaction.MessageId))
            .ExecuteDeleteAsync(cancellationToken);
        await database.MessagePins.Where(pin => channelIds.Contains(pin.ChannelId)).ExecuteDeleteAsync(cancellationToken);
        await database.ChatFeatureReceipts.Where(receipt => messageIds.Contains(receipt.MessageId))
            .ExecuteDeleteAsync(cancellationToken);

        if (receiptScope == MessageCommandReceiptScope.Channel)
            await database.MessageCommandReceipts.Where(receipt => channelIds.Contains(receipt.ChannelId))
                .ExecuteDeleteAsync(cancellationToken);
        else
            await database.MessageCommandReceipts.Where(receipt => messageIds.Contains(receipt.MessageId))
                .ExecuteDeleteAsync(cancellationToken);

        await database.ReactionCommandReceipts.Where(receipt => channelIds.Contains(receipt.ChannelId))
            .ExecuteDeleteAsync(cancellationToken);

        if (preserveEventScope is { } parentScope)
        {
            await database.EventLog.Where(entry => channelIds.Contains(entry.ScopeId))
                .ExecuteDeleteAsync(cancellationToken);
            await database.EventLog
                .Where(entry => entry.ScopeId == parentScope && entry.MessageId.HasValue &&
                                messageIds.Contains(entry.MessageId.Value))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(entry => entry.MessageId, (Guid?)null)
                    .SetProperty(entry => entry.Payload, (string?)null), cancellationToken);
        }
        else
        {
            await database.EventLog
                .Where(entry => channelIds.Contains(entry.ScopeId) ||
                                (entry.MessageId.HasValue && messageIds.Contains(entry.MessageId.Value)))
                .ExecuteDeleteAsync(cancellationToken);
        }

        var replies = clearIncomingReplies
            ? database.Messages.Where(message => channelIds.Contains(message.ChannelId) ||
                                                  (message.ReplyToMessageId.HasValue &&
                                                   messageIds.Contains(message.ReplyToMessageId.Value)))
            : messages;
        await replies.Where(message => message.ReplyToMessageId != null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(message => message.ReplyToMessageId, (Guid?)null),
                cancellationToken);

        await messages.ExecuteDeleteAsync(cancellationToken);
    }
}
