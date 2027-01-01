using Microsoft.EntityFrameworkCore;
using Rokat.Domain.Channels;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Stages message tombstone relations, durable events and receipt redaction in the caller's transaction.</summary>
internal sealed class SqliteMessageDeletionEffects(RokatDbContext database)
{
    internal async Task RemoveRelationsAsync(Channel channel, Guid messageId, DateTimeOffset now,
        bool removePolls, bool removeAttachments, CancellationToken cancellationToken)
    {
        if (removePolls)
            database.MessagePolls.RemoveRange(await database.MessagePolls
                .Where(x => x.MessageId == messageId).ToArrayAsync(cancellationToken));
        database.MessageReactions.RemoveRange(await database.MessageReactions
            .Where(x => x.MessageId == messageId).ToArrayAsync(cancellationToken));
        if (removeAttachments)
            database.MessageAttachments.RemoveRange(await database.MessageAttachments
                .Where(x => x.MessageId == messageId).ToArrayAsync(cancellationToken));
        var pins = await database.MessagePins.Where(x => x.MessageId == messageId).ToArrayAsync(cancellationToken);
        database.MessagePins.RemoveRange(pins);
        if (pins.Length > 0) AppendEvent(channel, messageId, ChannelEventType.PinsChanged, now);
    }

    internal EventLog AppendEvent(Channel channel, Guid messageId, ChannelEventType type,
        DateTimeOffset now, string? payload = null)
    {
        var entry = new EventLog(Guid.NewGuid(), channel.Id, channel.AdvanceEventSequence(), type, messageId,
            now, now.AddHours(24), payload);
        database.EventLog.Add(entry);
        database.OutboxEntries.Add(new OutboxEntry(entry.EventId, now));
        return entry;
    }

    internal async Task RedactReceiptsAsync(Guid messageId, string tombstonePayload,
        CancellationToken cancellationToken)
    {
        foreach (var receipt in await database.MessageCommandReceipts.Where(x => x.MessageId == messageId)
                     .ToArrayAsync(cancellationToken))
            receipt.RedactResult(tombstonePayload);
    }
}
