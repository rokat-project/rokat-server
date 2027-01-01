using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Files;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Domain.Files;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Files;
using Rokat.Infrastructure.Persistence;
using Rokat.Infrastructure.Security;

namespace Rokat.Infrastructure.Channels;

/// <summary>Applies server message retention and event-log expiry while preserving cursors.</summary>
public sealed class SqliteTextRetentionStore(RokatDbContext database)
    : ITextRetentionStore, IMessageHistoryCleanupStore
{
    private const int MaximumBatchSize = 128;

    public async Task<int> PurgeAsync(DateTimeOffset now, int batchSize, CancellationToken cancellationToken = default)
    {
        var result = await PurgeCoreAsync(now, batchSize, null, null, includePending: false, cancellationToken);
        return result.DeletedMessages + result.ExpiredEvents;
    }

    /// <summary>Runs the background cleanup, including expired pending notifications.</summary>
    public Task<MessageCleanupBatch> PurgeForWorkerAsync(DateTimeOffset now, int batchSize,
        CancellationToken cancellationToken = default) =>
        PurgeCoreAsync(now, batchSize, null, null, includePending: true, cancellationToken);

    public Task<MessageCleanupBatch> PurgeBeforeAsync(AdministrationPrincipal actor, DateTimeOffset cutoff,
        DateTimeOffset now, int batchSize, CancellationToken ct)
    {
        return PurgeCoreAsync(now, batchSize, cutoff.ToUniversalTime(), actor, includePending: false, ct);
    }

    private async Task<MessageCleanupBatch> PurgeCoreAsync(DateTimeOffset now, int batchSize,
        DateTimeOffset? requestedCutoff, AdministrationPrincipal? actor, bool includePending, CancellationToken cancellationToken)
    {
        if (batchSize <= 0) return new MessageCleanupBatch(0, 0, []);
        batchSize = Math.Min(batchSize, MaximumBatchSize);
        now = now.ToUniversalTime();
        using var deliveryLease = await TextEventDeliveryGate.EnterAsync(cancellationToken);
        using var fileLease = await FileReferenceGate.EnterAsync(cancellationToken);
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        try
        {
            var cutoff = requestedCutoff;
            var eventCutoff = now;
            if (actor is not null)
            {
                var actorId = await AdministrationStoreAccess.RequireAsync(database, actor.SessionId,
                    ChannelPermission.ManageDataRetention, TimeProvider.System, cancellationToken);
                if (actorId != actor.UserId) throw new SessionRevokedException();
            }
            else
            {
                var settings = await database.ServerSettings.AsNoTracking()
                    .Select(x => new { x.MessageRetentionDays, x.ServiceRetentionDays })
                    .SingleOrDefaultAsync(cancellationToken);
                cutoff = MessageRetentionPolicy.GetCutoff(settings?.MessageRetentionDays, now);
                eventCutoff = DataRetentionPolicy.Cutoff(now, settings?.ServiceRetentionDays ?? 1);
            }

            var messages = new List<Message>();
            if (cutoff is { } before)
                messages = await database.Messages.AsNoTracking()
                    .Where(x => !x.IsDeleted && x.CreatedAt < before)
                    .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Take(batchSize)
                    .ToListAsync(cancellationToken);

            var messageIds = messages.Select(x => x.Id).ToArray();
            Guid[] attachmentFileIds = [];
            var cleanupFileIds = new List<Guid>();
            if (messageIds.Length > 0)
            {
                if (actor is not null)
                {
                    var protection = new AdministrationProtection(database);
                    var pinAuthors = await database.MessagePins.AsNoTracking()
                        .Where(x => Enumerable.Contains(messageIds, x.MessageId)).Select(x => x.PinnedByUserId)
                        .Distinct().ToArrayAsync(cancellationToken);
                    var owners = messages.Select(x => x.AuthorId).Concat(pinAuthors).Distinct().ToArray();
                    await protection.RequireAllAsync(actor.UserId, owners, true, cancellationToken);
                }

                attachmentFileIds = await database.MessageAttachments.AsNoTracking()
                    .Where(x => Enumerable.Contains(messageIds, x.MessageId)).Select(x => x.FileId)
                    .ToArrayAsync(cancellationToken);
                var channelIds = messages.Select(x => x.ChannelId).Distinct().ToArray();
                var channels = await ForumMessageAccess.LoadCleanupChannelsAsync(database, channelIds,
                    cancellationToken);
                // Only bounded identities are materialized: one message can have arbitrarily many edit receipts.
                var receiptMessageIds = await database.MessageCommandReceipts.AsNoTracking()
                    .Where(x => Enumerable.Contains(messageIds, x.MessageId)).Select(x => x.MessageId)
                    .Distinct().ToArrayAsync(cancellationToken);
                var receiptMessages = receiptMessageIds.ToHashSet();

                await database.MessageReactions.Where(x => Enumerable.Contains(messageIds, x.MessageId))
                    .ExecuteDeleteAsync(cancellationToken);
                // Removing the poll root cascades to answer text, ballots and individual selections.
                await database.MessagePolls.Where(x => Enumerable.Contains(messageIds, x.MessageId))
                    .ExecuteDeleteAsync(cancellationToken);
                await database.MessageAttachments.Where(x => Enumerable.Contains(messageIds, x.MessageId))
                    .ExecuteDeleteAsync(cancellationToken);
                var pinnedIds = await database.MessagePins.Where(x => Enumerable.Contains(messageIds, x.MessageId))
                    .Select(x => x.MessageId).ToArrayAsync(cancellationToken);
                await database.MessagePins.Where(x => Enumerable.Contains(messageIds, x.MessageId))
                    .ExecuteDeleteAsync(cancellationToken);
                foreach (var message in messages.Select(RefreshMessage))
                {
                    message.Delete(now);
                    // Durable tombstones need identities and version only, never author display or source text.
                    var tombstone = SqliteTextChannelStore.MapMessage(message, string.Empty);
                    var payload = JsonSerializer.Serialize(tombstone);
                    if (receiptMessages.Contains(message.Id))
                        await database.MessageCommandReceipts.Where(x => x.MessageId == message.Id)
                            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ResultPayload, payload),
                                cancellationToken);

                    var channel = channels[message.ChannelId];
                    if (pinnedIds.Contains(message.Id))
                    {
                        var pinEvent = new EventLog(Guid.NewGuid(), channel.Id, channel.AdvanceEventSequence(),
                            ChannelEventType.PinsChanged, message.Id, now, now.AddHours(24));
                        database.EventLog.Add(pinEvent);
                        database.OutboxEntries.Add(new OutboxEntry(pinEvent.EventId, now));
                    }

                    var entry = new EventLog(Guid.NewGuid(), channel.Id, channel.AdvanceEventSequence(),
                        ChannelEventType.MessageDeleted, message.Id, now, now.AddHours(24), payload);
                    database.EventLog.Add(entry);
                    database.OutboxEntries.Add(new OutboxEntry(entry.EventId, now));
                    if (channel is { Type: ChannelType.ForumPost, ParentId: { } parentId })
                        ForumMessageAccess.Append(database, channels[parentId], channel.Id, tombstone, now);
                }

                DetachRemovedMessageReferences([.. messageIds]);

                // Deletion intent survives interrupted requests; shared originals retain their references.
                foreach (var ids in attachmentFileIds.Distinct().Chunk(128))
                {
                    var unused = await FileObjectReferences.Unreferenced(database, now)
                        .Where(file => ids.Contains(file.FileId) && file.State == FileObjectState.Ready)
                        .ToListAsync(cancellationToken);
                    foreach (var file in unused)
                    {
                        file.MarkDeleting(now);
                        cleanupFileIds.Add(file.FileId);
                    }
                }

                if (actor is not null)
                    database.AuditEntries.Add(new AuditEntry(Guid.NewGuid(), actor.UserId, "Admin.MessagesCleared",
                        null, now,
                        cutoff?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                        messages.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }

            var expiredIds = actor is null
                ? await TextEventRetentionPrefix.SelectAsync(database, now, eventCutoff, batchSize,
                    preservePending: !includePending, preserveStaged: true, cancellationToken)
                : [];
            if (expiredIds.Length > 0)
            {
                await database.EventLog.Where(x => Enumerable.Contains(expiredIds, x.EventId))
                    .ExecuteDeleteAsync(cancellationToken);
                database.DetachRemovedEvents([.. expiredIds]);
            }

            if (messages.Count > 0) await database.SaveChannelChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new MessageCleanupBatch(messages.Count, attachmentFileIds.Length, cleanupFileIds, expiredIds.Length);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            database.ChangeTracker.Clear();
            throw;
        }
    }

    private Message RefreshMessage(Message snapshot)
    {
        var tracked = database.ChangeTracker.Entries<Message>().SingleOrDefault(x => x.Entity.Id == snapshot.Id);
        if (tracked is null) return database.Attach(snapshot).Entity;
        tracked.CurrentValues.SetValues(snapshot);
        tracked.OriginalValues.SetValues(snapshot);
        tracked.State = EntityState.Unchanged;
        return tracked.Entity;
    }

    private void DetachRemovedMessageReferences(HashSet<Guid> messageIds)
    {
        var references = database.ChangeTracker.Entries().Where(entry =>
        {
            Guid? messageId = entry.Entity switch
            {
                MessagePoll poll => poll.MessageId,
                PollOption option => option.MessageId,
                PollBallot ballot => ballot.MessageId,
                PollSelection selection => selection.MessageId,
                MessagePin pin => pin.MessageId,
                MessageReaction reaction => reaction.MessageId,
                MessageAttachment attachment => attachment.MessageId,
                MessageCommandReceipt receipt => receipt.MessageId,
                _ => null
            };
            return messageId is { } id && messageIds.Contains(id);
        }).ToArray();
        foreach (var entry in references) entry.State = EntityState.Detached;
    }
}
