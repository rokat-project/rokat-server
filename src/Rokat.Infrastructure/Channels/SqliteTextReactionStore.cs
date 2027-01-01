using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Rokat.Application.Channels;
using Rokat.Application.Security;
using Rokat.Domain.Channels;
using Rokat.Domain.Operations;
using Rokat.Infrastructure.Persistence;

namespace Rokat.Infrastructure.Channels;

/// <summary>Persists user reactions, idempotent command receipts and ordered channel events in one transaction.</summary>
public sealed class SqliteTextReactionStore(
    RokatDbContext database,
    IChannelAuthorizationStore? authorization = null,
    TimeProvider? clock = null)
    : ITextReactionStore
{
    private readonly IChannelAuthorizationStore _authorization =
        authorization ?? new SqliteChannelAuthorizationStore(database);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public Task<StoredReactionMutationResult> AddAsync(SessionPrincipal actor, Guid requestId, Guid channelId,
        Guid messageId,
        string emoji, long? expectedMessageVersion, CancellationToken cancellationToken = default)
    {
        return MutateAsync(actor, requestId, channelId, messageId, emoji, expectedMessageVersion, true,
            cancellationToken);
    }

    public Task<StoredReactionMutationResult> RemoveAsync(SessionPrincipal actor, Guid requestId, Guid channelId,
        Guid messageId,
        string emoji, long? expectedMessageVersion, CancellationToken cancellationToken = default)
    {
        return MutateAsync(actor, requestId, channelId, messageId, emoji, expectedMessageVersion, false,
            cancellationToken);
    }

    private async Task<StoredReactionMutationResult> MutateAsync(SessionPrincipal actor, Guid requestId, Guid channelId,
        Guid messageId, string emoji, long? expectedMessageVersion, bool adding, CancellationToken cancellationToken)
    {
        var actorId = actor.UserId;
        EnsureIdentifiers(actorId, requestId, channelId, messageId, emoji, expectedMessageVersion);
        var operation = adding ? "Add" : "Remove";
        var payloadHash = PayloadHash(operation, channelId, messageId, emoji, expectedMessageVersion);
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        try
        {
            await Bots.BotChatAccess.RequireAsync(database, actor, channelId,
                "reactions.write", _clock, cancellationToken);
            await ForumMessageAccess.LockParentAsync(database, channelId, cancellationToken);
            await database.LockChannelSequenceAsync(channelId, cancellationToken);
            var channel = await database.Channels.SingleOrDefaultAsync(x => x.Id == channelId, cancellationToken)
                          ?? throw new TextChannelException("ChannelNotFound", "The channel was not found.");
            ChannelRuleErrors.Apply(() => channel.RequireTextAvailable(true));
            var permissions = await ForumMessageAccess.ReadWriteAccessAsync(database, _authorization, actorId, channel,
                cancellationToken);

            if (!permissions.Has(ChannelPermission.ViewChannel |
                                 (adding ? ChannelPermission.AddReactions : ChannelPermission.None)))
                throw new TextChannelException("Forbidden", "The reaction is not permitted in this channel.");
            if (adding) await ServerEmojiReference.RequireAsync(database, emoji, cancellationToken);

            var receipt = await database.ReactionCommandReceipts.SingleOrDefaultAsync(
                x => x.ActorId == actorId && x.RequestId == requestId, cancellationToken);
            if (receipt is not null)
            {
                if (receipt.Operation != operation || receipt.PayloadHash != payloadHash ||
                    receipt.ChannelId != channelId || receipt.MessageId != messageId || receipt.Emoji != emoji)
                    throw new TextChannelException("Conflict",
                        "The request identifier was already used for another reaction command.");
                var cached = JsonSerializer.Deserialize<ReactionReceiptPayload>(receipt.ResultPayload)
                             ?? throw new InvalidOperationException("The durable reaction command result is invalid.");
                await transaction.CommitAsync(cancellationToken);
                return new StoredReactionMutationResult(cached.MessageId, cached.Reactions, cached.Added,
                    cached.ScopeSequence);
            }

            var message = await database.Messages.SingleOrDefaultAsync(
                              x => x.Id == messageId && x.ChannelId == channelId, cancellationToken)
                          ?? throw new TextChannelException("MessageNotFound", "The message was not found.");
            await Moderation.MemberTimeoutAccess.RequireAsync(database, actorId, _clock,
                cancellationToken);
            ChannelRuleErrors.Apply(() => message.RequireCanReact(expectedMessageVersion));

            var existing = await database.MessageReactions.SingleOrDefaultAsync(
                x => x.MessageId == messageId && x.UserId == actorId && x.Emoji == emoji, cancellationToken);
            var changed = adding ? existing is null : existing is not null;
            var now = _clock.GetUtcNow();
            switch (adding, existing)
            {
                case (true, null):
                    database.MessageReactions.Add(new MessageReaction(messageId, actorId, emoji, now));
                    break;
                case (false, not null):
                    database.MessageReactions.Remove(existing);
                    break;
            }

            if (changed)
                await database.SaveChannelChangesAsync(cancellationToken);

            var summaries = await ReadSummariesAsync(messageId, actorId, cancellationToken);
            if (changed)
            {
                var count = summaries.FirstOrDefault(x => x.Emoji == emoji)?.Count ?? 0;
                var reaction = new ReactionEventRecord(messageId, actorId, emoji, count);
                var eventLog = new EventLog(Guid.NewGuid(), channelId, channel.AdvanceEventSequence(),
                    adding ? ChannelEventType.ReactionAdded : ChannelEventType.ReactionRemoved,
                    messageId, now, now.AddHours(24), JsonSerializer.Serialize(reaction));
                database.EventLog.Add(eventLog);
                database.OutboxEntries.Add(new OutboxEntry(eventLog.EventId, now));
                await ForumMessageAccess.AppendActivityAsync(database, channel, null, false, now, cancellationToken);
            }

            var payload = new ReactionReceiptPayload(messageId, (ReactionSummaryRecord[])[.. summaries], adding, channel.EventSequence);
            database.ReactionCommandReceipts.Add(new ReactionCommandReceipt(actorId, requestId, operation,
                channelId, messageId, emoji, payloadHash, JsonSerializer.Serialize(payload), now));
            await database.SaveChannelChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new StoredReactionMutationResult(messageId, summaries, adding, channel.EventSequence);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            database.ChangeTracker.Clear();
            throw;
        }
    }

    private async Task<IReadOnlyList<ReactionSummaryRecord>> ReadSummariesAsync(Guid messageId, Guid actorId,
        CancellationToken cancellationToken)
    {
        var rows = await database.MessageReactions.AsNoTracking()
            .Where(x => x.MessageId == messageId)
            .ToListAsync(cancellationToken);
        return (ReactionSummaryRecord[])[.. rows.GroupBy(x => x.Emoji, StringComparer.Ordinal)
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => new ReactionSummaryRecord(x.Key, x.Count(), x.Any(item => item.UserId == actorId)))];
    }

    private static void EnsureIdentifiers(Guid actorId, Guid requestId, Guid channelId, Guid messageId,
        string emoji, long? expectedMessageVersion)
    {
        if (actorId == Guid.Empty || requestId == Guid.Empty || channelId == Guid.Empty || messageId == Guid.Empty ||
            string.IsNullOrWhiteSpace(emoji) || emoji.Length > 128 || expectedMessageVersion is <= 0)
            throw new TextChannelException("MessageInvalid", "The reaction request is invalid.");
    }

    private static string PayloadHash(string operation, Guid channelId, Guid messageId, string emoji,
        long? expectedMessageVersion)
    {
        var canonical = JsonSerializer.Serialize(new object?[]
            { operation, channelId, messageId, emoji, expectedMessageVersion });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private sealed record ReactionReceiptPayload(
        Guid MessageId,
        IReadOnlyList<ReactionSummaryRecord> Reactions,
        bool Added,
        long ScopeSequence);
}
