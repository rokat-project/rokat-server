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

/// <summary>Commits poll ballots, deadlines and bounded pins with idempotency and safe durable invalidations.</summary>
public sealed class SqliteChatFeatureStore(
    RokatDbContext database,
    IChannelAuthorizationStore authorization,
    TimeProvider? clock = null)
    : IChatFeatureStore
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<TextMessageRecord> GetMessageAsync(Guid userId, Guid channelId, Guid messageId,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await database.BeginReadSnapshotAsync(cancellationToken);
        await RequireMessageReadAsync(userId, channelId, cancellationToken);
        var message = await database.Messages.AsNoTracking()
                          .SingleOrDefaultAsync(x => x.Id == messageId && x.ChannelId == channelId, cancellationToken)
                      ?? throw new TextChannelException("MessageNotFound", "The message was not found.");
        var result =
            await new SqliteTextMessageProjection(database, _clock).ProjectAsync(message, userId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<LinkPreviewMessageRecord> GetLinkPreviewMessageAsync(Guid userId, Guid channelId,
        Guid messageId, CancellationToken cancellationToken = default)
    {
        await using var transaction = await database.BeginReadSnapshotAsync(cancellationToken);
        await RequireMessageReadAsync(userId, channelId, cancellationToken);
        // A preview request reads twice around external I/O and must see edits and deletion in the new snapshot.
        var message = await database.Messages.AsNoTracking()
                          .Where(x => x.Id == messageId && x.ChannelId == channelId)
                          .Select(x => new LinkPreviewMessageRecord(x.Version, x.IsDeleted, x.Content))
                          .SingleOrDefaultAsync(cancellationToken)
                      ?? throw new TextChannelException("MessageNotFound", "The message was not found.");
        await transaction.CommitAsync(cancellationToken);
        return message;
    }

    public async Task<TextMessageRecord> CreatePollAsync(SessionPrincipal actor, CreatePollRequest request,
        CancellationToken cancellationToken = default)
    {
        var userId = actor.UserId;
        if (request.RequestId == Guid.Empty || request.ClientMessageId == Guid.Empty || request.Poll is null)
            throw Invalid("The poll request is invalid.");
        var input = Normalize(request.Poll);
        var hash = Hash(new object?[]
            { "CreatePoll", request.ChannelId, request.ClientMessageId, input, request.ReplyToMessageId });
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        await Bots.BotResourceAccess.RequireMutationAsync(database, actor, request.ChannelId, "polls.create",
            "polls.create", _clock, cancellationToken);
        await LockMutationChannelAsync(request.ChannelId, cancellationToken);
        var (channel, _) = await RequireAsync(userId, request.ChannelId,
            ChannelPermission.SendMessages | ChannelPermission.CreatePolls, true,
            cancellationToken);
        var seen = await SeenAsync(userId, request.RequestId, hash, cancellationToken);
        var existing = await database.Messages.AsNoTracking().SingleOrDefaultAsync(
            x => x.AuthorId == userId && x.ClientMessageId == request.ClientMessageId, cancellationToken);
        if (existing is not null)
        {
            if (existing.ChannelId != request.ChannelId || existing.OriginalContentHash != hash) throw Conflict();
            if (existing.IsDeleted) throw new TextChannelException("MessageNotFound", "The poll is unavailable.");
            if (!seen)
            {
                Receipt(userId, request.RequestId, existing.Id, "CreatePoll", hash);
                await database.SaveChannelChangesAsync(cancellationToken);
            }

            var replay = await new SqliteTextMessageProjection(database, _clock).ProjectAsync(existing, userId,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return replay;
        }

        if (seen) throw Conflict();
        var moderation = await new Moderation.EfAutoModAdmission(database, authorization, _clock)
            .CheckAsync(userId, request.ChannelId, request.RequestId,
                (string[])[input.Question, .. input.Options],
                hash, false, "PollCreate", cancellationToken);
        if (moderation.Blocked)
        {
            await database.SaveChannelChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            moderation.ThrowIfBlocked();
        }

        if (request.ReplyToMessageId.HasValue &&
            !await database.Messages.AnyAsync(x => x.Id == request.ReplyToMessageId && x.ChannelId == channel.Id,
                cancellationToken))
            throw Invalid("The reply target is invalid.");
        var now = _clock.GetUtcNow();
        var definition = ChannelRuleErrors.Apply(() => PollDefinition.Create(input.Question, input.Options,
            (int)input.ResultsVisibility, input.DurationSeconds, input.ClosesAt));
        var poll = ChannelRuleErrors.Apply(() => MessagePoll.Create(Guid.NewGuid(), definition,
            input.AllowsMultipleAnswers, input.IsAnonymous, input.AllowsVoteChange, input.AllowsVoteWithdrawal,
            (int)input.ResultsVisibility, now));
        var message = new Message(poll.MessageId, channel.Id, userId, request.ClientMessageId, hash,
            channel.AdvanceMessageSequence(), input.Question, now, request.ReplyToMessageId, kind: MessageKind.Poll);
        database.Messages.Add(message);
        if (moderation.EventId is { } moderationEventId)
            database.AutoModEvents.Local.Single(x => x.Id == moderationEventId).AttachMessage(message.Id);
        database.MessagePolls.Add(poll);
        database.PollOptions.AddRange(definition.Options.Select((text, index) =>
            new PollOption(Guid.NewGuid(), message.Id, text, index)));
        Receipt(userId, request.RequestId, message.Id, "CreatePoll", hash);
        await database.SaveChannelChangesAsync(cancellationToken);
        var mapped =
            await new SqliteTextMessageProjection(database, _clock).ProjectAsync(message, userId, cancellationToken);
        Event(channel, message.Id, ChannelEventType.MessageCreated, now,
            JsonSerializer.Serialize(SqliteTextMessageProjection.Snapshot(mapped)));
        await NewsChatEvents.AppendMessageCreatedAsync(database, message, channel.Type, now, cancellationToken);
        await ForumMessageAccess.AppendActivityAsync(database, channel, mapped, true, now, cancellationToken);
        await database.SaveChannelChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return mapped;
    }

    public async Task<PollDto> GetPollAsync(Guid userId, Guid channelId, Guid messageId,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await database.BeginReadSnapshotAsync(cancellationToken);
        await RequireAsync(userId, channelId, ChannelPermission.None, false, cancellationToken);
        var message = await MessageAsync(channelId, messageId, cancellationToken);
        if (message.IsDeleted) throw new TextChannelException("MessageNotFound", "The poll is unavailable.");
        var result = await ProjectPollAsync(messageId, userId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    // Project inside the caller's transaction. Deleting a message also removes its poll and ballots.
    private async Task<PollDto> ProjectPollAsync(Guid messageId, Guid userId, CancellationToken cancellationToken) =>
        (await ProjectPollsAsync(database, [messageId], userId, cancellationToken, _clock))
        .GetValueOrDefault(messageId)
        ?? throw new TextChannelException("MessageNotFound", "The poll was not found.");

    public async Task<PollDto> VoteAsync(SessionPrincipal actor, Guid channelId, Guid messageId,
        VotePollRequest request,
        CancellationToken cancellationToken = default)
    {
        var userId = actor.UserId;
        if (request.RequestId == Guid.Empty || request.OptionIds is null || request.ExpectedBallotVersion < 0 ||
            request.OptionIds.Count > 10 || request.OptionIds.Any(x => x == Guid.Empty) ||
            request.OptionIds.Distinct().Count() != request.OptionIds.Count)
            throw Invalid("The ballot is invalid.");
        var hash = Hash(new object?[]
            { "Vote", channelId, messageId, request.ExpectedBallotVersion, request.OptionIds.Order().ToArray() });
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        await Security.SessionMutationAccess.RequireAsync(database, actor, _clock, cancellationToken);
        await LockMutationChannelAsync(channelId, cancellationToken);
        var (channel, _) = await RequireAsync(userId, channelId, ChannelPermission.None, true, cancellationToken);
        var message = await MessageAsync(channelId, messageId, cancellationToken);
        var poll = await PollAsync(message, cancellationToken);
        if (!await SeenAsync(userId, request.RequestId, hash, cancellationToken))
        {
            await Moderation.MemberTimeoutAccess.RequireAsync(database, userId, _clock,
                cancellationToken);
            var now = _clock.GetUtcNow();
            if (poll.IsClosedAt(now))
            {
                if (poll.Expire(now))
                {
                    Event(channel, messageId, ChannelEventType.PollChanged, now);
                    await database.SaveChannelChangesAsync(cancellationToken);
                }

                await transaction.CommitAsync(cancellationToken);
                throw new TextChannelException("PollClosed", "The poll has ended.");
            }

            var valid = await database.PollOptions.Where(x => x.MessageId == messageId).Select(x => x.Id)
                .ToArrayAsync(cancellationToken);
            var ballot =
                await database.PollBallots.SingleOrDefaultAsync(x => x.MessageId == messageId && x.UserId == userId,
                    cancellationToken);
            var previous = await database.PollSelections.Where(x => x.MessageId == messageId && x.UserId == userId)
                .ToArrayAsync(cancellationToken);
            var currentBallot = ballot ?? new PollBallot(messageId, userId);
            var changed = ChannelRuleErrors.Apply(() => poll.CastVote(currentBallot,
                (Guid[])[.. previous.Select(x => x.OptionId)], (Guid[])[.. request.OptionIds], valid,
                request.ExpectedBallotVersion, now));
            if (changed)
            {
                if (ballot is null) database.PollBallots.Add(currentBallot);

                var previousOptions = previous.Select(x => x.OptionId).ToHashSet();
                var requestedOptions = request.OptionIds.ToHashSet();
                database.PollSelections.RemoveRange(previous.Where(x => !requestedOptions.Contains(x.OptionId)));
                database.PollSelections.AddRange(
                    request.OptionIds.Where(id => !previousOptions.Contains(id))
                        .Select(id => new PollSelection(messageId, userId, id)));
                Event(channel, messageId, ChannelEventType.PollChanged, now);
            }

            Receipt(userId, request.RequestId, messageId, "Vote", hash);
            await database.SaveChannelChangesAsync(cancellationToken);
        }

        var result = await ProjectPollAsync(messageId, userId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<PollDto> CloseAsync(SessionPrincipal actor, Guid channelId, Guid messageId,
        ClosePollRequest request,
        CancellationToken cancellationToken = default)
    {
        var userId = actor.UserId;
        if (request.RequestId == Guid.Empty) throw Invalid("The command identifier is required.");
        var hash = Hash(new object?[] { "ClosePoll", channelId, messageId });
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        var ownPoll = await database.Messages.AsNoTracking()
            .AnyAsync(x => x.Id == messageId && x.ChannelId == channelId && x.AuthorId == actor.UserId,
                cancellationToken);
        await Bots.BotResourceAccess.RequireMutationAsync(database, actor, channelId,
            ownPoll ? "polls.create" : "polls.manage", "polls.close", _clock, cancellationToken);
        await LockMutationChannelAsync(channelId, cancellationToken);
        var (channel, permissions) =
            await RequireAsync(userId, channelId, ChannelPermission.None, false, cancellationToken);
        ChannelRuleErrors.Apply(() => channel.RequireTextAvailable(true));
        await ForumMessageAccess.RequireTopicNotArchivedAsync(database, channel, cancellationToken);
        var message = await MessageAsync(channelId, messageId, cancellationToken);
        var poll = await PollAsync(message, cancellationToken);
        var moderator = userId != message.AuthorId && permissions.Has(ChannelPermission.ManagePolls);
        ChannelRuleErrors.Apply(() => MessagePoll.RequireClosingActor(userId, message.AuthorId, moderator));
        await new AdministrationProtection(database).RequireAsync(userId, message.AuthorId, true,
            cancellationToken);
        if (!await SeenAsync(userId, request.RequestId, hash, cancellationToken))
        {
            if (!poll.ClosedAt.HasValue)
            {
                var now = _clock.GetUtcNow();
                poll.CloseBy(userId, message.AuthorId, moderator, now);
                Event(channel, messageId, ChannelEventType.PollChanged, now);
            }

            Receipt(userId, request.RequestId, messageId, "ClosePoll", hash);
            await database.SaveChannelChangesAsync(cancellationToken);
        }

        var result = await ProjectPollAsync(messageId, userId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<PollVotersResponse> GetVotersAsync(Guid userId, Guid channelId, Guid messageId, Guid optionId,
        int offset, int limit, CancellationToken cancellationToken = default)
    {
        if (offset < 0 || limit is < 1 or > 100) throw Invalid("The voter page is invalid.");
        await using var transaction = await database.BeginReadSnapshotAsync(cancellationToken);
        await RequireAsync(userId, channelId, ChannelPermission.None, false, cancellationToken);
        var message = await MessageAsync(channelId, messageId, cancellationToken);
        var poll = await PollAsync(message, cancellationToken, tracked: false);
        var hasVote = await database.PollBallots.AsNoTracking()
            .Where(x => x.MessageId == messageId && x.UserId == userId)
            .Select(x => x.HasVote).SingleOrDefaultAsync(cancellationToken);
        if (poll.IsAnonymous || !poll.CanViewResults(hasVote, _clock.GetUtcNow()))
            throw new TextChannelException("Forbidden", "Voter identities are unavailable.");
        if (!await database.PollOptions.AsNoTracking()
                .AnyAsync(x => x.MessageId == messageId && x.Id == optionId, cancellationToken))
            throw Invalid("The answer is invalid.");
        var rows = await database.PollSelections.AsNoTracking()
            .Where(x => x.MessageId == messageId && x.OptionId == optionId)
            .OrderBy(x => x.UserId).Skip(offset).Take(limit + 1)
            .LeftJoin(database.Users.AsNoTracking(), vote => vote.UserId, user => user.Id,
                (vote, user) => new PollVoterDto(vote.UserId,
                    user == null ? "" : user.DisplayName, user == null ? 0 : user.AvatarVersion))
            .ToListAsync(cancellationToken);
        var more = rows.Count > limit;
        if (more) rows.RemoveAt(rows.Count - 1);
        await transaction.CommitAsync(cancellationToken);
        return new PollVotersResponse(rows, more, more ? offset + rows.Count : null);
    }

    public async Task<IReadOnlyList<PinnedMessageRecord>> GetPinsAsync(Guid userId, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await database.BeginReadSnapshotAsync(cancellationToken);
        await RequireAsync(userId, channelId, ChannelPermission.None, false, cancellationToken);
        var result = await ProjectPinsAsync(userId, channelId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<IReadOnlyList<PinnedMessageRecord>> ProjectPinsAsync(Guid userId, Guid channelId,
        CancellationToken cancellationToken)
    {
        var pins = await database.MessagePins.AsNoTracking().Where(x => x.ChannelId == channelId)
            .OrderByDescending(x => x.PinnedAt)
            .ThenByDescending(x => x.MessageId).Take(10).ToListAsync(cancellationToken);
        var ids = pins.Select(x => x.MessageId).ToArray();
        var messages = await database.Messages.AsNoTracking().Where(x => Enumerable.Contains(ids, x.Id) && !x.IsDeleted)
            .ToArrayAsync(cancellationToken);
        var projection =
            (await new SqliteTextMessageProjection(database, _clock).ProjectAsync(messages, userId, cancellationToken))
            .ToDictionary(x => x.MessageId);
        var actorIds = pins.Select(x => x.PinnedByUserId).Distinct().ToArray();
        var actors = await database.Users.AsNoTracking().Where(x => Enumerable.Contains(actorIds, x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.DisplayName, cancellationToken);
        return (PinnedMessageRecord[])[.. pins.Where(x => projection.ContainsKey(x.MessageId)).Select(x =>
            new PinnedMessageRecord(projection[x.MessageId],
                x.PinnedByUserId, actors.GetValueOrDefault(x.PinnedByUserId, string.Empty), x.PinnedAt))];
    }

    public async Task<IReadOnlyList<PinnedMessageRecord>> SetPinAsync(SessionPrincipal actor, Guid channelId,
        Guid messageId,
        SetMessagePinRequest request,
        CancellationToken cancellationToken = default)
    {
        var userId = actor.UserId;
        if (request.RequestId == Guid.Empty) throw Invalid("The command identifier is required.");
        var hash = Hash(new object?[] { "Pin", channelId, messageId, request.IsPinned });
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        await Bots.BotResourceAccess.RequireMutationAsync(database, actor, channelId, "pins.manage",
            request.IsPinned ? "pins.set" : "pins.unset", _clock, cancellationToken);
        await LockMutationChannelAsync(channelId, cancellationToken);
        var (channel, _) = await RequireAsync(userId, channelId, ChannelPermission.ManagePinnedMessages, false,
            cancellationToken);
        ChannelRuleErrors.Apply(() => channel.RequireTextAvailable(true));
        await ForumMessageAccess.RequireTopicNotArchivedAsync(database, channel, cancellationToken);
        var message = await MessageAsync(channelId, messageId, cancellationToken);
        if (request.IsPinned) ChannelRuleErrors.Apply(() => message.RequireCanPin(true, 0));
        await new AdministrationProtection(database).RequireAsync(userId, message.AuthorId, true,
            cancellationToken);
        if (!await SeenAsync(userId, request.RequestId, hash, cancellationToken))
        {
            var pin = await database.MessagePins.SingleOrDefaultAsync(
                x => x.ChannelId == channelId && x.MessageId == messageId, cancellationToken);
            if (pin is not null && !request.IsPinned)
                await new AdministrationProtection(database).RequireAsync(userId, pin.PinnedByUserId,
                    true, cancellationToken);
            switch (request.IsPinned, pin)
            {
                case (true, null):
                    {
                        var count = await database.MessagePins.CountAsync(x => x.ChannelId == channelId, cancellationToken);
                        ChannelRuleErrors.Apply(() => message.RequireCanPin(false, count));
                        database.MessagePins.Add(new MessagePin(channelId, messageId, userId, _clock.GetUtcNow()));
                        break;
                    }
                case (false, not null):
                    database.MessagePins.Remove(pin);
                    break;
            }

            if (request.IsPinned == pin is null)
                Event(channel, messageId, ChannelEventType.PinsChanged, _clock.GetUtcNow());
            Receipt(userId, request.RequestId, messageId, "Pin", hash);
            await database.SaveChannelChangesAsync(cancellationToken);
        }

        var result = await ProjectPinsAsync(userId, channelId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<int> CloseExpiredAsync(CancellationToken cancellationToken = default)
    {
        var observedAt = _clock.GetUtcNow();
        if (!await HasExpiredPollAsync(observedAt, cancellationToken)) return 0;
        await using var transaction = await database.BeginChannelMutationAsync(cancellationToken);
        var now = _clock.GetUtcNow();
        var completed = await CloseExpiredInTransactionAsync(now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return completed;
    }

    private Task<bool> HasExpiredPollAsync(DateTimeOffset at,
        CancellationToken cancellationToken)
    {
        return database.MessagePolls.AsNoTracking().AnyAsync(poll =>
            poll.ClosedAt == null && poll.ClosesAt <= at && database.Messages.Any(message =>
                message.Id == poll.MessageId && !message.IsDeleted), cancellationToken);
    }

    private async Task<int> CloseExpiredInTransactionAsync(DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var query = from poll in database.MessagePolls.AsNoTracking()
                    where poll.ClosedAt == null && poll.ClosesAt <= now
                    join message in database.Messages.AsNoTracking().Where(message => !message.IsDeleted)
                        on poll.MessageId equals message.Id
                    join channel in database.Channels.AsNoTracking() on message.ChannelId equals channel.Id
                    select new { Poll = poll, Channel = channel };
        var polls = await query.OrderBy(row => row.Poll.ClosesAt).ThenBy(row => row.Poll.MessageId)
            .Take(100).ToArrayAsync(cancellationToken);
        if (polls.Length == 0) return 0;

        Dictionary<Guid, Channel>? lockedChannels = null;
        if (!database.Database.IsSqlite())
        {
            var scopeIds = polls.Select(row => row.Channel.Id).Distinct().ToArray();
            lockedChannels = await ForumMessageAccess.LoadCleanupChannelsAsync(database, scopeIds, cancellationToken);
            var candidateIds = polls.Select(row => row.Poll.MessageId).ToArray();
            // A command or another deadline worker may have changed these polls before the locks were acquired.
            polls = await query.Where(row => candidateIds.Contains(row.Poll.MessageId))
                .OrderBy(row => row.Poll.ClosesAt).ThenBy(row => row.Poll.MessageId)
                .ToArrayAsync(cancellationToken);
        }

        var completed = 0;
        foreach (var row in polls)
        {
            var poll = RefreshPoll(row.Poll);
            if (!poll.Expire(now)) continue;
            var channel = lockedChannels is null ? RefreshChannel(row.Channel) : lockedChannels[row.Channel.Id];
            Event(channel, poll.MessageId, ChannelEventType.PollChanged, now);
            completed++;
        }

        if (completed > 0) await database.SaveChannelChangesAsync(cancellationToken);

        return completed;
    }

    private async Task RequireMessageReadAsync(Guid userId, Guid channelId, CancellationToken cancellationToken)
    {
        if (userId == Guid.Empty) throw new TextChannelException("Forbidden", "A local profile is required.");
        var channel = await database.Channels.AsNoTracking().Where(x => x.Id == channelId)
                          .Select(x => new { x.Type, x.TemporaryOwnerId }).SingleOrDefaultAsync(cancellationToken)
                      ?? throw new TextChannelException("ChannelNotFound", "The channel was not found.");
        if ((channel.Type is not (ChannelType.Text or ChannelType.ForumPost) && !channel.TemporaryOwnerId.HasValue) ||
            !(await authorization.GetEffectiveAsync(userId, channelId, cancellationToken))
                .Has(ChannelPermission.ViewChannel))
            throw new TextChannelException("Forbidden", "The channel operation is not permitted.");
    }

    private MessagePoll RefreshPoll(MessagePoll snapshot)
    {
        var current = database.ChangeTracker.Entries<MessagePoll>()
            .SingleOrDefault(x => x.Entity.MessageId == snapshot.MessageId);
        if (current is null) return database.Attach(snapshot).Entity;
        current.CurrentValues.SetValues(snapshot);
        current.OriginalValues.SetValues(snapshot);
        current.State = EntityState.Unchanged;
        return current.Entity;
    }

    private Channel RefreshChannel(Channel snapshot)
    {
        var current = database.ChangeTracker.Entries<Channel>().SingleOrDefault(x => x.Entity.Id == snapshot.Id);
        if (current is null) return database.Attach(snapshot).Entity;
        // Multiple polls in this batch share the same cursor; preserve increments not yet committed.
        if (current.State == EntityState.Modified) return current.Entity;
        current.CurrentValues.SetValues(snapshot);
        current.OriginalValues.SetValues(snapshot);
        current.State = EntityState.Unchanged;
        return current.Entity;
    }

    internal static Task<Dictionary<Guid, PollDto>> ProjectPollsAsync(RokatDbContext database, Guid[] ids,
        Guid userId, CancellationToken cancellationToken, TimeProvider? clock = null)
    {
        return new SqlitePollProjection(database, clock).ProjectAsync(ids, userId, cancellationToken);
    }

    private async Task LockMutationChannelAsync(Guid channelId, CancellationToken cancellationToken)
    {
        await ForumMessageAccess.LockParentAsync(database, channelId, cancellationToken);
        await database.LockChannelSequenceAsync(channelId, cancellationToken);
    }

    private async Task<(Channel Channel, EffectiveChannelPermissions Permissions)> RequireAsync(Guid userId,
        Guid channelId, ChannelPermission extra, bool writable, CancellationToken cancellationToken)
    {
        if (userId == Guid.Empty) throw new TextChannelException("Forbidden", "A local profile is required.");
        var channel = await database.Channels.SingleOrDefaultAsync(x => x.Id == channelId, cancellationToken)
                      ?? throw new TextChannelException("ChannelNotFound", "The channel was not found.");
        ChannelRuleErrors.Apply(() => channel.RequireTextAvailable(writable));

        var isForumPost = channel.Type == ChannelType.ForumPost;
        if (isForumPost)
        {
            if ((extra & ChannelPermission.SendMessages) != 0)
                extra = (extra & ~ChannelPermission.SendMessages) | ChannelPermission.SendForumReplies;
            extra |= ChannelPermission.ReadForumHistory;
        }

        var permissions = isForumPost && writable
            ? await ForumMessageAccess.ReadWriteAccessAsync(database, authorization, userId,
                channel, cancellationToken)
            : await authorization.GetEffectiveAsync(userId, channelId, cancellationToken);
        return !permissions.Has(ChannelPermission.ViewChannel | extra)
            ? throw new TextChannelException("Forbidden", "The channel operation is not permitted.")
            : (channel, permissions);
    }

    private async Task<Message> MessageAsync(Guid channelId, Guid messageId, CancellationToken cancellationToken)
    {
        return await database.Messages.SingleOrDefaultAsync(x => x.Id == messageId && x.ChannelId == channelId,
                   cancellationToken)
               ?? throw new TextChannelException("MessageNotFound", "The message was not found.");
    }

    private async Task<MessagePoll> PollAsync(Message message, CancellationToken cancellationToken,
        bool tracked = true)
    {
        if (message.IsDeleted || message.Kind != MessageKind.Poll)
            throw new TextChannelException("MessageNotFound", "The poll was not found.");
        var polls = database.MessagePolls.AsQueryable();
        if (!tracked) polls = polls.AsNoTracking();
        return await polls.SingleAsync(x => x.MessageId == message.Id, cancellationToken);
    }

    private async Task<bool> SeenAsync(Guid actor, Guid request, string hash, CancellationToken cancellationToken)
    {
        var receipt = await database.ChatFeatureReceipts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ActorId == actor && x.RequestId == request, cancellationToken);
        if (receipt is null) return false;
        return receipt.PayloadHash != hash ? throw Conflict() : true;
    }

    private void Receipt(Guid actor, Guid request, Guid message, string operation, string hash)
    {
        database.ChatFeatureReceipts.Add(new ChatFeatureReceipt(actor, request, message, operation, hash,
            _clock.GetUtcNow()));
    }

    private void Event(Channel channel, Guid messageId, ChannelEventType type, DateTimeOffset now,
        string? payload = null)
    {
        var entry = new EventLog(Guid.NewGuid(), channel.Id, channel.AdvanceEventSequence(), type, messageId, now,
            now.AddHours(24), payload);
        database.EventLog.Add(entry);
        database.OutboxEntries.Add(new OutboxEntry(entry.EventId, now));
    }

    private static string Hash(object value)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value))));
    }

    private static TextChannelException Invalid(string message)
    {
        return new TextChannelException("MessageInvalid", message);
    }

    private static TextChannelException Conflict()
    {
        return new TextChannelException("Conflict", "The command or ballot changed since it was loaded.");
    }

    private static PollInput Normalize(PollInput input)
    {
        var definition = ChannelRuleErrors.Apply(() => PollDefinition.Create(input.Question, input.Options,
            (int)input.ResultsVisibility, input.DurationSeconds, input.ClosesAt));
        return input with { Question = definition.Question, Options = definition.Options };
    }
}
